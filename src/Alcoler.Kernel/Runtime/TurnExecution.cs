using System.Threading.Channels;
using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Projections;
using Alcoler.Kernel.Context;

namespace Alcoler.Kernel.Runtime;

public sealed partial class AgentRuntime : ITurnExecutionRuntime
{
    public Task<TurnExecutionResult> ExecuteTurnAsync(
        SendTextCommand command, ITurnObserver? observer = null, CancellationToken cancellationToken = default) =>
        _sessions.TryGetValue(command.SessionId, out var session)
            ? session.ExecuteTurnAsync(command, observer, cancellationToken)
            : Task.FromResult(TurnExecution.Rejected(command, "session is not active; resume it first"));
}

public sealed partial class SessionRuntime
{
    internal async Task<TurnExecutionResult> ExecuteTurnAsync(
        SendTextCommand command, ITurnObserver? observer, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _sessionCts.Token);
        TurnExecution execution;
        CancellationToken turnToken;
        Task turn;
        await _commandLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Queue promotion would bind this execution to a different command.
            if (_turnMachine.IsBusy || _promotedCommandId is not null || _pendingInputs.Count > 0)
                return TurnExecution.Rejected(command, "session has an active turn or queued input");
            if (command.BaseRevision > Revision)
                return TurnExecution.Rejected(command, "base revision is in the future");

            var state = ConversationState.Initial(Title, Mode, ModelSelection,
                _contextUsage?.MaxTokens ?? CompactPolicy.DefaultContextWindowTokens, PlanEnabled) with
            {
                ContextUsage = _contextUsage,
                ContextUsageTokens = _contextUsage?.UsedTokens,
                ActiveWorkflows = _record.ActiveWorkflows,
            };
            execution = new TurnExecution(command.CommandId, new ProjectionBuilder(WorkspaceRoot, state), stop.Token);
            var ack = await HandleSendTextAsync(command, ct, execution).ConfigureAwait(false);
            if (!ack.Accepted)
                return TurnExecution.Rejected(command, ack.RejectionReason ?? "command rejected");
            turn = _turnTask;
            turnToken = _turnCts!.Token;
            Interlocked.Exchange(ref _lastActivityUtcTicks, _deps.Clock.GetUtcNow().UtcTicks);
        }
        finally
        {
            _commandLock.Release();
        }

        try
        {
            return await execution.ReadAsync(_broker, observer, turnToken).ConfigureAwait(false);
        }
        catch
        {
            // A broken output stream must not leave the producer waiting for a reader.
            stop.Cancel();
            await execution.DrainAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            await turn.ConfigureAwait(false);
        }
    }
}

internal sealed class TurnExecution(CommandId commandId, ProjectionBuilder projection, CancellationToken cancellationToken)
{
    private readonly Channel<SequencedEvent> _events = Channel.CreateBounded<SequencedEvent>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private TurnOutcome? _outcome;
    private string? _error;

    internal static TurnExecutionResult Rejected(SendTextCommand command, string reason) =>
        new(command.CommandId, null, TurnOutcome.Failed, string.Empty, reason, [], null, null, null, 0);

    public TurnId TurnId { get; } = StrongId.NewTurnId();
    public CancellationToken CancellationToken => cancellationToken;
    public ChannelWriter<SequencedEvent> Writer => _events.Writer;

    public void Finish(TurnOutcome outcome, string? error)
    {
        _outcome = outcome;
        if (outcome == TurnOutcome.Failed)
            _error = error ?? "Model request failed.";
    }

    public async Task DrainAsync()
    {
        await foreach (var _ in _events.Reader.ReadAllAsync().ConfigureAwait(false)) { }
    }

    public async Task<TurnExecutionResult> ReadAsync(
        SessionInteractionBroker broker, ITurnObserver? observer, CancellationToken turnToken)
    {
        TokenUsage? usage = null;
        await foreach (var item in _events.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var ops = projection.Apply(item);
            if (ops.Count > 0)
                observer?.OnDelta(new ConversationDelta(item.Sequence, ops));
            switch (item.Event)
            {
                case ModelRequestCompletedEvent completed:
                    usage = completed.Usage;
                    break;
                case PermissionRequestedEvent permission:
                    await HandlePromptAsync(permission.Request.InteractionId,
                        token => observer?.DecideAsync(permission.Request, token)
                            ?? ValueTask.FromResult(PermissionDecision.Deny),
                        broker.ResolvePermission).ConfigureAwait(false);
                    break;
                case InteractionRequestedEvent interaction:
                    await HandlePromptAsync(interaction.Request.InteractionId,
                        token => observer?.AskAsync(interaction.Request, token)
                            ?? ValueTask.FromResult(new InteractionAnswer(new Dictionary<string, string>())),
                        broker.ResolveInteraction).ConfigureAwait(false);
                    break;
            }
        }

        var (rows, state) = projection.SnapshotState();
        var messages = rows.OfType<AssistantMessageRow>().Where(row => !row.IsStreaming);
        var text = string.Join('\n', messages.SelectMany(row => row.Parts.OfType<TextPart>())
            .Select(part => part.Text).Where(text => text.Length > 0));
        return new TurnExecutionResult(commandId, TurnId,
            _outcome ?? throw new InvalidOperationException("Turn ended without a result."),
            text, _error, rows.OfType<ToolCallRow>().ToArray(), rows.OfType<FileChangeSummaryRow>().LastOrDefault(),
            usage, state.ContextUsageTokens, state.ContextWindowTokens);

        async ValueTask HandlePromptAsync<T>(InteractionId id, Func<CancellationToken, ValueTask<T>> prompt,
            Func<InteractionId, T, bool> resolve)
        {
            var resolved = broker.ResolutionAsync(id);
            if (turnToken.IsCancellationRequested || resolved.IsCompleted)
                return;
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(turnToken);
            try
            {
                var response = prompt(pending.Token).AsTask();
                // Timeout or another client can resolve the request while the console is waiting for input.
                if (await Task.WhenAny(response, resolved).ConfigureAwait(false) == resolved)
                    await pending.CancelAsync().ConfigureAwait(false);
                var answer = await response.ConfigureAwait(false);
                if (!pending.IsCancellationRequested)
                    resolve(id, answer);
            }
            catch (OperationCanceledException) when (pending.IsCancellationRequested)
            {
                // Drain terminal events after the prompt closes.
            }
        }
    }
}
