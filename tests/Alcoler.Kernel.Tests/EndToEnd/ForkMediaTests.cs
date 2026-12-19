using System.Text.Json;
using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;
using Alcoler.Kernel.Runtime;
using Alcoler.Kernel.Tests.Storage;
using Xunit;

namespace Alcoler.Kernel.Tests.EndToEnd;

public sealed class ForkMediaTests
{
    [Fact]
    public async Task ForkAfterParentPurge_ReplaysLocalAudioVideoAndNativeSegment()
    {
        await using var harness = ScriptedCallHarness.Create(
            [new ModelTextDelta("replayed"), new ModelStreamFinished(ModelFinishReason.Stop)]);
        harness.OverrideModel = new MediaModel(harness.Model);
        await using var runtime = harness.BuildRuntime();
        var parent = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        var artifacts = runtime.Options.Artifacts;
        var wave = MediaImportTests.Wave();
        using var stream = new MemoryStream(wave);
        var audio = await artifacts.ImportMediaAsync(parent.Id, "voice.wav", "audio/wav", stream, default);
        var attachment = new FilePart(StrongId.NewPartId(), audio.Uri, audio.MimeType, audio.FileName, MediaInfo: audio.MediaInfo);
        var movie = Convert.FromBase64String(MediaImportTests.Vp9WebM);
        var video = await artifacts.SaveAsync(parent.Id, "movie.webm", "video/webm", movie, default);
        var videoInfo = new MediaInfo(1, 16, 16, 25, false) { ByteLength = movie.Length };
        var videoId = InputVideoReferenceBlock.IdFor(video.Uri);
        var json = """{"frames":[]}"""u8.ToArray();
        var segment = await artifacts.SaveAsync(parent.Id, "segment.json", VideoReadOutput.MimeType, json, default);
        var segmentInfo = new MediaInfo(0.5, 16, 16, 2, false) { ByteLength = json.Length };
        var read = StrongId.NewToolCallId();
        var metadata = StrongId.NewToolCallId();
        var frames = StrongId.NewToolCallId();
        var boundary = await StoreTurnAsync(runtime, parent.Id,
            Message(MessageRole.User, new TextPart(StrongId.NewPartId(), "compare"), attachment),
            Message(MessageRole.Assistant, new ToolCallPart(StrongId.NewPartId(), read, "Read",
                JsonSerializer.SerializeToElement(new { file_path = "movie.webm" }))),
            Message(MessageRole.User, new ToolResultPart(StrongId.NewPartId(), read,
                [new ToolResultMedia(video.Uri, video.MimeType, video.FileName, videoInfo),
                 new ToolResultMedia(audio.Uri, audio.MimeType, audio.FileName, audio.MediaInfo)])),
            Message(MessageRole.Assistant,
                new ToolCallPart(StrongId.NewPartId(), metadata, VideoReadOutput.MetadataTool,
                    JsonSerializer.SerializeToElement(new { type = "video_metadata_call", call_id = metadata.Value, video_id = videoId })),
                new ToolCallPart(StrongId.NewPartId(), frames, VideoReadOutput.ReadTool,
                    JsonSerializer.SerializeToElement(new { type = "video_read_call", call_id = frames.Value, video_id = videoId,
                        start_seconds = 0, end_seconds = 0.5, frames = new { fps = 2 } }))),
            Message(MessageRole.User,
                new ToolResultPart(StrongId.NewPartId(), metadata, [new ToolResultText("{}")]),
                new ToolResultPart(StrongId.NewPartId(), frames,
                    [new ToolResultMedia(segment.Uri, segment.MimeType, segment.FileName, segmentInfo)])));

        var fork = await runtime.ForkSessionAsync(parent.Id, boundary, default);
        var durable = JsonSerializer.Serialize(await runtime.Options.Store.LoadDurableEventsAsync(fork.Id, default));
        Assert.DoesNotContain(parent.Id.Value, durable);
        Assert.DoesNotContain(videoId, durable);
        await runtime.SetSessionArchivedAsync(parent.Id, true, default);
        Assert.Equal(1, await runtime.DeleteArchivedSessionsAsync(default));
        Assert.Null(await runtime.Options.Store.GetSessionAsync(parent.Id, default));
        Assert.False(Directory.Exists(Path.Combine(harness.Root, "artifacts", parent.Id.Value)));
        await runtime.DisposeAsync();

        await using var resumed = harness.BuildRuntime();
        await resumed.ResumeSessionAsync(fork.Id, default);
        using var projection = resumed.Subscribe(fork.Id);
        var rows = projection.Snapshot().Rows;
        var file = Assert.Single(Assert.Single(rows.OfType<UserMessageRow>()).Images!);
        Assert.Equal(attachment with { ArtifactUri = file.ArtifactUri }, file);
        var calls = rows.OfType<ToolCallRow>().ToDictionary(row => row.Id);
        var toolVideo = Assert.IsType<ToolResultMedia>(calls[read].Output![0]);
        Assert.Equal(file.ArtifactUri, Assert.IsType<ToolResultMedia>(calls[read].Output![1]).ArtifactUri);
        var toolSegment = Assert.IsType<ToolResultMedia>(Assert.Single(calls[frames].Output!));
        foreach (var uri in new[] { file.ArtifactUri, toolVideo.ArtifactUri, toolSegment.ArtifactUri })
            Assert.StartsWith($"alcoler-artifact://{fork.Id.Value}/", uri);
        Assert.Equal(3, Directory.GetFiles(Path.Combine(harness.Root, "artifacts", fork.Id.Value)).Length);
        var forkId = InputVideoReferenceBlock.IdFor(toolVideo.ArtifactUri);
        Assert.NotEqual(videoId, forkId);
        Assert.Contains(forkId, durable);
        Assert.Equal(forkId, calls[metadata].Input.GetProperty("video_id").GetString());
        Assert.Equal(forkId, calls[frames].Input.GetProperty("video_id").GetString());
        Assert.Equal(2, calls[frames].Input.GetProperty("frames").GetProperty("fps").GetInt32());

        Assert.True((await resumed.SubmitAsync(new SendTextCommand(StrongId.NewCommandId(), fork.Id, 0, "continue"), default)).Accepted);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (projection.Snapshot() is var snapshot && (snapshot.State.Phase != TurnPhase.Idle ||
            !snapshot.Rows.OfType<AssistantMessageRow>().Any(row => row.Parts.OfType<TextPart>().Any(p => p.Text == "replayed"))))
            await Task.Delay(10, timeout.Token);
        var blocks = Assert.Single(harness.Model.Requests).Messages.SelectMany(message => message.Content).ToArray();
        var reference = Assert.Single(blocks.OfType<InputVideoReferenceBlock>());
        Assert.Equal(forkId, reference.VideoId);
        Assert.Equal(videoInfo, reference.MediaInfo);
        var results = blocks.OfType<InputToolResultBlock>().ToDictionary(result => result.Id);
        Assert.Equal(segmentInfo, results[frames].VideoOutput!.MediaInfo);
        await AssertPayloadAsync(Assert.Single(blocks.OfType<InputAudioBlock>()).OpenRead!, wave);
        await AssertPayloadAsync(Assert.Single(results[read].Audio!).OpenRead!, wave);
        await AssertPayloadAsync(reference.OpenRead!, movie);
        await AssertPayloadAsync(results[frames].VideoOutput!.OpenRead!, json);
    }

