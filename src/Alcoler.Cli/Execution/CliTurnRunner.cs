using System.Text;
using Alcoler.Cli.Rendering;
using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Projections;

namespace Alcoler.Cli;

public sealed record CliTurnRequest(
    SessionId SessionId,
    string Text,
    PermissionMode? Mode = null,
    ModelSelection? ModelSelection = null,
    IReadOnlyList<string>? Workflows = null,
    bool? PlanEnabled = null);

public static class CliTurnRunner
{
    public static Task<CliTurnResult> RunTurnAsync(
        IAgentRuntime runtime,
        IConversationProjection projection,
        CliTurnRequest request,
        ITurnRenderer renderer,
        ICliInteractionHandler interactionHandler,
        CancellationToken interruptToken = default,
        CancellationToken hardCancelToken = default) =>
        RunTurnAsync(runtime, projection.Snapshot(), request, renderer, interactionHandler, interruptToken, hardCancelToken);

    internal static async Task<CommandAck> SubmitAndSyncAsync(
        IAgentRuntime runtime,
        IConversationProjection projection,
        ConversationCommand command,
        CancellationToken ct)
    {
        var ack = await runtime.SubmitAsync(command, ct).ConfigureAwait(false);
        if (ack.Accepted && ack.LastEventSequence > 0)
            await projection.WaitUntilSequenceAsync(ack.LastEventSequence, ct).ConfigureAwait(false);
        return ack;
    }

    internal static async Task<CliTurnResult> RunWithInterruptAsync(
        IAgentRuntime runtime,
        ConversationSnapshot initialSnapshot,
        CliTurnRequest request,
        ITurnRenderer renderer,
        ICliInteractionHandler interactionHandler,
        Action<CancellationTokenSource?>? setActiveTurnInterrupt,
        CancellationToken hardCancelToken)
    {
        using var turnInterrupt = new CancellationTokenSource();
        setActiveTurnInterrupt?.Invoke(turnInterrupt);
        try
        {
            return await RunTurnAsync(
                runtime,
                initialSnapshot,
                request,
                renderer,
                interactionHandler,
                turnInterrupt.Token,
                hardCancelToken).ConfigureAwait(false);
        }
        finally
        {
            setActiveTurnInterrupt?.Invoke(null);
        }
    }

    internal static async Task<CliTurnResult> RunTurnAsync(
        IAgentRuntime runtime,
        ConversationSnapshot initialSnapshot,
        CliTurnRequest request,
        ITurnRenderer renderer,
        ICliInteractionHandler interactionHandler,
        CancellationToken interruptToken,
        CancellationToken hardCancelToken)
    {
        var command = new SendTextCommand(
            StrongId.NewCommandId(),
            request.SessionId,
            initialSnapshot.Revision,
            request.Text,
            Mode: request.Mode,
            ModelSelection: request.ModelSelection,
            Workflows: request.Workflows,
            PlanEnabled: request.PlanEnabled);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(interruptToken, hardCancelToken);
        var observer = new Observer(renderer, interactionHandler, initialSnapshot.State.Phase);
        CliTurnResult result;
        try
        {
            if (runtime is not ITurnExecutionRuntime executor)
                throw new NotSupportedException("This runtime does not support executing individual turns.");
            var turn = await executor.ExecuteTurnAsync(command, observer, linked.Token).ConfigureAwait(false);
            if (turn.Error is not null && !observer.ReportedError)
                renderer.OnSystemNotice(new SystemNoticeRow("rejected", "turn_error", turn.Error));
            result = new CliTurnResult(request.SessionId, turn.Outcome, turn.FinalText, turn.Error,
                turn.ToolCalls.Count, turn.FileChanges, turn.ContextUsageTokens ?? initialSnapshot.State.ContextUsageTokens,
                turn.TurnId is null ? initialSnapshot.State.ContextWindowTokens : turn.ContextWindowTokens);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            result = new CliTurnResult(request.SessionId, TurnOutcome.Cancelled, string.Empty, null, 0,
                null, initialSnapshot.State.ContextUsageTokens, initialSnapshot.State.ContextWindowTokens);
        }

        renderer.OnTurnFinished(result);
        return result;
    }

    private sealed class Observer(
        ITurnRenderer renderer, ICliInteractionHandler handler, TurnPhase initialPhase) : ITurnObserver
    {
        private readonly StringBuilder _streamed = new();
        private readonly HashSet<string> _started = new(StringComparer.Ordinal);
        private readonly HashSet<string> _completed = new(StringComparer.Ordinal);
        private TurnPhase _phase = initialPhase;
        public bool ReportedError { get; private set; }

        public void OnDelta(ConversationDelta delta)
        {
            foreach (var op in delta.Ops)
            {
                switch (op)
                {
                    case RowTextAppended appendedText:
                        Stream(appendedText.Delta);
                        break;
                    case RowAppended { Row: AssistantMessageRow { IsStreaming: true } row }:
                        Stream(TerminalTurnRenderer.ExtractText(row.Parts));
                        break;
                    case RowAppended { Row: AssistantMessageRow row }:
                        var text = TerminalTurnRenderer.ExtractText(row.Parts);
                        var prefix = _streamed.ToString();
                        if (prefix.Length > 0 && text.Length > prefix.Length && text.StartsWith(prefix, StringComparison.Ordinal))
                            renderer.OnTextDelta(text[prefix.Length..]);
                        renderer.OnAssistantMessageCommitted(row, prefix.Length > 0);
                        _streamed.Clear();
                        break;
                    case RowAppended appended:
                        RenderRow(appended.Row);
                        break;
                    case RowUpserted upserted:
                        RenderRow(upserted.Row);
                        break;
                    case StatePatched { State: var state } when state.Phase != _phase:
                        _phase = state.Phase;
                        renderer.OnPhaseChanged(_phase);
                        break;
                }
            }
        }

        private void Stream(string text)
        {
            if (text.Length == 0)
                return;
            _streamed.Append(text);
            renderer.OnTextDelta(text);
        }

        private void RenderRow(ConversationRow row)
        {
            switch (row)
            {
                case ToolCallRow tool when tool.Status == ToolCallStatus.Running:
                    if (_started.Add(tool.RowId))
                        renderer.OnToolCallStarted(tool);
                    break;
                case ToolCallRow tool when tool.Status is ToolCallStatus.Succeeded or ToolCallStatus.Failed or ToolCallStatus.Cancelled:
                    if (_started.Add(tool.RowId))
                        renderer.OnToolCallStarted(tool);
                    if (_completed.Add(tool.RowId))
                        renderer.OnToolCallCompleted(tool);
                    break;
                case FileChangeSummaryRow summary:
                    renderer.OnFileChangeSummary(summary);
                    break;
                case SystemNoticeRow notice:
                    ReportedError |= notice.Kind == "turn_error";
                    renderer.OnSystemNotice(notice);
                    break;
            }
        }

        public ValueTask<PermissionDecision> DecideAsync(PermissionRequest request, CancellationToken ct) =>
            handler.HandlePermissionAsync(request, ct);

        public ValueTask<InteractionAnswer> AskAsync(InteractionRequest request, CancellationToken ct) =>
            handler.HandleInteractionAsync(request, ct);
    }
}
