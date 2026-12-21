using System.Text.Json;
using Alcoler.Adapters.Tools;
using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;
using Xunit;

namespace Alcoler.Kernel.Tests.EndToEnd;

public class TurnExecutionTests
{
    [Fact]
    public async Task FailureBeforeTurnStarted_ReturnsErrorAndDoesNotBlockTheNextTurn()
    {
        await using var harness = ScriptedCallHarness.Create(
            [new ModelTextDelta("second"), new ModelStreamFinished(ModelFinishReason.Stop)]);
        await using var runtime = harness.BuildRuntime();
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        var invalid = new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "first",
            Workflows: ["not-a-workflow"]);

        var failure = await runtime.ExecuteTurnAsync(invalid).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(invalid.CommandId, failure.CommandId);
        Assert.NotNull(failure.TurnId);
        Assert.Equal(TurnOutcome.Failed, failure.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(failure.Error));
        Assert.Empty(harness.Model.Requests);

        var result = await runtime.ExecuteTurnAsync(new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "next"));
        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        Assert.NotEqual(failure.TurnId, result.TurnId);
        Assert.Equal("second", result.FinalText);
    }

    [Fact]
    public async Task CompletedTurn_DoesNotDependOnDrainingTheUiProjection()
    {
        const int count = 4096;
        var usage = new TokenUsage(InputTokens: 123, OutputTokens: 456);
        await using var harness = ScriptedCallHarness.Create(
            [.. Enumerable.Repeat<ModelStreamEvent>(new ModelTextDelta("x"), count),
                new ModelStreamFinished(ModelFinishReason.Stop, usage)]);
        await using var runtime = harness.BuildRuntime();
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        using var projection = runtime.Subscribe(session.Id);
        var command = new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "stream");
        var result = await runtime.ExecuteTurnAsync(command).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(command.CommandId, result.CommandId);
        Assert.Equal(runtime.GetSessionActivity(session.Id)!.CompletedTurnId, result.TurnId);
        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        Assert.Equal(new string('x', count), result.FinalText);
        Assert.Equal(usage, result.Usage);
        Assert.Empty(result.ToolCalls);
        Assert.Null(result.FileChanges);
    }

    [Fact]
    public async Task ToolResultsAndFileChanges_AreScopedToTheRequestedTurn()
    {
        await using var harness = ScriptedCallHarness.Create(
            [new ModelToolCallReady(new ToolCall(new ToolCallId("write"), "Write",
                JsonSerializer.SerializeToElement(new { file_path = "sample.txt", content = "hello" }))),
                new ModelStreamFinished(ModelFinishReason.ToolCalls)],
            [new ModelTextDelta("written"), new ModelStreamFinished(ModelFinishReason.Stop)],
            [new ModelTextDelta("next"), new ModelStreamFinished(ModelFinishReason.Stop)]);
        await using var runtime = harness.BuildRuntime(new WriteTool());
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        var result = await runtime.ExecuteTurnAsync(new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "write"));
        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        Assert.Equal(ToolCallStatus.Succeeded, Assert.Single(result.ToolCalls).Status);
        Assert.Equal("sample.txt", Assert.Single(result.FileChanges!.Files).Path);
        Assert.Equal("written", result.FinalText);

        var next = await runtime.ExecuteTurnAsync(new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "next"));
        Assert.Equal("next", next.FinalText);
        Assert.Empty(next.ToolCalls);
        Assert.Null(next.FileChanges);
    }

    [Fact]
    public async Task StopCommand_ReleasesAnObserverWaitingForPermission()
    {
        var call = new ToolCall(new ToolCallId("plan"), "ExitPlanMode", JsonSerializer.SerializeToElement(new { plan = "demo" }));
        await using var harness = ScriptedCallHarness.Create(
            [new ModelToolCallReady(call), new ModelStreamFinished(ModelFinishReason.ToolCalls)]);
        await using var runtime = harness.BuildRuntime();
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root, PlanEnabled: true), default);
        var observer = new WaitingObserver();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var turn = runtime.ExecuteTurnAsync(
            new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "plan"), observer, timeout.Token);
        await observer.Waiting.Task.WaitAsync(timeout.Token);
        Assert.True((await runtime.SubmitAsync(new StopCommand(StrongId.NewCommandId(), session.Id, 0), timeout.Token)).Accepted);
        var result = await turn.WaitAsync(timeout.Token);
        Assert.Equal(TurnOutcome.Cancelled, result.Outcome);
        Assert.False(timeout.IsCancellationRequested);
    }

    [Fact]
    public async Task AlreadyResolvedPermission_StopsWaitingForConsoleInput()
    {
        var call = new ToolCall(new ToolCallId("plan"), "ExitPlanMode", JsonSerializer.SerializeToElement(new { plan = "demo" }));
        await using var harness = ScriptedCallHarness.Create(
            [new ModelToolCallReady(call), new ModelStreamFinished(ModelFinishReason.ToolCalls)]);
        await using var runtime = harness.BuildRuntime();
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root, PlanEnabled: true), default);
        var observer = new WaitingObserver();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var turn = runtime.ExecuteTurnAsync(
            new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "plan"), observer, timeout.Token);
        var id = await observer.Waiting.Task.WaitAsync(timeout.Token);
        var ack = await runtime.SubmitAsync(new ResolveInteractionCommand(
            StrongId.NewCommandId(), session.Id, 0, id, PermissionDecision.Deny), timeout.Token);
        Assert.True(ack.Accepted);
        var result = await turn.WaitAsync(timeout.Token);
        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        Assert.Single(harness.Model.Requests);
    }

    private sealed class WaitingObserver : ITurnObserver
    {
        public TaskCompletionSource<InteractionId> Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnDelta(ConversationDelta delta) { }

        public async ValueTask<PermissionDecision> DecideAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Waiting.TrySetResult(request.InteractionId);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return PermissionDecision.Deny;
        }

        public ValueTask<InteractionAnswer> AskAsync(InteractionRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task StartupNotificationFailure_EndsTheTurnAndAllowsANewSubmission()
    {
        await using var harness = ScriptedCallHarness.Create(
            [new ModelTextDelta("ok"), new ModelStreamFinished(ModelFinishReason.Stop)]);
        await using var runtime = harness.BuildRuntime();
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        runtime.SessionActivityChanged += FailOnce;
        var command = new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "start");
        var failure = await runtime.ExecuteTurnAsync(command).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TurnOutcome.Failed, failure.Outcome);
        Assert.Equal("startup failed", failure.Error);
        var next = await runtime.ExecuteTurnAsync(command with { CommandId = StrongId.NewCommandId() });
        Assert.Equal(TurnOutcome.Completed, next.Outcome);

        void FailOnce(SessionId id)
        {
            runtime.SessionActivityChanged -= FailOnce;
            throw new InvalidOperationException("startup failed");
        }
    }

    [Fact]
    public async Task BrokenOutput_CancelsTheProducerAndReleasesTheSession()
    {
        await using var harness = ScriptedCallHarness.Create(
            [.. Enumerable.Repeat<ModelStreamEvent>(new ModelTextDelta("x"), 1024),
                new ModelStreamFinished(ModelFinishReason.Stop)]);
        await using var runtime = harness.BuildRuntime();
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        var command = new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "stream");
        await Assert.ThrowsAsync<IOException>(() => runtime.ExecuteTurnAsync(command, new BrokenObserver())
            .WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(TurnPhase.Idle, runtime.GetSessionActivity(session.Id)!.Phase);
    }

    private sealed class BrokenObserver : ITurnObserver
    {
        public void OnDelta(ConversationDelta delta) => throw new IOException("broken pipe");

        public ValueTask<PermissionDecision> DecideAsync(PermissionRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<InteractionAnswer> AskAsync(InteractionRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task BusyOrHeldQueue_RejectsWithoutChangingModeOrEnqueuing()
    {
        var call = new ToolCall(new ToolCallId("plan"), "ExitPlanMode", JsonSerializer.SerializeToElement(new { plan = "demo" }));
        await using var harness = ScriptedCallHarness.Create(
            [new ModelToolCallReady(call), new ModelStreamFinished(ModelFinishReason.ToolCalls)]);
        await using var runtime = harness.BuildRuntime();
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root, PlanEnabled: true), default);
        using var projection = runtime.Subscribe(session.Id);
        var start = new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "existing");
        Assert.True((await runtime.SubmitAsync(start, default)).Accepted);
        var fresh = new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "new", PlanEnabled: false);
        Assert.Equal(TurnOutcome.Failed, (await runtime.ExecuteTurnAsync(fresh)).Outcome);

        var held = new SendTextCommand(StrongId.NewCommandId(), session.Id, 0, "held");
        Assert.True((await runtime.SubmitAsync(held, default)).Accepted);
        await runtime.SubmitAsync(new StopCommand(StrongId.NewCommandId(), session.Id, 0), default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var delta in projection.Deltas(timeout.Token))
            if (delta.Ops.OfType<StatePatched>().Any(op => op.State.Phase == TurnPhase.Idle))
                break;
        var result = await runtime.ExecuteTurnAsync(fresh, cancellationToken: timeout.Token);
        Assert.Equal(TurnOutcome.Failed, result.Outcome);
        Assert.Null(result.TurnId);
        Assert.Equal(held.CommandId, Assert.Single(projection.Snapshot().State.Queue).CommandId);
        Assert.True(projection.Snapshot().State.PlanEnabled);
    }
}
