using System.Buffers;
using System.Buffers.Text;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Alcoler.Contracts.Models;

namespace Alcoler.Adapters.Models;

internal static class ResponsesAudioSocket
{
    private const int MaxChunkBytes = 256 * 1024;
    private const int MaxControlBytes = 512 * 1024;
    private const int MaxUrlBytes = 50 * 1024 * 1024;
    private const int MaxAudioBytes = 64 * 1024 * 1024;
    private const int MaxRequestBytes = 64 * 1024 * 1024;
    private const int MaxEventBytes = 16 * 1024 * 1024;

    internal static async IAsyncEnumerable<JsonElement> RunAsync(
        HttpRequestMessage handshake, JsonObject body, IReadOnlyList<InputAudioBlock> recordings,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var transport = new HttpMessageInvoker(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        using var socket = new ClientWebSocket();
        try
        {
            var formats = ValidateRecordings(recordings);
            var uri = handshake.RequestUri ?? throw new Rejected("Missing Responses WebSocket endpoint.");
            var scheme = uri.Scheme switch
            {
                "https" or "wss" => "wss",
                "http" or "ws" when uri.IsLoopback => "ws",
                _ => throw new Rejected("The Responses audio WebSocket requires HTTPS."),
            };
            foreach (var header in handshake.Headers.NonValidated)
                socket.Options.SetRequestHeader(header.Key, header.Value.ToString());
            await socket.ConnectAsync(new UriBuilder(uri) { Scheme = scheme }.Uri, transport, cancellationToken).ConfigureAwait(false);
            await SendRequestAsync(socket, body, recordings, formats, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidDataException(ex is Rejected ? ex.Message : "Could not send the Responses audio WebSocket request.");
        }

        var buffer = new ArrayBufferWriter<byte>(16 * 1024);
        while (true)
        {
            (string type, JsonElement root) message;
            try
            {
                message = await ReceiveAsync(socket, buffer, MaxEventBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidDataException("The Responses audio WebSocket closed or returned invalid data before a terminal event.");
            }
            if (message.type != "error" && !message.type.StartsWith("response.", StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected Responses audio WebSocket event.");
            yield return message.root;
            if (message.type is "response.completed" or "response.failed" or "response.incomplete" or "error")
                yield break;
        }
    }

    private static string[] ValidateRecordings(IReadOnlyList<InputAudioBlock> recordings)
    {
        if (recordings.Count > 16)
            throw new Rejected("A Responses WebSocket request supports at most 16 audio buffers.");
        var formats = new string[recordings.Count];
        long knownBytes = 0;
        for (var i = 0; i < recordings.Count; i++)
        {
            var recording = recordings[i];
            var format = MediaFormats.CanonicalMimeType(recording.MimeType);
            if (format is not ("audio/wav" or "audio/mpeg" or "audio/mp4" or "audio/webm" or "audio/ogg"))
                throw new Rejected("Unsupported Responses audio format.");
            if (recording.MediaInfo?.DurationSeconds > MediaFormats.MaxAudioSeconds)
                throw new Rejected("A Responses audio clip cannot exceed 20 minutes.");
            var size = recording.OpenRead is null ? Base64Length(recording.Base64Data) : recording.MediaInfo?.ByteLength ?? 0;
            CheckSize(MaxClipBytes(format), size, knownBytes);
            knownBytes += size;
            formats[i] = format;
        }
        return formats;
    }

    private static int Base64Length(string data)
    {
        if (!Base64.IsValid(data, out var length) || length == 0 || data.Length != Base64.GetMaxEncodedToUtf8Length(length))
            throw new Rejected("Missing or invalid base64 audio recording.");
        return length;
    }

    // The URL limit applies to the whole clip, not the sum of separately padded chunks.
    private static int MaxClipBytes(string format) => (MaxUrlBytes - $"data:{format};base64,".Length) / 4 * 3;

    private static void CheckSize(int clipLimit, long clipBytes, long previousBytes)
    {
        if (clipBytes > clipLimit)
            throw new Rejected("A Responses audio clip exceeds the 50 MiB data URL limit.");
        if (previousBytes + clipBytes > MaxAudioBytes)
            throw new Rejected("Responses audio buffers exceed the combined 64 MiB limit.");
    }

    private static async Task SendRequestAsync(WebSocket socket, JsonObject body, IReadOnlyList<InputAudioBlock> recordings,
        string[] formats, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(16 * 1024);
        var chunk = new byte[MaxChunkBytes];
        var uploaded = 0;
        for (var i = 0; i < recordings.Count; i++)
        {
            var recording = recordings[i];
            var format = formats[i];
            var id = $"audio_{i}";
            var clipLimit = MaxClipBytes(format);
            var remaining = Math.Min(clipLimit, MaxAudioBytes - uploaded);
            await using var stream = recording.OpenRead is { } open ? await open(cancellationToken).ConfigureAwait(false) : null;
            if (stream is { CanRead: false })
                throw new Rejected("The Responses audio recording is unreadable.");
            if (stream is { CanSeek: true })
            {
                var length = stream.Length - stream.Position;
                if (length <= 0) throw new Rejected("The Responses audio recording is empty.");
                CheckSize(clipLimit, length, uploaded);
            }
            else if (stream is null && recording.OpenRead is not null)
                CheckSize(clipLimit, Base64Length(recording.Base64Data), uploaded);

            await ControlAsync(new
            {
                type = "content_part_buffer.create", buffer_id = id,
                content = new { type = "input_audio", format = new { type = format } },
            }, "content_part_buffer.created", id).ConfigureAwait(false);

            var offset = 0;
            var clipBytes = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read;
                if (stream is not null)
                {
                    var count = Math.Min(MaxChunkBytes, remaining - clipBytes + 1);
                    read = await stream.ReadAtLeastAsync(chunk.AsMemory(0, count), count, throwOnEndOfStream: false, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    var count = Math.Min(MaxChunkBytes / 3 * 4, recording.Base64Data.Length - offset);
                    if (!Convert.TryFromBase64Chars(recording.Base64Data.AsSpan(offset, count), chunk, out read))
                        throw new Rejected("Invalid base64 audio recording.");
                    offset += count;
                }
                if (read == 0) break;
                clipBytes += read;
                CheckSize(clipLimit, clipBytes, uploaded);
                await ControlAsync(new
                {
                    type = "content_part_buffer.append", buffer_id = id, data = new ReadOnlyMemory<byte>(chunk, 0, read),
                }, "content_part_buffer.appended", id).ConfigureAwait(false);
            }
            if (clipBytes == 0)
                throw new Rejected("The Responses audio recording is empty.");
            uploaded += clipBytes;
        }

        body["type"] = "response.create";
        body.Remove("stream");
        await SendAsync(body, MaxRequestBytes).ConfigureAwait(false);

        async ValueTask ControlAsync(object command, string expected, string id)
        {
            await SendAsync(command, MaxControlBytes).ConfigureAwait(false);
            var (type, ack) = await ReceiveAsync(socket, buffer, MaxControlBytes, cancellationToken).ConfigureAwait(false);
            if (type != expected || !ack.TryGetProperty("buffer_id", out var bufferId) || !bufferId.ValueEquals(id)
                || (ack.TryGetProperty("stream_id", out var lane) && lane.ValueKind != JsonValueKind.Null))
                throw new Rejected("The Responses WebSocket did not acknowledge the expected audio buffer operation.");
        }

        async ValueTask SendAsync(object message, int limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            buffer.ResetWrittenCount();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = ModelRequestOptions.RequestJsonOptions.Encoder }))
                JsonSerializer.Serialize(writer, message);
            if (buffer.WrittenCount > limit)
                throw new Rejected("The Responses WebSocket request message is too large.");
            await socket.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<(string Type, JsonElement Root)> ReceiveAsync(WebSocket socket,
        ArrayBufferWriter<byte> buffer, int limit, CancellationToken cancellationToken)
    {
        buffer.ResetWrittenCount();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await socket.ReceiveAsync(buffer.GetMemory(), cancellationToken).ConfigureAwait(false);
            if (result.MessageType != WebSocketMessageType.Text || result.Count > limit - buffer.WrittenCount)
                throw new Rejected("Invalid or oversized Responses WebSocket message.");
            buffer.Advance(result.Count);
            if (result.EndOfMessage) break;
        }
        var root = JsonElement.Parse(buffer.WrittenSpan);
        var type = root.GetProperty("type").GetString() ?? throw new Rejected("Missing Responses WebSocket event type.");
        return (type, root);
    }

    private sealed class Rejected(string message) : Exception(message);
}
