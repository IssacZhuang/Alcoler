using System.Buffers;
using System.Buffers.Text;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Models;

namespace Alcoler.Adapters.Models;

internal sealed class ResponsesMediaRequest
{
    private const long MaxAudioUrl = MediaFormats.MaxAudioUrlBytes;
    private readonly Dictionary<InputAudioBlock, string> _uploads = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, InputAudioBlock> _audio = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsonNode, VideoReadOutput> _segments = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _videoIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _videoCalls = new(StringComparer.Ordinal);
    public List<InputAudioBlock> Buffers { get; } = [];
    public JsonObject? SocketBody { get; private set; }
    public bool HasVideo => _videoIds.Count > 0;
    public bool UseSocket { get; private set; }

    public async ValueTask PrepareAsync(ModelRequest request, HttpClient client, OpenAiResponsesModelOptions options,
        ResponsesAudioFiles files, bool account, bool stream, CancellationToken cancellationToken)
    {
        var official = !account && options.IsOfficialApi;
        var socket = stream && !account && options.AudioWebSocket;
        List<InputAudioBlock>? clips = null;
        long decoded = 0;
        long inlineBytes = 0;
        var userAudio = false;
        foreach (var message in request.Messages)
        {
            foreach (var block in message.Content)
            {
                switch (block)
                {
                    case InputImageBlock image:
                        inlineBytes += image.Base64Data.Length + 32L;
                        break;
                    case InputAudioBlock audio:
                        if (message.Role != MessageRole.User) throw new ArgumentException("Audio input requires a user message.");
                        (clips ??= []).Add(audio);
                        userAudio = true;
                        break;
                    case InputVideoReferenceBlock video:
                        if (message.Role != MessageRole.User) throw new ArgumentException("Video references require a user message.");
                        _videoIds.Add(video.VideoId);
                        break;
                    case InputToolResultBlock result:
                        if (result.Audio is { Count: > 0 } audioResults)
                        {
                            (clips ??= []).AddRange(audioResults);
                            socket = false;
                        }
                        if (result.VideoOutput is { } segment)
                        {
                            inlineBytes += segment.MediaInfo?.ByteLength ?? VideoReadOutput.MaxBytes;
                            if (segment.MediaInfo is { HasAudio: true } info) decoded += (long)Math.Ceiling(info.DurationSeconds * 48_000);
                            socket = false;
                        }
                        break;
                }
            }
        }
        List<InputAudioBlock>? large = null;
        foreach (var clip in clips ?? [])
        {
            var type = MediaFormats.CanonicalMimeType(clip.MimeType);
            if (type is null || !type.StartsWith("audio/", StringComparison.Ordinal) || clip.MediaInfo?.DurationSeconds > MediaFormats.MaxAudioSeconds)
                throw new ArgumentException("Unsupported audio format or duration. Use a clip of at most 20 minutes.");
            long length = clip.MediaInfo?.ByteLength ?? 0;
            if (clip.OpenRead is null)
            {
                if (!Base64.IsValid(clip.Base64Data, out var bytes) || bytes == 0) throw new ArgumentException("Invalid audio input.");
                length = bytes;
            }
            else if (length <= 0)
            {
                await using var source = await clip.OpenRead(cancellationToken).ConfigureAwait(false);
                if (source?.CanSeek == true) length = source.Length;
            }
            decoded += clip.MediaInfo is { DurationSeconds: > 0 } info ? (long)Math.Ceiling(info.DurationSeconds * 48_000) : length;
            var urlSize = MediaFormats.AudioUrlBytes(type, length);
            if (urlSize <= MaxAudioUrl) inlineBytes += urlSize;
            else if (official) (large ??= []).Add(clip);
            else throw new ArgumentException("This endpoint requires inline audio. Choose a shorter clip (50 MiB encoded limit).");
        }
        if (decoded > 64L << 20 || inlineBytes >= 512L << 20)
            throw new ArgumentException("Audio or video exceeds the request budget. Use fewer or shorter clips.");
        UseSocket = socket && userAudio && large is null && clips is { Count: <= 16 };
        if (large is not null)
            foreach (var clip in large)
                _uploads[clip] = await files.GetOrUploadAsync(client, new Uri("https://api.openai.com/v1/files"), options.ApiKey, clip, cancellationToken).ConfigureAwait(false);
    }

    public JsonObject Audio(InputAudioBlock audio)
    {
        if (_uploads.TryGetValue(audio, out var id)) return new JsonObject { ["type"] = "input_audio", ["file_id"] = id };
        if (UseSocket)
        {
            var buffer = $"audio_{Buffers.Count}";
            Buffers.Add(audio);
            return new JsonObject { ["type"] = "content_part_buffer_reference", ["buffer_id"] = buffer };
        }
        var url = JsonValue.Create("")!;
        _audio.Add(url, audio);
        return new JsonObject { ["type"] = "input_audio", ["audio_url"] = url };
    }

    public bool IsVideoCall(InputToolCallBlock call)
    {
        if (call.Name is not (VideoReadOutput.ReadTool or VideoReadOutput.MetadataTool)
            || call.Input.ValueKind != JsonValueKind.Object || !call.Input.TryGetProperty("video_id", out var id)
            || id.ValueKind != JsonValueKind.String || !_videoIds.Contains(id.GetString()!)
            || !call.Input.TryGetProperty("call_id", out var callId) || callId.ValueKind != JsonValueKind.String || !callId.ValueEquals(call.Id.Value)
            || !call.Input.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
            || !type.ValueEquals(call.Name == VideoReadOutput.ReadTool ? "video_read_call" : "video_metadata_call"))
            return false;
        _videoCalls[call.Id.Value] = call.Name == VideoReadOutput.MetadataTool;
        return true;
    }

