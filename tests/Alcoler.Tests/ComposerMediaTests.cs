using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Storage;
using Alcoler.Contracts.Tools;
using Alcoler.Controls;
using Alcoler.Stores;
using Alcoler.Ui;
using Alcoler.ViewModel;
using Alcoler.Views;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Alcoler.Tests;

public sealed class ComposerMediaTests
{
    private static WorkbenchConfig Config(string kind = "openai-responses", bool audio = true, bool video = true) =>
        new([new WorkbenchProviderConfig(kind, "https://example.invalid", "test",
            [new WorkbenchModelConfig("test", SupportsAudio: audio, SupportsVideo: video)], Id: "custom-provider")]);

    private static Task<ComposerMediaAttachment> AudioAsync() =>
        ComposerMediaAttachment.FromStreamAsync(new MemoryStream([1, 2, 3]), "audio/x-wav", "voice.wav");

    private static Task<ComposerMediaAttachment> VideoAsync() =>
        ComposerMediaAttachment.FromStreamAsync(new MemoryStream([4, 5, 6]), "video/mp4", "clip.MP4");

    [Fact]
    public async Task AttachmentOnly_DraftAndExistingSendAreStreamed_RejectionRetainsPayloadForRetry()
    {
        var runtime = new FakeAgentRuntime();
        var attempts = new List<(string Type, int FirstByte)>();
        runtime.AckHandler = command =>
        {
            var send = Assert.IsType<SendTextCommand>(command);
            Assert.Equal(string.Empty, send.Text);
            var media = Assert.Single(send.Media!);
            Assert.Null(media.Base64Data);
            using var stream = media.OpenRead!();
            attempts.Add((media.MimeType, stream.ReadByte()));
            return attempts.Count == 1
                ? CommandAck.Rejected(command.CommandId, 0, "retry") : CommandAck.AcceptedAt(command.CommandId, 1);
        };
        using var workbench = new WorkbenchViewModel(runtime, InlineUiScheduler.Instance, Config());
        var draft = Assert.IsType<DraftConversationViewModel>(workbench.Draft);
        var audio = await AudioAsync();
        draft.Composer.AddAttachments([], [audio]);
        Assert.True(draft.Composer.CanSend);
        await draft.SendAsync();
        Assert.Same(audio, Assert.Single(draft.Composer.MediaAttachments));
        Assert.True(File.Exists(audio.PayloadPath));
        Assert.True(draft.Composer.CanSend);

        var active = Assert.IsType<ConversationViewModel>(workbench.Active);
        await active.SendAsync();
        Assert.False(draft.Composer.HasAttachments);
        Assert.False(File.Exists(audio.PayloadPath));
        var video = await VideoAsync();
        active.Composer.AddAttachments([], [video]);
        Assert.True(active.Composer.CanSend);
        await active.SendAsync();
        Assert.False(active.Composer.HasAttachments);
        Assert.False(File.Exists(video.PayloadPath));
        Assert.Equal([("audio/wav", 1), ("audio/wav", 1), ("video/mp4", 4)], attempts);
    }

