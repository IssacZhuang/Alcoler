using System.Globalization;
using System.Text.Json;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;

namespace Alcoler.Cli.Rendering;

public sealed class TerminalTurnRenderer : ITurnRenderer
{
    private readonly TextWriter _textOut;
    private readonly TextWriter _statusOut;
    private readonly TextWriter _errorOut;
    private readonly AnsiStyle _style;
    private readonly bool _showReasoning;
    private readonly bool _verbose;
    private bool _streamingLineActive;

    public TerminalTurnRenderer(
        TextWriter stdout,
        TextWriter stderr,
        AnsiStyle style,
        bool splitStreams = false,
        bool showReasoning = false,
        bool verbose = false)
    {
        _textOut = stdout;
        _statusOut = splitStreams ? stderr : stdout;
        _errorOut = stderr;
        _style = style;
        _showReasoning = showReasoning;
        _verbose = verbose;
    }

    public void OnSessionOpened(SessionHandle handle, bool resumed, ConversationState state)
    {
    }

    public void OnTextDelta(string delta)
    {
        if (delta.Length == 0)
            return;
        _textOut.Write(delta);
        _textOut.Flush();
        _streamingLineActive = !delta.EndsWith('\n');
    }

    public void OnAssistantMessageCommitted(AssistantMessageRow row, bool alreadyStreamedText)
    {
        if (_showReasoning)
        {
            foreach (var reasoning in row.Parts.OfType<ReasoningPart>())
            {
                if (string.IsNullOrWhiteSpace(reasoning.Text))
                    continue;
                EndStreamingLine();
                _statusOut.WriteLine(_style.Dim($"[thinking] {reasoning.Text.Trim()}"));
            }
        }

        if (!alreadyStreamedText)
        {
            var text = ExtractText(row.Parts);
            if (text.Length > 0)
            {
                _textOut.Write(text);
                _textOut.Flush();
                _streamingLineActive = !text.EndsWith('\n');
            }
        }

        EndStreamingLine();
    }

    public void OnToolCallStarted(ToolCallRow row)
    {
        EndStreamingLine();
        var summary = SummarizeToolInput(row.ToolName, row.Input);
        var suffix = string.IsNullOrEmpty(summary) ? string.Empty : $" {summary}";
        _statusOut.WriteLine(_style.Dim($"[tool] {row.ToolName}{suffix}"));
        if (_verbose && row.Input.ValueKind == JsonValueKind.Object)
        {
            var raw = row.Input.GetRawText();
            if (raw.Length > 2)
                _statusOut.WriteLine(_style.Dim($"  input: {Truncate(raw, 400)}"));
        }
        _statusOut.Flush();
    }

    public void OnToolCallCompleted(ToolCallRow row)
    {
        EndStreamingLine();
        var tag = row.Status switch
        {
            ToolCallStatus.Succeeded => _style.Green("ok"),
            ToolCallStatus.Failed => _style.Red("err"),
            ToolCallStatus.Cancelled => _style.Yellow("cancelled"),
            _ => row.Status.ToString().ToLowerInvariant(),
        };
        var duration = row.Duration is { } elapsed ? $" {FormatDuration(elapsed)}" : string.Empty;
        var diff = row.FileChange is { } fc && fc.Added + fc.Removed > 0
            ? $" ({_style.Green($"+{fc.Added}")}/{_style.Red($"-{fc.Removed}")})"
            : string.Empty;
        _statusOut.WriteLine(_style.Dim("[") + tag + _style.Dim($"{duration}] {row.ToolName}") + diff);

        if ((_verbose || row.IsError) && row.Output is { Count: > 0 })
        {
            var text = string.Join('\n', row.Output.OfType<ToolResultText>().Select(t => t.Text)).Trim();
            if (text.Length > 0)
            {
                var limit = _verbose ? 1200 : 300;
                var preview = Truncate(text, limit);
                var writer = row.IsError ? _errorOut : _statusOut;
                writer.WriteLine(row.IsError ? _style.Red($"  {preview}") : _style.Dim($"  {preview}"));
            }
        }
        _statusOut.Flush();
    }

    public void OnFileChangeSummary(FileChangeSummaryRow row)
    {
        if (row.Files.Count == 0)
            return;
        EndStreamingLine();
        _statusOut.WriteLine(_style.Dim(
            $"Files changed ({row.Files.Count}): ") +
            $"{_style.Green($"+{row.Added}")} / {_style.Red($"-{row.Removed}")}");
        foreach (var file in row.Files)
        {
            _statusOut.WriteLine(_style.Dim($"  {file.Path} (+{file.Added}/-{file.Removed})"));
        }
        _statusOut.Flush();
    }

    public void OnSystemNotice(SystemNoticeRow row)
    {
        EndStreamingLine();
        if (string.Equals(row.Kind, "turn_error", StringComparison.OrdinalIgnoreCase))
        {
            _errorOut.WriteLine(_style.Red($"Error: {row.Text}"));
            _errorOut.Flush();
            return;
        }
        _statusOut.WriteLine(_style.Yellow($"[{row.Kind}] {row.Text}"));
        _statusOut.Flush();
    }

    public void OnPhaseChanged(TurnPhase phase)
    {
        if (phase == TurnPhase.Compacting)
        {
            EndStreamingLine();
            _statusOut.WriteLine(_style.Dim("[compacting conversation...]"));
            _statusOut.Flush();
        }
    }

    public void OnTurnFinished(CliTurnResult result)
    {
        EndStreamingLine();
        if (result.Outcome == TurnOutcome.Cancelled)
        {
            _statusOut.WriteLine(_style.Yellow("[interrupted]"));
            _statusOut.Flush();
        }
    }

    private void EndStreamingLine()
    {
        if (!_streamingLineActive)
            return;
        _textOut.WriteLine();
        _textOut.Flush();
        _streamingLineActive = false;
    }

    internal static string ExtractText(IReadOnlyList<MessagePart> parts) =>
        string.Join('\n', parts.OfType<TextPart>().Select(p => p.Text).Where(t => t.Length > 0));

    internal static string SummarizeToolInput(string toolName, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
            return string.Empty;

        string? value = toolName.ToLowerInvariant() switch
        {
            "read" or "edit" or "write" => FirstString(input, "file_path", "path"),
            "bash" => FirstString(input, "command"),
            "glob" or "grep" => FirstString(input, "pattern", "query"),
            "webfetch" => FirstString(input, "url"),
            "websearch" => FirstString(input, "query"),
            "browser" => Combine(FirstString(input, "action"), FirstString(input, "url")),
            "skill" => FirstString(input, "name", "skill"),
            _ => FirstString(input, "description", "path", "file_path", "command", "query", "url"),
        };

        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var singleLine = value.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return Truncate(singleLine, 96);
    }

    private static string? FirstString(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var text = prop.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }
        }
        return null;
    }

    private static string? Combine(string? first, string? second) =>
        (first, second) switch
        {
            (null, null) => null,
            ({ } a, null) => a,
            (null, { } b) => b,
            ({ } a, { } b) => $"{a} {b}",
        };

    private static string FormatDuration(TimeSpan elapsed) =>
        elapsed.TotalSeconds >= 1
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.0}s", elapsed.TotalSeconds)
            : string.Format(CultureInfo.InvariantCulture, "{0:0}ms", elapsed.TotalMilliseconds);

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..(maxLength - 3)] + "...";
}