    public JsonObject ToolOutput(InputToolResultBlock result)
    {
        var id = result.Id.Value;
        if (_videoCalls.TryGetValue(id, out var metadata))
        {
            var reply = new JsonObject
            {
                ["type"] = metadata ? "video_metadata_call_output" : "video_read_call_output",
                ["execution"] = "client", ["call_id"] = id,
            };
            if (!metadata) reply["status"] = "completed";
            if (metadata && !result.IsError && result.Content.StartsWith('{'))
                reply["output"] = JsonNode.Parse(result.Content);
            else if (!metadata && !result.IsError && result.VideoOutput is { OpenRead: not null } segment)
            {
                var target = JsonValue.Create("")!;
                _segments.Add(target, segment);
                reply["output"] = target;
            }
            else reply["output"] = result.Content.Length > 0 ? result.Content : "The segment is unavailable. Request a shorter interval.";
            return reply;
        }
        JsonNode? output = result.Content;
        if (result.Audio is { Count: > 0 } clips)
        {
            var parts = new JsonArray();
            if (result.Content.Length > 0) parts.Add(new JsonObject { ["type"] = "input_text", ["text"] = result.Content });
            foreach (var audio in clips) parts.Add(Audio(audio));
            output = parts;
        }
        return new JsonObject { ["type"] = "function_call_output", ["call_id"] = id, ["output"] = output };
    }

    public HttpContent? Content(JsonObject body, bool gzip)
    {
        if (UseSocket)
        {
            SocketBody = body;
            return null;
        }
        return _audio.Count == 0 && _segments.Count == 0
            ? ModelRequestOptions.CreateContent(body, gzip) : new MediaContent(body, gzip, this);
    }

    private sealed class MediaContent : HttpContent
    {
        private readonly JsonObject _body;
        private readonly ResponsesMediaRequest _media;
        private readonly bool _gzip;

        public MediaContent(JsonObject body, bool gzip, ResponsesMediaRequest media)
        {
            (_body, _gzip, _media) = (body, gzip, media);
            Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            if (gzip) Headers.ContentEncoding.Add("gzip");
        }

        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await using var gzip = _gzip ? new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true) : null;
            await using var writer = new Utf8JsonWriter(gzip ?? stream, new JsonWriterOptions { Encoder = ModelRequestOptions.RequestJsonOptions.Encoder });
            await WriteAsync(_body, writer, cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask WriteAsync(JsonNode? node, Utf8JsonWriter writer, CancellationToken ct)
        {
            switch (node)
            {
                case null: writer.WriteNullValue(); break;
                case JsonObject obj:
                    writer.WriteStartObject();
                    foreach (var pair in obj)
                    {
                        writer.WritePropertyName(pair.Key);
                        await WriteAsync(pair.Value, writer, ct).ConfigureAwait(false);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonArray array:
                    writer.WriteStartArray();
                    foreach (var item in array) await WriteAsync(item, writer, ct).ConfigureAwait(false);
                    writer.WriteEndArray();
                    break;
                case JsonValue value when _media._audio.TryGetValue(value, out var audio):
                    await WriteAudioAsync(audio, writer, ct).ConfigureAwait(false);
                    break;
                case JsonValue value when _media._segments.TryGetValue(value, out var segment):
                    await using (var file = await segment.OpenRead!(ct).ConfigureAwait(false))
                    {
                        if (file is not { CanSeek: true } || file.Length is <= 0 or > VideoReadOutput.MaxBytes)
                            writer.WriteStringValue("Video segment unavailable. Read the segment again.");
                        else
                        {
                            using var json = await JsonDocument.ParseAsync(file, cancellationToken: ct).ConfigureAwait(false);
                            json.RootElement.WriteTo(writer);
                        }
                    }
                    break;
                default: node.WriteTo(writer, ModelRequestOptions.RequestJsonOptions); break;
            }
            if (writer.BytesPending >= 65536) await writer.FlushAsync(ct).ConfigureAwait(false);
        }

        private static async Task WriteAudioAsync(InputAudioBlock audio, Utf8JsonWriter writer, CancellationToken ct)
        {
            var prefix = $"data:{MediaFormats.CanonicalMimeType(audio.MimeType)};base64,";
            if (audio.OpenRead is null)
            {
                writer.WriteStringValueSegment(prefix, false);
                writer.WriteStringValueSegment(audio.Base64Data, true);
                return;
            }
            await using var source = await audio.OpenRead(ct).ConfigureAwait(false) ?? throw new InvalidDataException("Missing audio artifact.");
            const int chunkSize = 48 * 1024;
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                writer.WriteStringValueSegment(Encoding.UTF8.GetBytes(prefix), false);
                var total = prefix.Length;
                while (true)
                {
                    var read = await source.ReadAtLeastAsync(buffer.AsMemory(0, chunkSize), chunkSize, false, ct).ConfigureAwait(false);
                    Base64.EncodeToUtf8InPlace(buffer, read, out var written);
                    total += written;
                    if (total > MaxAudioUrl || total == prefix.Length) throw new InvalidDataException("Invalid inline audio size.");
                    writer.WriteStringValueSegment(buffer.AsSpan(0, written), read < chunkSize);
                    if (read < chunkSize) break;
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
    }
}
