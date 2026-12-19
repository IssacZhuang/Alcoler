using System.Text.Json;
using Alcoler.Adapters.Models;
using Alcoler.Adapters.Storage;
using Alcoler.Adapters.Tools;
using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Serialization;
using Alcoler.Contracts.Sessions;
using Alcoler.Contracts.Tools;
using Alcoler.Kernel.Context;
using Alcoler.Kernel.Runtime;
using Alcoler.Kernel.Tests.Models;
using Alcoler.Kernel.Tests.Storage;
using Xunit;

namespace Alcoler.Kernel.Tests.EndToEnd;

public sealed class ResponsesMediaTests
{
    private const string Complete = """{"type":"message","id":"msg_1","role":"assistant","content":[{"type":"output_text","text":"done"}]}""";

    [Fact]
    public async Task AudioOnlyInput_ReadAndResume_SendNativeAudioWithoutPersistingPayloads()
    {
        await using var harness = TestHarness.Create();
        var wav = MediaImportTests.Wave(4);
        await File.WriteAllBytesAsync(Path.Combine(harness.Root, "clip.wav"), wav);
        var encoded = Convert.ToBase64String(wav);
        using var handler = Reply((i, _) => i == 1
            ? """{"type":"function_call","id":"fc_1","call_id":"read","name":"Read","arguments":"{\"file_path\":\"clip.wav\"}"}"""
            : Complete);
        var model = Model(handler);
        SessionId id;
        await using (var runtime = TestHarness.BuildRuntimeFor(model, harness.Root))
        {
            var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
            id = session.Id;
            var source = new MemoryStream(wav);
            await SendAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), id, 0, "",
                Media: [new InputMediaAttachment("clip.wav", "audio/wav") { OpenRead = () => source }]));
            Assert.False(source.CanRead);
            Assert.Equal(2, handler.RequestBodies.Count);
            using var projection = runtime.Subscribe(id);
            var file = Assert.Single(Assert.Single(projection.Snapshot().Rows.OfType<UserMessageRow>()).Images!);
            Assert.Equal(4, file.MediaInfo!.DurationSeconds);
            Assert.Equal("audio/wav", file.MimeType);
            var stored = await runtime.Options.Store.LoadMessagesAsync(id, default);
            Assert.All(stored, m => Assert.DoesNotContain(encoded, AlcolerJson.Serialize(m.Message)));
        }
        await using var resumed = TestHarness.BuildRuntimeFor(model, harness.Root);
        await resumed.ResumeSessionAsync(id, default);
        await SendAsync(resumed, new SendTextCommand(StrongId.NewCommandId(), id, 0, "Compare both sounds"));
        Assert.Equal(3, handler.RequestBodies.Count);
        for (var i = 0; i < 3; i++)
        {
            var body = JsonElement.Parse(handler.RequestBodies[i]!);
            var input = body.GetProperty("input");
            Assert.DoesNotContain("alcoler-artifact", body.GetRawText());
            var audio = Assert.Single(Parts(input), e => Type(e) == "input_audio");
            Assert.Equal("data:audio/wav;base64," + encoded, audio.GetProperty("audio_url").GetString());
            if (i == 0) continue;
            var output = Assert.Single(input.EnumerateArray(), e => Type(e) == "function_call_output");
            Assert.Equal("read", output.GetProperty("call_id").GetString());
            Assert.Equal(audio.GetProperty("audio_url").GetString(), output.GetProperty("output")[0].GetProperty("audio_url").GetString());
        }
    }

    [Fact]
    public async Task RejectedAudioFailsExplicitlyButDoesNotBlockNextTextTurn()
    {
        await using var harness = TestHarness.Create();
        var count = 0;
        using var handler = new RecordingHandler((_, _) => ++count == 1
            ? new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"code":"invalid_audio","message":"Audio rejected by provider"}}"""),
            }
            : SegmentedStream.ToResponse("data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[" + Complete + "]}}\n\n"));
        await using var runtime = TestHarness.BuildRuntimeFor(Model(handler), harness.Root);
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        var attachment = new InputMediaAttachment("voice.wav", "audio/wav", Convert.ToBase64String(MediaImportTests.Wave()));
        using var projection = runtime.Subscribe(session.Id);
        await SubmitAndWaitAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "", Media: [attachment]), TurnOutcome.Failed);
        Assert.Single(handler.Requests);
        var events = await runtime.Options.Store.LoadDurableEventsAsync(session.Id, default);
        Assert.Single(events.Select(e => e.Event).OfType<TurnFailedEvent>());
        await SubmitAndWaitAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "Continue without audio"));
        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.DoesNotContain("data:audio/", handler.RequestBodies[1]);
        Assert.Contains("Media unavailable", handler.RequestBodies[1]);
        var file = Assert.Single(projection.Snapshot().Rows.OfType<UserMessageRow>().First().Images!);
        Assert.True(await runtime.Options.Artifacts.ExistsAsync(file.ArtifactUri, default));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SubscriptionRejection_FailsOnceAndAllowsTextAndFreshNativeAudio(bool attach, bool fromRead)
    {
        await using var harness = TestHarness.Create();
        var wav = MediaImportTests.Wave();
        var encoded = Convert.ToBase64String(wav);
        var clip = new InputMediaAttachment("clip.wav", "audio/wav", encoded);
        await File.WriteAllBytesAsync(Path.Combine(harness.Root, clip.FileName), wav);
        const string reason = "User subscription sharing supports text, image, and file input.";
        const string read = """{"type":"function_call","id":"fc_1","call_id":"read","name":"Read","arguments":"{\"file_path\":\"clip.wav\"}"}""";
        var rejectedRequest = fromRead ? 2 : 1;
        var count = 0;
        using var handler = new RecordingHandler((_, _) =>
        {
            if (++count == rejectedRequest)
                return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        error = new { code = "subscription_sharing_unsupported_capability", message = reason },
                    })),
                };
            var item = count < rejectedRequest ? read : Complete;
            return SegmentedStream.ToResponse("data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[" + item + "]}}\n\n");
        });
        var model = new OpenAiResponsesChatModel(new HttpClient(handler),
            new OpenAiResponsesModelOptions("gpt-6.3-astra", "", "https://test.invalid/v1") { AudioWebSocket = false },
            new ModelProperties(SupportsAudio: true), accessTokenSource: _ => ValueTask.FromResult("oauth"));
        await using var runtime = TestHarness.BuildRuntimeFor(model, harness.Root);
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);

        await SubmitAndWaitAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0,
            "Listen to clip.wav", Media: attach ? [clip] : null), TurnOutcome.Failed);
        Assert.Equal(rejectedRequest, handler.RequestBodies.Count);
        var rejected = JsonElement.Parse(handler.RequestBodies[^1]!).GetProperty("input");
        if (attach)
            Assert.Single(Parts(rejected), item => Type(item) == "input_audio");
        if (fromRead)
        {
            var result = Assert.Single(rejected.EnumerateArray(), item => Type(item) == "function_call_output");
            Assert.Equal("data:audio/wav;base64," + encoded, result.GetProperty("output")[0].GetProperty("audio_url").GetString());
        }

        await SubmitAndWaitAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "Continue with text"));
        Assert.DoesNotContain("data:audio/", handler.RequestBodies[^1]);
        await SubmitAndWaitAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "Listen again", Media: [clip]));
        Assert.Equal(rejectedRequest + 2, handler.RequestBodies.Count);
        var fresh = JsonElement.Parse(handler.RequestBodies[^1]!).GetProperty("input");
        Assert.Single(Parts(fresh), item => Type(item) == "input_audio");
        var events = await runtime.Options.Store.LoadDurableEventsAsync(session.Id, default);
        Assert.Equal(reason, Assert.Single(events.Select(e => e.Event).OfType<TurnFailedEvent>()).Error);
    }

    [Fact]
    public async Task RejectingANewClip_PreservesPreviouslyAcceptedAudio()
    {
        await using var harness = TestHarness.Create();
        var count = 0;
        using var handler = new RecordingHandler((_, _) => ++count == 2
            ? new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"code":"invalid_audio","message":"Audio rejected by provider"}}"""),
            }
            : SegmentedStream.ToResponse("data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[" + Complete + "]}}\n\n"));
        await using var runtime = TestHarness.BuildRuntimeFor(Model(handler), harness.Root);
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        var accepted = Convert.ToBase64String(MediaImportTests.Wave(1));
        var rejected = Convert.ToBase64String(MediaImportTests.Wave(2));
        await SendAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "",
            Media: [new InputMediaAttachment("first.wav", "audio/wav", accepted)]));
        await SubmitAndWaitAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "",
            Media: [new InputMediaAttachment("second.wav", "audio/wav", rejected)]), TurnOutcome.Failed);
        await SubmitAndWaitAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "Discuss the first recording"));
        Assert.Equal(3, handler.RequestBodies.Count);
        var remaining = Assert.Single(Parts(JsonElement.Parse(handler.RequestBodies[^1]!).GetProperty("input")), p => Type(p) == "input_audio");
        Assert.Equal("data:audio/wav;base64," + accepted, remaining.GetProperty("audio_url").GetString());
    }

    [Fact]
    public async Task RawPcmRequiresAnExplicitRateAndIsWrappedWithoutChangingSamples()
    {
        await using var harness = TestHarness.Create();
        var samples = new byte[32000];
        new Random(5).NextBytes(samples);
        var path = Path.Combine(harness.Root, "sound.pcm");
        await File.WriteAllBytesAsync(path, samples);
        var workspace = new LocalToolWorkspace(harness.Root);
        var context = new ToolExecutionContext(new SessionId("pcm"), harness.Root,
            JsonSerializer.SerializeToElement(new { file_path = path }), workspace, TimeProvider.System);
        var read = new ReadTool();
        Assert.True((await read.ExecuteAsync(context, default)).IsError);
        var result = await read.ExecuteAsync(context with
        {
            Input = JsonSerializer.SerializeToElement(new { file_path = path, sample_rate = 16000, start_seconds = 0.5 }),
        }, default);
        var media = Assert.IsType<ToolResultMedia>(Assert.Single(result.Content));
        Assert.Equal("audio/wav", media.MimeType);
        Assert.Equal(0.5, media.MediaInfo!.DurationSeconds);
        var wave = await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(harness.Root, "*.wav", SearchOption.AllDirectories)));
        Assert.Equal(samples[16000..], wave[44..]);
    }

    [Fact]
    public async Task InvalidBatchRollsBackAndIncompatibleModelsDoNotOpenAttachments()
    {
        await using var harness = TestHarness.Create();
        using var handler = Reply((_, _) => Complete);
        await using var runtime = TestHarness.BuildRuntimeFor(Model(handler), harness.Root);
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        var valid = new InputMediaAttachment("first.wav", "audio/wav", Convert.ToBase64String(MediaImportTests.Wave()));
        var invalid = new InputMediaAttachment("bad.wav", "audio/wav", "AQID");
        var ack = await runtime.SubmitAsync(new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "", Media: [valid, invalid]), default);
        Assert.False(ack.Accepted);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(harness.Root, "artifacts"), "*", SearchOption.AllDirectories));
        Assert.Empty(handler.Requests);
        await using var plain = harness.BuildRuntime();
        var text = await plain.CreateSessionAsync(new SessionOptions(harness.Root), default);
        ack = await plain.SubmitAsync(new SendTextCommand(StrongId.NewCommandId(), text.Id, 0, "",
            Media: [new InputMediaAttachment("secret.wav", "audio/wav") { OpenRead = () => throw new InvalidOperationException() }]), default);
        Assert.False(ack.Accepted);
        Assert.Contains("model", ack.RejectionReason);
    }

    [Fact]
    public async Task VideoRead_OnlyRegisteredIdAllowed_EvenWithAbsolutePathInCall()
    {
        var input = JsonElement.Parse("""{"type":"video_read_call","video_id":"/etc/unrelated.mp4"}""");
        var tool = new VideoReadTool(false);
        var result = await tool.ExecuteAsync(new ToolExecutionContext(new SessionId("s"), "", input, null!, TimeProvider.System), default);
        Assert.True(result.IsError);
        Assert.DoesNotContain("/etc/", Assert.IsType<ToolResultText>(Assert.Single(result.Content)).Text);
    }

    [Media.MediaDecoderTests.DecoderFact]
    public async Task SwitchingToTextAndBack_OmitsNativeCallsOnlyWhileVideoIsUnavailable()
    {
        await using var harness = TestHarness.Create();
        using var media = Reply((index, body) =>
        {
            if (index != 1) return Complete;
            var part = Assert.Single(Parts(body.GetProperty("input")), p => Type(p) == "input_video_reference");
            var id = part.GetProperty("video_id").GetString();
            return $$"""{"type":"video_metadata_call","execution":"client","id":"vm_1","call_id":"metadata","video_id":"{{id}}"}""";
        });
        using var text = Reply((_, _) => Complete);
        var plain = new OpenAiResponsesChatModel(new HttpClient(text), new OpenAiResponsesModelOptions("text", "test", "https://test.invalid/v1"));
        await using var runtime = harness.BuildRuntime(options => options with
        {
            Providers = [new ScriptedModelProvider(Model(media)), new ScriptedModelProvider(plain, "plain")],
        }, new VideoReadTool(true));
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        await SendAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "", Media:
            [new InputMediaAttachment("clip.webm", "video/webm", MediaImportTests.Vp9WebM),
             new InputMediaAttachment("voice.wav", "audio/wav", Convert.ToBase64String(MediaImportTests.Wave()))]));
        await SendAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "Summarize",
            ModelSelection: new ModelSelection("plain", "text")));
        var input = JsonElement.Parse(Assert.Single(text.RequestBodies)!).GetProperty("input");
        Assert.Contains("Media unavailable", input.GetRawText());
        Assert.DoesNotContain("data:audio/", input.GetRawText());
        Assert.DoesNotContain("video_id", input.GetRawText());
        Assert.DoesNotContain(input.EnumerateArray(), item => Type(item) is "function_call" or "function_call_output");
        await SendAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "Inspect again",
            ModelSelection: new ModelSelection("scripted", "test-model")));
        var restored = JsonElement.Parse(media.RequestBodies[^1]!).GetProperty("input");
        Assert.Contains(Parts(restored), part => Type(part) == "input_audio");
        Assert.Contains(Parts(restored), part => Type(part) == "input_video_reference");
        Assert.Contains(restored.EnumerateArray(), item => Type(item) == "video_metadata_call_output");
    }

    [Media.MediaDecoderTests.DecoderFact]
    public async Task EvictedVideoRead_IsDecodedAgainFromTheAuthorizedSource()
    {
        await using var harness = TestHarness.Create();
        var store = new FileArtifactStore(Path.Combine(harness.Root, "artifacts"));
        var session = new SessionId("video");
        using var movie = new MemoryStream(Convert.FromBase64String(MediaImportTests.Vp9WebM));
        var file = await store.ImportMediaAsync(session, "movie.webm", "video/webm", movie, default);
        var reference = new InputVideoReferenceBlock(InputVideoReferenceBlock.IdFor(file.Uri), file.FileName, file.MediaInfo)
            { OpenRead = ct => store.OpenReadAsync(file.Uri, ct) };
        var input = JsonSerializer.SerializeToElement(new { video_id = reference.VideoId, start_seconds = 0, end_seconds = 1,
            modalities = new[] { "frames" }, frames = new { fps = 2 } });
        var context = new ToolExecutionContext(session, harness.Root, input, new WorkspaceToolEnvironment(harness.Root, store),
            TimeProvider.System, VideoSources: new Dictionary<string, InputVideoReferenceBlock> { [reference.VideoId] = reference });
        var tool = new VideoReadTool(false);
        async Task<string> ReadAsync() => Assert.IsType<ToolResultMedia>(Assert.Single((await tool.ExecuteAsync(context, default)).Content)).ArtifactUri;
        var first = await ReadAsync();
        Assert.Equal(first, await ReadAsync());
        await store.DeleteAsync(first, default);
        var replacement = await ReadAsync();
        Assert.NotEqual(first, replacement);
        Assert.True(await store.ExistsAsync(replacement, default));
        Assert.True(await store.ExistsAsync(file.Uri, default));
    }

    [Media.MediaDecoderTests.DecoderFact]
    public async Task ClientVideo_RealReadAndSseLoop_ReplaysCallsAndTimestampedMedia()
    {
        await using var harness = TestHarness.Create();
        var webm = Convert.FromBase64String(MediaImportTests.Vp9WebM);
        await File.WriteAllBytesAsync(Path.Combine(harness.Root, "movie.webm"), webm);
        using var handler = Reply((index, body) =>
        {
            if (index == 1) return """{"type":"function_call","id":"fc_1","call_id":"read","name":"Read","arguments":"{\"file_path\":\"movie.webm\"}"}""";
            if (index >= 4) return Complete;
            var reference = Parts(body.GetProperty("input")).Single(p => Type(p) == "input_video_reference");
            var id = reference.GetProperty("video_id").GetString();
            return index == 2
                ? $$"""{"type":"video_metadata_call","execution":"client","id":"vm_1","call_id":"metadata","video_id":"{{id}}"}"""
                : $$"""{"type":"video_read_call","id":"vrc_1","call_id":"segment","status":"completed","video_id":"{{id}}","frames":{"fps":2},"start_seconds":0,"end_seconds":1,"modalities":["frames"],"compression":0.05}""";
        });
        var tools = DefaultToolSet.Create().Where(t => t is VideoReadTool).ToArray();
        await using var runtime = TestHarness.BuildRuntimeFor(Model(handler), harness.Root, extraTools: tools);
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        await SendAsync(runtime, new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "Inspect movie.webm"));
        Assert.Equal(4, handler.RequestBodies.Count);
        var body = JsonElement.Parse(handler.RequestBodies[^1]!);
        Assert.DoesNotContain(Convert.ToBase64String(webm), body.GetRawText());
        Assert.DoesNotContain("alcoler-artifact://", body.GetRawText());
        var offered = body.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal("client", Assert.Single(offered, t => Type(t) == "video_read").GetProperty("execution").GetString());
        Assert.DoesNotContain(offered, t => t.TryGetProperty("name", out var name) && name.GetString() is "VideoRead" or "VideoMetadata");
        var input = body.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(["video_metadata_call", "video_metadata_call_output", "video_read_call", "video_read_call_output"],
            input.Select(Type).OfType<string>().Where(t => t.StartsWith("video_", StringComparison.Ordinal)).ToArray());
        var metadata = Assert.Single(input, e => Type(e) == "video_metadata_call_output");
        Assert.Equal("metadata", metadata.GetProperty("call_id").GetString());
        Assert.Equal(16, metadata.GetProperty("output").GetProperty("width").GetInt32());
        var read = Assert.Single(input, e => Type(e) == "video_read_call");
        Assert.Equal("client", read.GetProperty("execution").GetString());
        Assert.Equal(0.05, read.GetProperty("compression").GetDouble());
        var output = Assert.Single(input, e => Type(e) == "video_read_call_output");
        Assert.Equal("segment", output.GetProperty("call_id").GetString());
        var frame = output.GetProperty("output").GetProperty("frames")[0];
        Assert.InRange(frame.GetProperty("timestamp_seconds").GetDouble(), 0, 1);
        Assert.StartsWith("data:image/jpeg;base64,", frame.GetProperty("image_url").GetString());
        Assert.Null(ModelRequestOptions.RequestJsonOptions.TypeInfoResolver);
        var stored = await runtime.Options.Store.LoadMessagesAsync(session.Id, default);
        Assert.All(stored, m => Assert.DoesNotContain("data:image/jpeg", AlcolerJson.Serialize(m.Message)));
    }

    [Fact]
    public void RepeatedCachedSegment_ConsumesTheRequestBudgetOnlyOnce()
    {
        var clip = new ToolResultMedia("segment", VideoReadOutput.MimeType, MediaInfo:
            new MediaInfo(1, 320, 320, 1, false) { ByteLength = VideoReadOutput.MaxBytes });
        var history = Enumerable.Range(0, 5).Select(_ => new ConversationMessage(StrongId.NewMessageId(), MessageRole.User,
            [new ToolResultPart(StrongId.NewPartId(), StrongId.NewToolCallId(), [clip])], DateTimeOffset.UtcNow)).ToArray();
        var media = ContextBuilder.DescribeMedia(history, video: true);
        var results = history.SelectMany(m => ContextBuilder.Project(m, media)).SelectMany(m => m.Content).OfType<InputToolResultBlock>().ToArray();
        Assert.Equal(5, results.Length);
        Assert.NotNull(results[^1].VideoOutput);
        Assert.All(results[..^1], result => { Assert.Null(result.VideoOutput); Assert.NotEmpty(result.Content); });
    }

    [Fact]
    public void TokenEstimatesUseDurationAndFrameSizeNotBase64Length()
    {
        static int Estimate(double seconds, string payload) => TokenEstimator.EstimateModelMessageTokens(new ModelInputMessage(MessageRole.User,
            [new InputAudioBlock("audio/wav", payload, new MediaInfo(seconds, 0, 0, 0, true))]));
        Assert.Equal(600, Estimate(61, "") - Estimate(1, new string('x', 150_000)));
        var budget = new MediaBudget();
        Assert.True(budget.Reserve("audio/wav", new MediaInfo(1200, 0, 0, 0, true)));
        Assert.False(budget.Reserve("audio/wav", new MediaInfo(500, 0, 0, 0, true)));
        Assert.True(budget.Reserve("video/webm", new MediaInfo(75, 320, 240, 30, true)));
        Assert.Equal(100, MediaBudget.Tokens(new MediaInfo(1, 320, 320, 1, false), true));
    }

    private static OpenAiResponsesChatModel Model(RecordingHandler handler) => new(new HttpClient(handler),
        new OpenAiResponsesModelOptions("gpt-6.3-astra", "test", "https://test.invalid/v1") { AudioWebSocket = false },
        new ModelProperties(SupportsImage: true, SupportsAudio: true, SupportsVideo: true));

    private static string? Type(JsonElement e) => e.TryGetProperty("type", out var type) ? type.GetString() : null;

    private static IEnumerable<JsonElement> Parts(JsonElement input) => input.EnumerateArray()
        .Where(e => e.TryGetProperty("content", out _)).SelectMany(e => e.GetProperty("content").EnumerateArray());

    private static RecordingHandler Reply(Func<int, JsonElement, string> reply)
    {
        RecordingHandler? handler = null;
        handler = new RecordingHandler((_, _) =>
        {
            var item = reply(handler!.Requests.Count, JsonElement.Parse(handler.RequestBodies[^1]!));
            return SegmentedStream.ToResponse("data: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":" + item + "}\n\n"
                + "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[" + item + "]}}\n\n");
        });
        return handler;
    }

    private static async Task SubmitAndWaitAsync(AgentRuntime runtime, SendTextCommand command, TurnOutcome expected = TurnOutcome.Completed)
    {
        var previous = runtime.GetSessionActivity(command.SessionId)?.CompletedTurnId;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ack = await runtime.SubmitAsync(command, timeout.Token);
        Assert.True(ack.Accepted, ack.RejectionReason);
        while (runtime.GetSessionActivity(command.SessionId) is not { Phase: TurnPhase.Idle } activity || activity.CompletedTurnId == previous)
            await Task.Delay(10, timeout.Token);
        Assert.Equal(expected, runtime.GetSessionActivity(command.SessionId)!.LastOutcome);
    }

    private static async Task SendAsync(AgentRuntime runtime, SendTextCommand command)
    {
        await SubmitAndWaitAsync(runtime, command);
        using var projection = runtime.Subscribe(command.SessionId);
        var events = await runtime.Options.Store.LoadDurableEventsAsync(command.SessionId, default);
        Assert.Empty(events.Select(e => e.Event).OfType<TurnFailedEvent>());
        Assert.Contains(projection.Snapshot().Rows.OfType<AssistantMessageRow>(), row => row.Parts.OfType<TextPart>().Any(p => p.Text == "done"));
    }
}
