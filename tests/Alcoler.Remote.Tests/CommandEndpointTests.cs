using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;
using Alcoler.Remote.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Alcoler.Remote.Tests;

[Collection("api-gateway")]
public sealed class CommandEndpointTests
{
    private static readonly TimeSpan StreamBudget = TimeSpan.FromSeconds(15);

    private readonly GatewayHarness _harness;

    public CommandEndpointTests(GatewayHarness harness) => _harness = harness;

    [Fact]
    public async Task SendText_IsAccepted_AndBumpsRevision()
    {
        var (sessionId, token) = await _harness.NewSessionAsync();

        using var response = await _harness.PostCommandAsync(
            sessionId, new SendTextCommand(StrongId.NewCommandId(), sessionId, BaseRevision: 0, Text: "hello gateway"), token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"accepted\":true", body, StringComparison.Ordinal);
        var ack = await ReadAckAsync(response);
        Assert.True(ack.Accepted);
        Assert.Equal(1, ack.Revision);
    }

    [Fact]
    public async Task MultipartUpload_RejectsOversizedRequestsAndStopsWhenRawBudgetIsExceeded()
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "multipart/form-data; boundary=files";
        context.Request.ContentLength = 1024L * 1024 * 1024;
        var error = Assert.Throws<BadHttpRequestException>(() => CommandUpload.OpenMultipart(context));
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, error.StatusCode);

        await using var source = new MemoryStream([1, 2, 3]);
        error = await Assert.ThrowsAsync<BadHttpRequestException>(() =>
            CommandUpload.BufferAsync(context, source, "a.mp3", "audio/mpeg", remaining: 2, CancellationToken.None));
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, error.StatusCode);
        source.Position = 0;
        var file = await CommandUpload.BufferAsync(context, source, "a.mp3", "audio/mpeg", remaining: 3, CancellationToken.None);
        Assert.Equal(3, file.Length);
    }

    [Fact]
    public async Task MultipartSendText_RejectsDuplicateOrMisorderedCommandFields()
    {
        var (session, token) = await _harness.NewSessionAsync();
        ConversationCommand command = new SendTextCommand(StrongId.NewCommandId(), session, 0, "");
        foreach (var duplicate in new[] { true, false })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"api/sessions/{session.Value}/commands");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var form = new MultipartFormDataContent();
            request.Content = form;
            if (duplicate)
                form.Add(new StringContent(GatewayHarness.Serialize(command)), "command");
            form.Add(new ByteArrayContent([1]), "media", "file.mp4");
            form.Add(new StringContent(GatewayHarness.Serialize(command)), "command");
            using var response = await _harness.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task MultipartSendText_BindsRawStreamsAndPreservesImagesAndIntent()
    {
        await using var runtime = new CommandRecordingRuntime();
        var harness = new CommandRecordingGatewayHarness(runtime);
        await harness.InitializeAsync();
        try
        {
            var (_, token) = await harness.PairAsync();
            var session = new SessionId("sess_media");
            var command = new SendTextCommand(StrongId.NewCommandId(), session, 7, "", PermissionMode.Edit,
                new ModelSelection("provider", "model", new ModelCallOptions("high", 4096)), SendTextDelivery.Guide,
                Images: [new InputImageBlock("image/png", "AQID")], Workflows: ["plan"], PlanEnabled: true);
            var video = new byte[96 * 1024 + 19];
            Random.Shared.NextBytes(video);
            using var response = await PostUploadAsync(harness, session, token, command,
                ("talk.WAV", "audio/x-wav", [4, 5, 6]),
                ("film.mov", "application/octet-stream", video),
                ("voice.webm", "audio/webm; codecs=opus", [7]),
                ("movie.webm", "video/webm", [8]));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True((await ReadAckAsync(response)).Accepted);
            var send = Assert.IsType<SendTextCommand>(runtime.Command);
            Assert.Equal(GatewayHarness.Serialize(command), GatewayHarness.Serialize(send with { Media = null }));
            Assert.NotNull(send.Media);
            Assert.Equal(["talk.WAV", "film.mov", "voice.webm", "movie.webm"], send.Media.Select(item => item.FileName));
            Assert.Equal(["audio/wav", "video/quicktime", "audio/webm", "video/webm"], send.Media.Select(item => item.MimeType));
            Assert.All(send.Media, item =>
            {
                Assert.NotNull(item.OpenRead);
                Assert.Null(item.Base64Data);
            });
            Assert.Equal(new byte[] { 4, 5, 6 }, runtime.UploadedBytes[0]);
            Assert.Equal(video, runtime.UploadedBytes[1]);
            Assert.Equal(new byte[] { 7 }, runtime.UploadedBytes[2]);
            Assert.Equal(new byte[] { 8 }, runtime.UploadedBytes[3]);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    public async Task MultipartSendText_RequiresAuthenticationAndMatchingSessionBeforeSubmission()
    {
        var (session, token) = await _harness.NewSessionAsync();
        var other = await _harness.CreateSessionAsync(token);
        var send = new SendTextCommand(StrongId.NewCommandId(), session, 0, "");
        using var unauthorized = await PostUploadAsync(_harness, session, null, send, ("a.mp3", "audio/mpeg", [1]));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var mismatch = await PostUploadAsync(_harness, other, token, send, ("a.mp3", "audio/mpeg", [1]));
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        using var error = await mismatch.ReadJsonAsync();
        Assert.Equal("session_mismatch", error.RootElement.GetProperty("error").GetString());
        using var valid = await PostUploadAsync(_harness, session, token, send, ("a.mp3", "audio/mpeg", [1]));
        Assert.True((await ReadAckAsync(valid)).Accepted);
    }

    [Theory]
    [InlineData("unsupported.flac", "audio/flac")]
    [InlineData("unsafe.mp4", "text/html")]
    [InlineData("wrong.wav", "video/mp4")]
    [InlineData("../outside.mov", "video/quicktime")]
    [InlineData("not-media.png", "image/png")]
    [InlineData("unknown.bin", "audio/mp3")]
    public async Task MultipartSendText_RejectsUnsupportedOrUnsafeFiles(string name, string mime)
    {
        var (session, token) = await _harness.NewSessionAsync();
        var command = new SendTextCommand(StrongId.NewCommandId(), session, 0, "");
        using var response = await PostUploadAsync(_harness, session, token, command, (name, mime, [1]));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task MultipartSendText_RejectsEmptyFilesInlineSourcesAndNonSendCommands()
    {
        var (session, token) = await _harness.NewSessionAsync();
        var send = new SendTextCommand(StrongId.NewCommandId(), session, 0, "");
        var inline = send with { Media = [new InputMediaAttachment("a.wav", "audio/wav", "AQID")] };
        using var missing = await PostUploadAsync(_harness, session, token, send);
        using var empty = await PostUploadAsync(_harness, session, token, send, ("a.mp3", "audio/mpeg", []));
        using var mixed = await PostUploadAsync(_harness, session, token, inline, ("b.mp3", "audio/mpeg", [2]));
        using var json = await _harness.PostCommandAsync(session, inline, token);
        using var wrongType = await PostUploadAsync(_harness, session, token,
            new StopCommand(StrongId.NewCommandId(), session, 0), ("a.mp3", "audio/mpeg", [1]));
        foreach (var response in new[] { missing, empty, mixed, json, wrongType })
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var legacy = await _harness.PostCommandAsync(session, send with { Images = [new InputImageBlock("image/png", "AQID")] }, token);
        Assert.True((await ReadAckAsync(legacy)).Accepted);
    }

    [Fact]
    public async Task MultipartSendText_CountsImagesAndFilesAgainstOneLimit()
    {
        var (session, token) = await _harness.NewSessionAsync();
        var send = new SendTextCommand(StrongId.NewCommandId(), session, 0, "",
            Images: Enumerable.Repeat(new InputImageBlock("image/png", "AQID"), 7).ToArray());
        using var tooMany = await PostUploadAsync(_harness, session, token, send,
            ("video.avi", "video/avi", [1]), ("audio.m4a", "audio/x-m4a", [2]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooMany.StatusCode);
        using var atLimit = await PostUploadAsync(_harness, session, token, send, ("film.mkv", null, [1]));
        Assert.True((await ReadAckAsync(atLimit)).Accepted);
    }

    private static async Task<HttpResponseMessage> PostUploadAsync(
        GatewayHarness harness, SessionId session, string? token, ConversationCommand command,
        params (string FileName, string? MimeType, byte[] Bytes)[] uploads)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/sessions/{session.Value}/commands");
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var multipart = new MultipartFormDataContent();
        request.Content = multipart;
        multipart.Add(new StringContent(GatewayHarness.Serialize(command), Encoding.UTF8), "command");
        foreach (var (name, mime, bytes) in uploads)
        {
            var content = new ByteArrayContent(bytes);
            if (mime is not null)
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(mime);
            multipart.Add(content, "media", name);
        }
        return await harness.Client.SendAsync(request);
    }

    [Fact]
    public async Task SendText_WithExplicitModelSelection_PassesReasoningOptionsToRuntime()
    {
        await using var runtime = new CommandRecordingRuntime();
        var harness = new CommandRecordingGatewayHarness(runtime);
        await harness.InitializeAsync();
        try
        {
            var (_, token) = await harness.PairAsync();
            const string body = """{"$type":"send_text","commandId":"cmd_model_selection","sessionId":"sess_model_selection","baseRevision":7,"text":"selected model","modelSelection":{"providerId":"provider-custom","modelId":"model-custom","options":{"reasoningLevel":"high","maxOutputTokens":8192}}}""";

            using var response = await harness.SendWithTokenAsync(
                HttpMethod.Post, "api/sessions/sess_model_selection/commands", token, body);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var ack = await ReadAckAsync(response);
            Assert.True(ack.Accepted);
            var command = Assert.IsType<SendTextCommand>(runtime.Command);
            Assert.Equal(new CommandId("cmd_model_selection"), command.CommandId);
            Assert.Equal(new SessionId("sess_model_selection"), command.SessionId);
            Assert.Equal(7, command.BaseRevision);
            Assert.Equal("selected model", command.Text);
            Assert.Equal(
                new ModelSelection("provider-custom", "model-custom", new ModelCallOptions("high", 8192)),
                command.ModelSelection);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("send_queued_now")]
    [InlineData("remove_queued_input")]
    public async Task QueueCommand_PassesTargetAndRevisionToRuntime(string type)
    {
        await using var runtime = new CommandRecordingRuntime();
        var harness = new CommandRecordingGatewayHarness(runtime);
        await harness.InitializeAsync();
        try
        {
            var (_, token) = await harness.PairAsync();
            var body = $$"""{"$type":"{{type}}","commandId":"cmd_queue_action","sessionId":"sess_queue_action","baseRevision":7,"targetCommandId":"cmd_queued"}""";

            using var response = await harness.SendWithTokenAsync(
                HttpMethod.Post, "api/sessions/sess_queue_action/commands", token, body);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True((await ReadAckAsync(response)).Accepted);
            var command = Assert.IsAssignableFrom<ConversationCommand>(runtime.Command);
            Assert.Equal(new CommandId("cmd_queue_action"), command.CommandId);
            Assert.Equal(new SessionId("sess_queue_action"), command.SessionId);
            Assert.Equal(7, command.BaseRevision);
            var target = type == "send_queued_now"
                ? Assert.IsType<SendQueuedNowCommand>(command).TargetCommandId
                : Assert.IsType<RemoveQueuedInputCommand>(command).TargetCommandId;
            Assert.Equal(new CommandId("cmd_queued"), target);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    public async Task RewindCommand_PassesTargetMessageToRuntime()
    {
        await using var runtime = new CommandRecordingRuntime();
        var harness = new CommandRecordingGatewayHarness(runtime);
        await harness.InitializeAsync();
        try
        {
            var (_, token) = await harness.PairAsync();
            const string body = """{"$type":"rewind_conversation","commandId":"cmd_rewind","sessionId":"sess_rewind","baseRevision":4,"targetMessageId":"msg_target"}""";

            using var response = await harness.SendWithTokenAsync(
                HttpMethod.Post, "api/sessions/sess_rewind/commands", token, body);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True((await ReadAckAsync(response)).Accepted);
            var command = Assert.IsType<RewindConversationCommand>(runtime.Command);
            Assert.Equal(new CommandId("cmd_rewind"), command.CommandId);
            Assert.Equal(new SessionId("sess_rewind"), command.SessionId);
            Assert.Equal(4, command.BaseRevision);
            Assert.Equal(new MessageId("msg_target"), command.TargetMessageId);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    public async Task SendText_SessionIdMismatchingRoute_IsRejected()
    {
        var (_, token) = await _harness.PairAsync();
        var routedSession = await _harness.CreateSessionAsync(token);
        var otherSession = await _harness.CreateSessionAsync(token);

        using var response = await _harness.PostCommandAsync(
            routedSession, new SendTextCommand(StrongId.NewCommandId(), otherSession, BaseRevision: 0, Text: "wrong route"), token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = await response.ReadJsonAsync();
        Assert.Equal("session_mismatch", document.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task SendText_WithoutDiscriminator_IsRejected()
    {
        var (sessionId, token) = await _harness.NewSessionAsync();
        var body = GatewayHarness.Serialize(new
        {
            commandId = StrongId.NewCommandId().Value,
            sessionId = sessionId.Value,
            baseRevision = 0,
            text = "missing type discriminator",
        });

        using var response = await _harness.SendWithTokenAsync(
            HttpMethod.Post, $"api/sessions/{sessionId.Value}/commands", token, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = await response.ReadJsonAsync();
        Assert.Equal("bad_request", document.RootElement.GetProperty("error").GetString());
        Assert.Equal("command", document.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task SendText_WithStaleBaseRevision_IsAcknowledgedAsRejected()
    {
        var (sessionId, token) = await _harness.NewSessionAsync();
        using var accepted = await _harness.PostCommandAsync(
            sessionId, new SendTextCommand(StrongId.NewCommandId(), sessionId, BaseRevision: 0, Text: "first"), token);
        var firstAck = await ReadAckAsync(accepted);
        Assert.True(firstAck.Accepted);

        using var stale = await _harness.PostCommandAsync(
            sessionId, new SendTextCommand(StrongId.NewCommandId(), sessionId, BaseRevision: 0, Text: "second"), token);

        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        var staleAck = await ReadAckAsync(stale);
        Assert.False(staleAck.Accepted);
        Assert.False(string.IsNullOrEmpty(staleAck.RejectionReason));
        Assert.Equal(firstAck.Revision, staleAck.Revision);
    }

    [Fact]
    public async Task ResolveInteraction_ClearsPendingPermissionInView()
    {
        var (sessionId, token) = await _harness.NewSessionAsync();
        var interactionId = _harness.Runtime.SeedPendingPermission(sessionId);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var socket = await WebSocketFrames.ConnectAsync(
            new Uri($"{_harness.BaseAddress}api/sessions/{sessionId.Value}/stream?token={Uri.EscapeDataString(token)}"),
            cancellation.Token);
        try
        {
            var snapshotFrame = await WebSocketFrames.ReceiveUntilAsync(
                socket,
                document => document.RootElement.GetProperty("type").GetString() == "snapshot",
                StreamBudget);
            Assert.NotNull(snapshotFrame);
            using var snapshot = JsonDocument.Parse(snapshotFrame!);
            var state = snapshot.RootElement.GetProperty("snapshot").GetProperty("state");
            Assert.Equal("shell", state.GetProperty("pendingPermission").GetProperty("toolName").GetString());

            using var resolved = await _harness.PostCommandAsync(
                sessionId,
                new ResolveInteractionCommand(
                    StrongId.NewCommandId(),
                    sessionId,
                    BaseRevision: 0,
                    interactionId,
                    PermissionDecision: PermissionDecision.Allow),
                token);
            var ack = await ReadAckAsync(resolved);
            Assert.True(ack.Accepted);

            var clearedFrame = await WebSocketFrames.ReceiveUntilAsync(
                socket,
                document =>
                {
                    if (document.RootElement.GetProperty("type").GetString() != "delta")
                        return false;
                    foreach (var op in document.RootElement.GetProperty("delta").GetProperty("ops").EnumerateArray())
                    {
                        if (op.GetProperty("$type").GetString() != "state_patch")
                            continue;
                        var patched = op.GetProperty("state");
                        return !patched.TryGetProperty("pendingPermission", out var pending) ||
                            pending.ValueKind == JsonValueKind.Null;
                    }
                    return false;
                },
                StreamBudget);
            Assert.NotNull(clearedFrame);
        }
        finally
        {
            socket.Abort();
            socket.Dispose();
        }
    }

    private sealed class CommandRecordingGatewayHarness(IAgentRuntime runtime) : GatewayHarness
    {
        protected override RemoteGatewayOptions CreateOptions(int port) => new()
        {
            Runtime = () => runtime,
            Port = port,
            DataDirectory = DataDirectory,
            ProductVersion = Version,
        };
    }

    private sealed class CommandRecordingRuntime : IAgentRuntime
    {
        public ConversationCommand? Command { get; private set; }
        public List<byte[]> UploadedBytes { get; } = [];

        public ValueTask<CommandAck> SubmitAsync(ConversationCommand command, CancellationToken cancellationToken)
        {
            Command = command;
            if (command is SendTextCommand { Media: { } uploads })
            {
                foreach (var upload in uploads)
                {
                    using var source = upload.OpenRead!();
                    using var copy = new MemoryStream();
                    source.CopyTo(copy);
                    UploadedBytes.Add(copy.ToArray());
                }
            }
            return ValueTask.FromResult(CommandAck.AcceptedAt(command.CommandId, command.BaseRevision + 1));
        }

        public ValueTask<SessionHandle> CreateSessionAsync(SessionOptions options, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<SessionHandle> ResumeSessionAsync(SessionId sessionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<IReadOnlyList<SessionSummary>> ListSessionsAsync(
            string? workspaceRoot, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<int> UnloadIdleSessionsAsync(
            TimeSpan idleThreshold, SessionId? keepOpen, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public IConversationProjection Subscribe(SessionId sessionId) => throw new NotSupportedException();

        public IConversationProjection? TryObserve(SessionId sessionId) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<CommandAck> ReadAckAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<CommandAck>(body, GatewayJson.Options)
            ?? throw new InvalidOperationException("The response carried no command ack.");
    }
}
