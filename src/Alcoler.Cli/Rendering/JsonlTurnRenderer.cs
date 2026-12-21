using System.Text.Json;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;

namespace Alcoler.Cli.Rendering;

public sealed class JsonlTurnRenderer(TextWriter stdout) : ITurnRenderer
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public void OnSessionOpened(SessionHandle handle, bool resumed, ConversationState state) =>
        Emit(new
        {
            type = "session",
            sessionId = handle.Id.Value,
            workspaceRoot = handle.WorkspaceRoot,
            title = handle.Title,
            resumed,
            mode = state.Mode.ToString().ToLowerInvariant(),
            planEnabled = state.PlanEnabled,
            model = state.ModelSelection is null ? null : ModelResolver.FormatSelection(state.ModelSelection),
        });

    public void OnTextDelta(string delta)
    {
        if (delta.Length == 0)
            return;
        Emit(new { type = "text_delta", delta });
    }

    public void OnAssistantMessageCommitted(AssistantMessageRow row, bool alreadyStreamedText) =>
        Emit(new
        {
            type = "assistant_message",
            messageId = row.Id.Value,
            text = TerminalTurnRenderer.ExtractText(row.Parts),
        });

    public void OnToolCallStarted(ToolCallRow row) =>
        Emit(new
        {
            type = "tool_start",
            id = row.Id.Value,
            tool = row.ToolName,
            summary = TerminalTurnRenderer.SummarizeToolInput(row.ToolName, row.Input),
        });

    public void OnToolCallCompleted(ToolCallRow row) =>
        Emit(new
        {
            type = "tool_result",
            id = row.Id.Value,
            tool = row.ToolName,
            status = row.Status.ToString().ToLowerInvariant(),
            isError = row.IsError,
            durationMs = row.Duration?.TotalMilliseconds,
            output = row.Output is null ? null : string.Join('\n', row.Output.OfType<ToolResultText>().Select(t => t.Text)),
        });

    public void OnFileChangeSummary(FileChangeSummaryRow row) =>
        Emit(new
        {
            type = "file_changes",
            added = row.Added,
            removed = row.Removed,
            files = row.Files.Select(f => new { path = f.Path, added = f.Added, removed = f.Removed }),
        });

    public void OnSystemNotice(SystemNoticeRow row) =>
        Emit(new { type = "notice", kind = row.Kind, text = row.Text });

    public void OnPhaseChanged(TurnPhase phase)
    {
    }

    public void OnTurnFinished(CliTurnResult result) =>
        Emit(new
        {
            type = "turn_complete",
            sessionId = result.SessionId.Value,
            outcome = result.Outcome.ToString().ToLowerInvariant(),
            text = result.FinalText,
            error = result.Error,
            toolCallCount = result.ToolCallCount,
            contextUsageTokens = result.ContextUsageTokens,
            contextWindowTokens = result.ContextWindowTokens,
        });

    private void Emit(object payload)
    {
        stdout.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
        stdout.Flush();
    }
}