    [Fact]
    public async Task ForkCopiesOnlySelectedVideoAndLeavesLegacyImageReferencesAlone()
    {
        await using var harness = ScriptedCallHarness.Create();
        await using var runtime = harness.BuildRuntime();
        var parent = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        var video = await runtime.Options.Artifacts.SaveAsync(parent.Id, "movie.webm", "video/webm",
            Convert.FromBase64String(MediaImportTests.Vp9WebM), default);
        var file = new FilePart(StrongId.NewPartId(), video.Uri, video.MimeType, video.FileName, ProviderReady: false);
        var image = new FilePart(StrongId.NewPartId(), $"alcoler-artifact://{parent.Id.Value}/old.png", "image/png");
        var boundary = await StoreTurnAsync(runtime, parent.Id, Message(MessageRole.User, file, image));
        var excluded = Message(MessageRole.User, new TextPart(StrongId.NewPartId(), "later"),
            new FilePart(StrongId.NewPartId(), $"alcoler-artifact://{parent.Id.Value}/missing.wav", "audio/wav"));
        var store = runtime.Options.Store;
        await store.AppendMessagesAsync(parent.Id, [excluded], await store.GetNextMessageSequenceAsync(parent.Id, default), default);

        var fork = await runtime.ForkSessionAsync(parent.Id, boundary, default);
        using var projection = runtime.Subscribe(fork.Id);
        var files = Assert.Single(projection.Snapshot().Rows.OfType<UserMessageRow>()).Images!;
        Assert.StartsWith($"alcoler-artifact://{fork.Id.Value}/", files[0].ArtifactUri);
        Assert.Equal(file with { ArtifactUri = files[0].ArtifactUri }, files[0]);
        Assert.Equal(image, files[1]);
    }

