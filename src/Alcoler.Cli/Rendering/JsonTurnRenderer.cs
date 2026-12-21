using System.Text.Json;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;

namespace Alcoler.Cli.Rendering;

public sealed class JsonTurnRenderer(TextWriter stdout) : ITurnRenderer
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly List<object> _toolCalls = [];
    private readonly List<object> _notices = [];
    private string? _sessionId;
    private string? _workspaceRoot;
    private string? _model;

    public void OnSessionOpened(SessionHandle handle, bool resumed, ConversationState state)
    {
        _sessionId = handle.Id.Value;
        _workspaceRoot = handle.WorkspaceRoot;
        _model = state.ModelSelection is null ? null : ModelResolver.FormatSelection(state.ModelSelection);
    }

    public void OnTextDelta(string delta)
    {
    }

    public void OnAssistantMessageCommitted(AssistantMessageRow row, bool alreadyStreamedText)
    {
    }

    public void OnToolCallStarted(ToolCallRow row)
    {
    }

    public void OnToolCallCompleted(ToolCallRow row)
    {
        var outputText = row.Output is null
            ? null
            : string.Join('\n', row.Output.OfType<ToolResultText>().Select(t => t.Text));
        _toolCalls.Add(new
        {
            id = row.Id.Value,
            tool = row.ToolName,
            status = row.Status.ToString().ToLowerInvariant(),
            isError = row.IsError,
            durationMs = row.Duration?.TotalMilliseconds,
            output = outputText,
            fileChange = row.FileChange is null ? null : new { added = row.FileChange.Added, removed = row.FileChange.Removed },
        });
    }

    public void OnFileChangeSummary(FileChangeSummaryRow row)
    {
    }

    public void OnSystemNotice(SystemNoticeRow row)
    {
        _notices.Add(new { kind = row.Kind, text = row.Text });
    }

    public void OnPhaseChanged(TurnPhase phase)
    {
    }

    public void OnTurnFinished(CliTurnResult result)
    {
        var payload = new
        {
            sessionId = _sessionId ?? result.SessionId.Value,
            workspaceRoot = _workspaceRoot,
            model = _model,
            outcome = result.Outcome.ToString().ToLowerInvariant(),
            text = result.FinalText,
            error = result.Error,
            toolCalls = _toolCalls,
            fileChanges = result.FileChanges is null ? null : new
            {
                added = result.FileChanges.Added,
                removed = result.FileChanges.Removed,
                files = result.FileChanges.Files.Select(f => new { path = f.Path, added = f.Added, removed = f.Removed }),
            },
            notices = _notices,
            contextUsageTokens = result.ContextUsageTokens,
            contextWindowTokens = result.ContextWindowTokens,
        };
        stdout.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
        stdout.Flush();
    }
}