    [Fact]
    public async Task ProviderAndModelChanges_BlockUnsupportedMediaWithoutLosingAttachments()
    {
        var runtime = new FakeAgentRuntime();
        using var workbench = new WorkbenchViewModel(runtime, InlineUiScheduler.Instance, Config("anthropic"));
        var draft = workbench.Draft!;
        var audio = await AudioAsync();
        var video = await VideoAsync();
        draft.Composer.AddAttachments([], [audio, video]);
        Assert.False(draft.Composer.CanSend);
        Assert.NotNull(draft.Composer.MediaWarning);
        await draft.SendAsync();
        Assert.Empty(runtime.Submitted);
        Assert.Equal(2, draft.Composer.MediaAttachments.Count);

        workbench.ApplySettings(Config(audio: false));
        Assert.False(draft.Composer.CanSend);
        draft.Composer.RemoveAttachment(audio);
        Assert.False(File.Exists(audio.PayloadPath));
        Assert.True(draft.Composer.CanSend);
        Assert.Null(draft.Composer.MediaWarning);
        workbench.ApplySettings(Config(video: false));
        Assert.False(draft.Composer.CanSend);
        draft.Composer.RemoveAttachment(video);
        Assert.False(draft.Composer.HasAttachments);
        Assert.False(File.Exists(video.PayloadPath));
        Assert.Null(draft.Composer.MediaWarning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithdrawAndRewind_RestoreAvailableFilesThroughStreamingStore(bool withdraw)
    {
        var sessionId = StrongId.NewSessionId();
        var files = new FilePart[]
        {
            new(StrongId.NewPartId(), "missing", "audio/mpeg", "missing.mp3"),
            new(StrongId.NewPartId(), "audio", "audio/x-wav", "voice.wav"),
            new(StrongId.NewPartId(), "video", "video/mp4"),
        };
        var input = new QueuedInput(StrongId.NewCommandId(), string.Empty, DateTimeOffset.UtcNow, files);
        var state = TestSnapshots.State() with { Queue = [input] };
        var runtime = new FakeAgentRuntime();
        var projection = runtime.RegisterSession(sessionId, new ConversationSnapshot(0, 1, [], state));
        using var store = new ProjectionStore(() => projection, sessionId, InlineUiScheduler.Instance, state);
        var artifacts = new StreamStore();
        using var conversation = new ConversationViewModel(runtime, store, artifacts: artifacts);
        conversation.ApplyUpdate(new ProjectionUpdate(1, state, [], false));
        if (withdraw)
            await conversation.WithdrawQueuedInputAsync(input);
        else
            await conversation.RewindToMessageAsync(new UserMessageItemViewModel("user", string.Empty, files, canRewind: true));
        Assert.Single(runtime.Submitted);
        Assert.Equal(["missing", "audio", "video"], artifacts.Requests);
        Assert.NotNull(conversation.Banner);
        Assert.Empty(conversation.Composer.Attachments);
        Assert.Collection(conversation.Composer.MediaAttachments,
            audio => Assert.Equal("voice.wav", audio.Name),
            video => Assert.Equal("attachment.mp4", video.Name));
        Assert.False(conversation.Composer.IsAttaching);
        Assert.All(artifacts.Streams, stream => Assert.False(stream.CanRead));
        conversation.Composer.ClearAttachments();
    }

    [AvaloniaFact]
    public async Task Timeline_OpensOnlyOnClick_UsesSafeMimeExtensionAndStreamingStore()
    {
        var id = StrongId.NewSessionId();
        var runtime = new FakeAgentRuntime();
        var projection = runtime.RegisterSession(id, new ConversationSnapshot(0, 1, [], TestSnapshots.State()));
        using var store = new ProjectionStore(() => projection, id, InlineUiScheduler.Instance, TestSnapshots.State());
        var artifacts = new StreamStore();
        using var conversation = new ConversationViewModel(runtime, store, artifacts: artifacts);
        var launcher = new RecordingLauncher();
        using var workbench = new WorkbenchViewModel(runtime, InlineUiScheduler.Instance, Config(), externalEditorLauncher: launcher);
        var view = new TimelineView { DataContext = conversation };
        var window = new Window { Content = view, DataContext = workbench, Width = 900, Height = 700 };
        try
        {
            window.Show();
            conversation.ApplyUpdate(new ProjectionUpdate(1, TestSnapshots.State(), [new RowAppended(new UserMessageRow(
                "user", "", DateTimeOffset.UtcNow,
                [
                    new FilePart(StrongId.NewPartId(), "audio", "audio/mpeg", "../../unsafe.exe", MediaInfo: new MediaInfo(73, 0, 0, 0, true)),
                    new FilePart(StrongId.NewPartId(), "video", "video/mp4", "clip.mp4"),
                    new FilePart(StrongId.NewPartId(), "invalid", "application/octet-stream", "unsafe.cmd"),
                ]))], false));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var buttons = view.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("mediaPreview")).ToArray();
            Assert.Equal(2, buttons.Length);
            Assert.DoesNotContain(view.GetVisualDescendants(), control => control is ConversationImage);
            Assert.Empty(artifacts.Requests);
            Assert.Empty(launcher.Paths);
            var button = buttons.Single(b => b.DataContext is TimelineMediaItem { ArtifactUri: "audio" });
            Assert.Contains("1:13", ((TimelineMediaItem)button.DataContext!).Description);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await launcher.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("audio", Assert.Single(artifacts.Requests));
            var path = Assert.Single(launcher.Paths);
            Assert.Equal("preview.mp3", Path.GetFileName(path));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
            workbench.Dispose();
            Assert.False(File.Exists(path));
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class RecordingLauncher : IExternalEditorLauncher
    {
        public IReadOnlyList<ExternalEditor> Editors => [];
        public List<string> Paths { get; } = [];
        public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Open(ExternalEditor editor, string path) => throw new NotSupportedException();
        public void OpenDefault(string path)
        {
            Paths.Add(path);
            Opened.TrySetResult();
        }
    }

    private sealed class StreamStore : IArtifactStore
    {
        public List<string> Requests { get; } = [];
        public List<Stream> Streams { get; } = [];

        public ValueTask<Stream?> OpenReadAsync(string artifactUri, CancellationToken cancellationToken)
        {
            Requests.Add(artifactUri);
            if (artifactUri == "missing")
                return ValueTask.FromResult<Stream?>(null);
            var stream = new MemoryStream([1, 2, 3]);
            Streams.Add(stream);
            return ValueTask.FromResult<Stream?>(stream);
        }

        public ValueTask<ReadOnlyMemory<byte>?> TryLoadAsync(string artifactUri, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Must use streaming reads.");

        public ValueTask<ArtifactReference> SaveAsync(SessionId sessionId, string fileName, string mimeType,
            ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