    [Fact]
    public async Task EvictedSegment_ForkRetainsSourceWithoutDanglingParentReference()
    {
        await using var harness = ScriptedCallHarness.Create();
        await using var runtime = harness.BuildRuntime();
        var parent = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        var artifacts = runtime.Options.Artifacts;
        var movie = await artifacts.SaveAsync(parent.Id, "movie.webm", "video/webm", Convert.FromBase64String(MediaImportTests.Vp9WebM), default);
        var segment = await artifacts.SaveAsync(parent.Id, "segment.json", VideoReadOutput.MimeType, "{}"u8.ToArray(), default);
        var call = StrongId.NewToolCallId();
        var boundary = await StoreTurnAsync(runtime, parent.Id,
            Message(MessageRole.User, new FilePart(StrongId.NewPartId(), movie.Uri, movie.MimeType, movie.FileName)),
            Message(MessageRole.Assistant, new ToolCallPart(StrongId.NewPartId(), call, VideoReadOutput.ReadTool,
                JsonSerializer.SerializeToElement(new { type = "video_read_call", call_id = call.Value, video_id = InputVideoReferenceBlock.IdFor(movie.Uri) }))),
            Message(MessageRole.User, new ToolResultPart(StrongId.NewPartId(), call,
                [new ToolResultMedia(segment.Uri, segment.MimeType, segment.FileName)])));
        await artifacts.DeleteAsync(segment.Uri, default);
        var child = await runtime.ForkSessionAsync(parent.Id, boundary, default);
        var durable = JsonSerializer.Serialize(await runtime.Options.Store.LoadDurableEventsAsync(child.Id, default));
        Assert.DoesNotContain(parent.Id.Value, durable);
        Assert.Contains(VideoReadOutput.Unavailable, durable);
        using var projection = runtime.Subscribe(child.Id);
        var source = Assert.Single(Assert.Single(projection.Snapshot().Rows.OfType<UserMessageRow>()).Images!);
        Assert.True(await artifacts.ExistsAsync(source.ArtifactUri, default));
    }

    [Fact]
    public async Task OversizedSegment_RollsBackOnlyNewForkArtifacts()
    {
        await using var harness = ScriptedCallHarness.Create();
        await using var runtime = harness.BuildRuntime();
        var parent = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        var artifacts = runtime.Options.Artifacts;
        var audio = await artifacts.SaveAsync(parent.Id, "voice.wav", "audio/wav", MediaImportTests.Wave(), default);
        var segment = await artifacts.SaveAsync(parent.Id, "segment.json", VideoReadOutput.MimeType, "{}"u8.ToArray(), default);
        var root = Path.Combine(harness.Root, "artifacts");
        using (var file = File.OpenWrite(Path.Combine(root, parent.Id.Value, Path.GetFileName(segment.Uri))))
            file.SetLength(VideoReadOutput.MaxBytes + 1);
        var boundary = await StoreTurnAsync(runtime, parent.Id,
            Message(MessageRole.User, new FilePart(StrongId.NewPartId(), audio.Uri, audio.MimeType, audio.FileName),
                new ToolResultPart(StrongId.NewPartId(), StrongId.NewToolCallId(),
                    [new ToolResultMedia(segment.Uri, segment.MimeType, segment.FileName)])));

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ForkSessionAsync(parent.Id, boundary, default).AsTask());
        Assert.Equal(parent.Id, Assert.Single(await runtime.ListSessionsAsync(harness.Root, 10, default)).Id);
        Assert.True(await artifacts.ExistsAsync(audio.Uri, default));
        Assert.True(await artifacts.ExistsAsync(segment.Uri, default));
        Assert.Equal(2, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length);
    }

    private static ConversationMessage Message(MessageRole role, params MessagePart[] parts) =>
        new(StrongId.NewMessageId(), role, parts, DateTimeOffset.UtcNow);

    private static async Task<MessageId> StoreTurnAsync(AgentRuntime runtime, SessionId session, params ConversationMessage[] history)
    {
        var store = runtime.Options.Store;
        var tail = Message(MessageRole.Assistant, new TextPart(StrongId.NewPartId(), "done"));
        ConversationMessage[] messages = [.. history, tail];
        await store.AppendMessagesAsync(session, messages, 0, default);
        var sequence = (await store.LoadDurableEventsAsync(session, default)).Max(entry => entry.Sequence);
        var events = messages.Select(message => new SequencedEvent(++sequence, session, message.CreatedAt,
            SessionRestore.MessageCommitted(message))).ToList();
        events.Add(new SequencedEvent(++sequence, session, tail.CreatedAt, new TurnCompletedEvent(StrongId.NewTurnId(), TurnOutcome.Completed)));
        await store.AppendDurableEventsAsync(events, default);
        return tail.Id;
    }

    private static async Task AssertPayloadAsync(Func<CancellationToken, ValueTask<Stream?>> open, byte[] expected)
    {
        await using var stream = await open(default);
        Assert.NotNull(stream);
        Assert.Equal(expected.Length, stream.Length);
        var bytes = new byte[expected.Length];
        await stream.ReadExactlyAsync(bytes);
        Assert.Equal(expected, bytes);
    }

    private sealed class MediaModel(IChatModel inner) : IChatModel
    {
        public ModelDescriptor Descriptor => inner.Descriptor;
        public bool SupportsAudioInput => true;
        public bool SupportsAudioToolResult => true;
        public bool SupportsClientVideo => true;
        public IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelRequest request, CancellationToken cancellationToken) =>
            inner.StreamAsync(request, cancellationToken);
    }
}
