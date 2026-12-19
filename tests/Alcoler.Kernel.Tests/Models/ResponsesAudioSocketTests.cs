using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcoler.Adapters.Models;
using Alcoler.Contracts.Models;
using Xunit;

namespace Alcoler.Kernel.Tests.Models;

public class ResponsesAudioSocketTests
{
    private static readonly InputAudioBlock SmallClip = new("audio/wav", "AQID");

    [Fact]
    public async Task OptInProviderUsesBuffersAndDecodesTheNativeStream()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var http = new HttpClient();
        var model = new OpenAiResponsesChatModel(http, new OpenAiResponsesModelOptions(
            "gpt-6.3-astra", "test-key", $"http://{listener.LocalEndpoint}/v1") { AudioWebSocket = true },
            new ModelProperties(SupportsAudio: true));
        var request = new ModelRequest([new ModelInputMessage(Contracts.Conversation.MessageRole.User,
            [new InputTextBlock("Listen"), SmallClip])], [], new ModelCallOptions());
        var client = model.StreamAsync(request, token).ToListAsync(token).AsTask();
        using var tcp = await listener.AcceptTcpClientAsync(token);
        using var stream = tcp.GetStream();
        using var socket = await AcceptAsync(stream, "/v1/responses", token);
        await ReadAppendAsync(socket, token);
        await AckAsync(socket, "appended", "audio_0", token);
        var create = await ReadAsync(socket, "response.create", token);
        var part = create.GetProperty("input")[0].GetProperty("content")[1];
        Assert.Equal("content_part_buffer_reference", part.GetProperty("type").GetString());
        Assert.Equal("audio_0", part.GetProperty("buffer_id").GetString());
        await SendAsync(socket, """{"type":"response.output_text.delta","item_id":"m_1","delta":"heard"}""", token);
        await SendAsync(socket, """{"type":"response.completed","response":{"status":"completed","output":[]}}""", token);
        var events = await client.WaitAsync(token);
        Assert.Contains(events, e => e is ModelTextDelta { Delta: "heard" });
        Assert.IsType<ModelStreamFinished>(events[^1]);
        Assert.Null(ModelRequestOptions.RequestJsonOptions.TypeInfoResolver);
    }

    [Fact]
    public async Task UploadsInOrderWithIndependentChunksAndReturnsFragmentedEventsThroughCompletion()
    {
        const int chunkSize = 256 * 1024;
        var bytes = new byte[chunkSize + 5];
        new Random(17).NextBytes(bytes);
        var stream = new MemoryStream(bytes);
        var opens = 0;
        var recording = new InputAudioBlock("audio/webm; codecs=opus", "not-base64")
        {
            OpenRead = token =>
            {
                Assert.True(token.CanBeCanceled);
                opens++;
                return ValueTask.FromResult<Stream?>(stream);
            },
        };
        var fallback = new InputAudioBlock("audio/m4a", "++//AA==");
        var events = await ExchangeAsync([recording, fallback], async (socket, token) =>
        {
            var create = await ReadAsync(socket, "content_part_buffer.create", token, "audio_0");
            var content = create.GetProperty("content");
            Assert.Equal("input_audio", content.GetProperty("type").GetString());
            Assert.Equal("audio/webm", content.GetProperty("format").GetProperty("type").GetString());
            Assert.False(content.GetProperty("format").TryGetProperty("sample_rate", out _));
            Assert.Equal(0, stream.Position);
            await AckAsync(socket, "created", "audio_0", token);

            var first = await ReadAsync(socket, "content_part_buffer.append", token, "audio_0");
            Assert.Equal(Convert.ToBase64String(bytes, 0, chunkSize), first.GetProperty("data").GetString());
            Assert.Equal(chunkSize, stream.Position);
            await AckAsync(socket, "appended", "audio_0", token);
            var second = await ReadAsync(socket, "content_part_buffer.append", token, "audio_0");
            Assert.Equal(Convert.ToBase64String(bytes, chunkSize, 5), second.GetProperty("data").GetString());
            await AckAsync(socket, "appended", "audio_0", token);

            var next = await ReadAsync(socket, "content_part_buffer.create", token, "audio_1");
            Assert.False(stream.CanRead);
            Assert.Equal("audio/mp4", next.GetProperty("content").GetProperty("format").GetProperty("type").GetString());
            await AckAsync(socket, "created", "audio_1", token);
            var last = await ReadAsync(socket, "content_part_buffer.append", token, "audio_1");
            Assert.Equal(fallback.Base64Data, last.GetProperty("data").GetString());
            await AckAsync(socket, "appended", "audio_1", token);

            var response = await ReadAsync(socket, "response.create", token);
            Assert.False(response.TryGetProperty("stream", out _));
            Assert.Equal("test-model", response.GetProperty("model").GetString());
            var parts = response.GetProperty("input")[0].GetProperty("content");
            Assert.Equal(2, parts.GetArrayLength());
            for (var i = 0; i < 2; i++)
            {
                Assert.Equal(2, parts[i].EnumerateObject().Count());
                Assert.Equal("content_part_buffer_reference", parts[i].GetProperty("type").GetString());
                Assert.Equal($"audio_{i}", parts[i].GetProperty("buffer_id").GetString());
            }
            await SendAsync(socket, "{\"type\":\"response.output_text.delta\",", token, final: false);
            await SendAsync(socket, "\"delta\":\"hello\"}", token);
            await SendAsync(socket, """{"type":"response.completed","response":{"output":[]}}""", token);
        });
        Assert.Equal(1, opens);
        Assert.Equal(2, events.Count);
        Assert.Equal("hello", events[0].GetProperty("delta").GetString());
        Assert.Equal("response.completed", events[1].GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("response.failed")]
    [InlineData("response.incomplete")]
    [InlineData("error")]
    public async Task ReturnsTheTerminalEventWithoutWaitingForPeerClose(string type)
    {
        var events = await ExchangeAsync([SmallClip], async (socket, token) =>
        {
            await AcceptRequestAsync(socket, token);
            await SendAsync(socket, JsonSerializer.Serialize(new { type, response = new { }, error = new { code = "test" } }), token);
        });
        Assert.Equal(type, Assert.Single(events).GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("""{"type":"content_part_buffer.appended","buffer_id":"audio_1"}""")]
    [InlineData("""{"type":"content_part_buffer.created","buffer_id":"audio_0"}""")]
    [InlineData("""{"type":"content_part_buffer.appended","buffer_id":"audio_0","stream_id":"other"}""")]
    [InlineData("""{"type":"error","error":{"message":"private-server-detail"}}""")]
    public async Task RejectsUnconfirmedAppendWithoutRetryOrExposingPeerErrors(string acknowledgment)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ExchangeAsync([SmallClip], async (socket, token) =>
        {
            await ReadAppendAsync(socket, token);
            await SendAsync(socket, acknowledgment, token);
        }));
        Assert.DoesNotContain("private-server-detail", error.ToString());
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task RejectsOversizedAcknowledgmentsAcrossFragments()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ExchangeAsync([SmallClip], async (socket, token) =>
        {
            await ReadAsync(socket, "content_part_buffer.create", token, "audio_0");
            await SendAsync(socket, new string(' ', 512 * 1024), token, final: false);
            await AckAsync(socket, "created", "audio_0", token);
        }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-json-private")]
    [InlineData("""{"type":null}""")]
    public async Task InvalidOrTruncatedResponseFailsWithoutLeakingData(string? frame)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ExchangeAsync([SmallClip], async (socket, token) =>
        {
            await AcceptRequestAsync(socket, token);
            await SendAsync(socket, """{"type":"response.created"}""", token);
            if (frame is null)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "private", token);
            else
                await SendAsync(socket, frame, token);
        }));
        Assert.DoesNotContain("private", error.ToString());
    }

    [Fact]
    public async Task SourceFailuresDoNotExposeSensitiveExceptionDetails()
    {
        var recording = SmallClip with { OpenRead = _ => throw new InvalidDataException("private-source-path") };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ExchangeAsync([recording], (_, _) => Task.CompletedTask));
        Assert.DoesNotContain("private-source-path", error.ToString());
    }

    [Fact]
    public async Task CancellationWhileWaitingForAnAcknowledgmentIsNotAProtocolFailure()
    {
        using var canceled = new CancellationTokenSource();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExchangeAsync([SmallClip], async (socket, token) =>
        {
            await ReadAsync(socket, "content_part_buffer.create", token, "audio_0");
            canceled.Cancel();
        }, canceled.Token));
        Assert.Equal(canceled.Token, error.CancellationToken);
    }

    [Fact]
    public async Task RejectsLimitViolationsAndInvalidSourcesBeforeConnecting()
    {
        const int mib = 1024 * 1024;
        var clipLimit = (50 * mib - "data:audio/wav;base64,".Length) / 4 * 3;
        await RejectAsync([Clip(clipLimit + 1)], "50 MiB");
        await RejectAsync([Clip(32 * mib), Clip(32 * mib + 1)], "64 MiB");
        await RejectAsync(Enumerable.Repeat(SmallClip, 17).ToArray(), "16");
        await RejectAsync([SmallClip with { Base64Data = "invalid" }], "base64");
        await RejectAsync([SmallClip with { MimeType = "audio/pcm" }], "format");
        await RejectAsync([SmallClip with { MediaInfo = new MediaInfo(1201, 0, 0, 0, true) }], "20 minutes");
        await RejectAsync([Clip(clipLimit), Clip(64 * mib - clipLimit)], "HTTPS");

        static InputAudioBlock Clip(long length) => new("audio/wav", "", new MediaInfo(10, 0, 0, 0, true) { ByteLength = length })
        {
            OpenRead = _ => throw new InvalidOperationException(),
        };

        static async Task RejectAsync(IReadOnlyList<InputAudioBlock> recordings, string expected)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "http://example.invalid/v1/responses");
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                ResponsesAudioSocket.RunAsync(request, new(), recordings, CancellationToken.None).ToListAsync().AsTask());
            Assert.Contains(expected, error.Message);
        }
    }

    private static async Task ReadAppendAsync(WebSocket socket, CancellationToken token)
    {
        await ReadAsync(socket, "content_part_buffer.create", token, "audio_0");
        await AckAsync(socket, "created", "audio_0", token);
        await ReadAsync(socket, "content_part_buffer.append", token, "audio_0");
    }

    private static async Task AcceptRequestAsync(WebSocket socket, CancellationToken token)
    {
        await ReadAppendAsync(socket, token);
        await AckAsync(socket, "appended", "audio_0", token);
        await ReadAsync(socket, "response.create", token);
    }

    private static ValueTask AckAsync(WebSocket socket, string operation, string id, CancellationToken token) =>
        SendAsync(socket, JsonSerializer.Serialize(new { type = $"content_part_buffer.{operation}", buffer_id = id }), token);

    private static ValueTask SendAsync(WebSocket socket, string json, CancellationToken token, bool final = true) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text, final, token);

    private static async Task<JsonElement> ReadAsync(WebSocket socket, string type, CancellationToken token, string? id = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.GetMemory(4096), token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            buffer.Advance(result.Count);
            Assert.True(buffer.WrittenCount <= 512 * 1024);
            if (result.EndOfMessage) break;
        }
        var message = JsonElement.Parse(buffer.WrittenSpan);
        Assert.Equal(type, message.GetProperty("type").GetString());
        if (id is not null) Assert.Equal(id, message.GetProperty("buffer_id").GetString());
        return message;
    }

    private static async Task<List<JsonElement>> ExchangeAsync(IReadOnlyList<InputAudioBlock> recordings,
        Func<WebSocket, CancellationToken, Task> respond, CancellationToken cancellationToken = default)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clientToken = cancellationToken.CanBeCanceled ? cancellationToken : timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var handshake = new HttpRequestMessage(HttpMethod.Post, $"http://{listener.LocalEndpoint}/v1/responses?test=1");
        handshake.Headers.Add("Authorization", "Bearer test-key");
        handshake.Headers.Add("session-id", "test-session");
        var content = recordings.Select((_, i) => new { type = "content_part_buffer_reference", buffer_id = $"audio_{i}" });
        var body = JsonSerializer.SerializeToNode(new { model = "test-model", stream = true, input = new[] { new { role = "user", content } } })!;
        var client = ResponsesAudioSocket.RunAsync(handshake, body.AsObject(), recordings, clientToken).ToListAsync().AsTask();

        var token = timeout.Token;
        using var tcp = await listener.AcceptTcpClientAsync(token);
        using var stream = tcp.GetStream();
        using var socket = await AcceptAsync(stream, "/v1/responses?test=1", token);
        await respond(socket, token);
        return await client.WaitAsync(token);
    }

    private static async Task<WebSocket> AcceptAsync(NetworkStream stream, string path, CancellationToken token)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal($"GET {path} HTTP/1.1", await reader.ReadLineAsync(token));
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
        {
            var fields = header.Split(':', 2);
            headers.Add(fields[0], fields[1].Trim());
        }
        Assert.Equal("Bearer test-key", headers["Authorization"]);
        if (path.EndsWith("?test=1", StringComparison.Ordinal)) Assert.Equal("test-session", headers["session-id"]);
        var key = headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key)));
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
            $"Connection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), token);
        return WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, Timeout.InfiniteTimeSpan);
    }
}
