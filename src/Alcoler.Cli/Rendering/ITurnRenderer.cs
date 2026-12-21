using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;

namespace Alcoler.Cli.Rendering;

public sealed record CliTurnResult(
    SessionId SessionId,
    TurnOutcome Outcome,
    string FinalText,
    string? Error,
    int ToolCallCount,
    FileChangeSummaryRow? FileChanges,
    int? ContextUsageTokens,
    int ContextWindowTokens);

public interface ITurnRenderer
{
    void OnSessionOpened(SessionHandle handle, bool resumed, ConversationState state);

    void OnTextDelta(string delta);

    void OnAssistantMessageCommitted(AssistantMessageRow row, bool alreadyStreamedText);

    void OnToolCallStarted(ToolCallRow row);

    void OnToolCallCompleted(ToolCallRow row);

    void OnFileChangeSummary(FileChangeSummaryRow row);

    void OnSystemNotice(SystemNoticeRow row);

    void OnPhaseChanged(TurnPhase phase);

    void OnTurnFinished(CliTurnResult result);
}
