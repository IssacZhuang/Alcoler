using System.Text.Json;
using Alcoler.Cli.Rendering;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Permissions;

namespace Alcoler.Cli;

public interface ICliInteractionHandler
{
    ValueTask<PermissionDecision> HandlePermissionAsync(PermissionRequest request, CancellationToken ct);

    ValueTask<InteractionAnswer> HandleInteractionAsync(InteractionRequest request, CancellationToken ct);
}

public sealed class HeadlessCliInteractionHandler(TextWriter stderr) : ICliInteractionHandler
{
    public ValueTask<PermissionDecision> HandlePermissionAsync(PermissionRequest request, CancellationToken ct)
    {
        stderr.WriteLine($"Permission required for '{request.ToolName}' ({request.Reason}) in non-interactive mode; denying.");
        stderr.Flush();
        return ValueTask.FromResult(PermissionDecision.Deny);
    }

    public ValueTask<InteractionAnswer> HandleInteractionAsync(InteractionRequest request, CancellationToken ct)
    {
        stderr.WriteLine($"Interactive question requested in non-interactive mode ({request.Prompt}); skipping.");
        stderr.Flush();
        return ValueTask.FromResult(new InteractionAnswer(new Dictionary<string, string>()));
    }
}

public sealed class InteractiveCliInteractionHandler(TextReader input, TextWriter output, AnsiStyle style) : ICliInteractionHandler
{
    private static readonly JsonSerializerOptions ApprovalJson = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async ValueTask<PermissionDecision> HandlePermissionAsync(PermissionRequest request, CancellationToken ct)
    {
        output.WriteLine();
        output.WriteLine(style.Yellow($"Permission required: {request.ToolName}") + style.Dim($" ({request.RiskLevel})"));
        if (!string.IsNullOrWhiteSpace(request.Reason))
            output.WriteLine($"  Reason: {request.Reason}");
        if (request.Input.ValueKind == JsonValueKind.Object)
        {
            output.WriteLine($"  Input: {JsonSerializer.Serialize(request.Input, ApprovalJson)}");
        }

        while (!ct.IsCancellationRequested)
        {
            output.Write(request.AllowsFeedback
                ? style.Bold("Allow? [y]es / [n]o / [f]eedback: ")
                : style.Bold("Allow? [y]es / [n]o: "));
            output.Flush();
            var line = await ReadLineAsync(ct);
            if (line is null)
                return PermissionDecision.Deny;

            switch (line.Trim().ToLowerInvariant())
            {
                case "y":
                case "yes":
                    return PermissionDecision.Allow;
                case "n":
                case "no":
                case "":
                    return PermissionDecision.Deny;
                case "f" when request.AllowsFeedback:
                case "feedback" when request.AllowsFeedback:
                    output.Write("Feedback: ");
                    output.Flush();
                    var feedback = await ReadLineAsync(ct);
                    return new PermissionDecision(PermissionOutcome.Denied, Feedback: feedback?.Trim());
            }
        }

        return PermissionDecision.Deny;
    }

    public async ValueTask<InteractionAnswer> HandleInteractionAsync(InteractionRequest request, CancellationToken ct)
    {
        output.WriteLine();
        if (!string.IsNullOrWhiteSpace(request.Prompt))
            output.WriteLine(style.Cyan(request.Prompt));

        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var question in request.Questions)
        {
            if (!string.IsNullOrWhiteSpace(question.Header))
                output.WriteLine(style.Bold($"[{question.Header}] {question.Text}"));
            else
                output.WriteLine(style.Bold(question.Text));

            for (var i = 0; i < question.Options.Count; i++)
            {
                var option = question.Options[i];
                var desc = string.IsNullOrWhiteSpace(option.Description) ? string.Empty : $" - {option.Description}";
                output.WriteLine($"  {i + 1}. {option.Label}{style.Dim(desc)}");
                if (!string.IsNullOrWhiteSpace(option.Preview))
                    output.WriteLine(option.Preview);
            }

            output.Write(question.MultiSelect
                ? style.Dim("Select numbers (comma-separated), type an answer, or press Enter to skip: ")
                : style.Dim("Select a number, type an answer, or press Enter to skip: "));
            output.Flush();

            var response = (await ReadLineAsync(ct))?.Trim();
            if (response is null)
                break;
            if (response.Length > 0)
                answers[question.Header] = ResolveQuestionAnswer(question, response);
        }

        return new InteractionAnswer(answers);
    }

    internal static string ResolveQuestionAnswer(InteractionQuestion question, string raw)
    {
        if (question.Options.Count == 0)
            return raw;

        if (question.MultiSelect)
        {
            var tokens = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            List<string> selected = [];
            foreach (var token in tokens)
            {
                if (int.TryParse(token, out var idx) && idx >= 1 && idx <= question.Options.Count)
                    selected.Add(question.Options[idx - 1].Label);
                else
                    selected.Add(token);
            }
            return selected.Count > 0 ? string.Join(", ", selected) : raw;
        }

        if (int.TryParse(raw, out var singleIndex) && singleIndex >= 1 && singleIndex <= question.Options.Count)
            return question.Options[singleIndex - 1].Label;

        return raw;
    }

    private Task<string?> ReadLineAsync(CancellationToken ct) =>
        input.ReadLineAsync(ct).AsTask();
}
