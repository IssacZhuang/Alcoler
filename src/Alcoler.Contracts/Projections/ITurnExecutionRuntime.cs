using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Permissions;

namespace Alcoler.Contracts.Projections;

public interface ITurnExecutionRuntime
{
    // Rejects a busy session or a held queue. Completion is specific to this command and waits for observer delivery.
    Task<TurnExecutionResult> ExecuteTurnAsync(
        SendTextCommand command, ITurnObserver? observer = null, CancellationToken cancellationToken = default);
}

public interface ITurnObserver : IPermissionBroker, IUserInteractionPort
{
    // Slow observers apply backpressure. Interaction handlers must honor cancellation when a request closes.
    void OnDelta(ConversationDelta delta);
}

public sealed record TurnExecutionResult(
    CommandId CommandId,
    TurnId? TurnId,
    TurnOutcome Outcome,
    string FinalText,
    string? Error,
    IReadOnlyList<ToolCallRow> ToolCalls,
    FileChangeSummaryRow? FileChanges,
    TokenUsage? Usage,
    int? ContextUsageTokens,
    int ContextWindowTokens);
