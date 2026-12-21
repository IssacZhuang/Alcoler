using System.Globalization;
using Alcoler.Cli.Rendering;
using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;

namespace Alcoler.Cli;

internal sealed record SlashOutcome(
    bool ExitRequested = false,
    (SessionHandle Handle, bool Resumed)? NewSession = null,
    string? PromptToSend = null,
    bool? PlanOverride = null,
    IReadOnlyList<string>? WorkflowsOverride = null)
{
    public static SlashOutcome Handled { get; } = new();

    public static SlashOutcome Exit { get; } = new(ExitRequested: true);

    public static SlashOutcome SwitchTo(SessionHandle handle, bool resumed) =>
        new(NewSession: (handle, resumed));

    public static SlashOutcome SendPrompt(
        string prompt,
        bool? planOverride = null,
        IReadOnlyList<string>? workflowsOverride = null) =>
        new(PromptToSend: prompt, PlanOverride: planOverride, WorkflowsOverride: workflowsOverride);
}

internal sealed class CliSlashCommandHandler(
    IAgentRuntime runtime,
    WorkbenchConfig config,
    TextWriter stdout,
    TextWriter stderr,
    AnsiStyle style,
    ComposerSkillCatalog skillCatalog)
{
    public async Task<SlashOutcome> ExecuteAsync(
        ParsedSlashCommand command,
        SessionHandle session,
        ITurnRenderer renderer,
        CancellationToken ct)
    {
        using var projection = runtime.Subscribe(session.Id);
        var snapshot = projection.Snapshot();
        switch (command.Kind)
        {
            case SlashCommandKind.Help:
                stdout.WriteLine(CliSlashCommands.HelpText);
                return SlashOutcome.Handled;

            case SlashCommandKind.Exit:
                return SlashOutcome.Exit;

            case SlashCommandKind.Clear:
                if (style.Enabled)
                    stdout.Write("\x1b[2J\x1b[H");
                else
                    stdout.WriteLine();
                stdout.Flush();
                return SlashOutcome.Handled;

            case SlashCommandKind.Status:
                PrintStatus(session, snapshot.State);
                return SlashOutcome.Handled;

            case SlashCommandKind.Model:
                return await HandleModelAsync(command.Argument, session, projection, ct).ConfigureAwait(false);

            case SlashCommandKind.Mode:
                return await HandleModeAsync(command.Argument, session, projection, ct).ConfigureAwait(false);

            case SlashCommandKind.Plan:
                return await HandlePlanAsync(command.Argument, session, projection, ct).ConfigureAwait(false);

            case SlashCommandKind.Orchestrator:
                return await HandleOrchestratorAsync(command.Argument, session, projection, ct).ConfigureAwait(false);

            case SlashCommandKind.Compact:
                return await HandleCompactAsync(command.Argument, session, projection, renderer, ct).ConfigureAwait(false);

            case SlashCommandKind.Sessions:
                await PrintSessionsAsync(command.Argument, session.WorkspaceRoot, ct).ConfigureAwait(false);
                return SlashOutcome.Handled;

            case SlashCommandKind.Resume:
                return await HandleResumeAsync(command.Argument, ct).ConfigureAwait(false);

            case SlashCommandKind.New:
                {
                    var created = await runtime.CreateSessionAsync(new SessionOptions(
                        session.WorkspaceRoot,
                        PermissionMode: snapshot.State.Mode,
                        ModelSelection: snapshot.State.ModelSelection,
                        ActiveWorkflows: snapshot.State.ActiveWorkflows,
                        PlanEnabled: snapshot.State.PlanEnabled), ct).ConfigureAwait(false);
                    return SlashOutcome.SwitchTo(created, resumed: false);
                }

            case SlashCommandKind.Skills:
                PrintSkills(session.WorkspaceRoot);
                return SlashOutcome.Handled;

            case SlashCommandKind.Rename:
                if (string.IsNullOrWhiteSpace(command.Argument))
                {
                    stderr.WriteLine("Usage: /rename <title>");
                    return SlashOutcome.Handled;
                }
                await SubmitAndReportAsync(
                    projection,
                    new RenameSessionCommand(StrongId.NewCommandId(), session.Id, snapshot.Revision, command.Argument),
                    "Rename",
                    $"Session renamed to '{command.Argument}'.",
                    ct).ConfigureAwait(false);
                return SlashOutcome.Handled;

            default:
                return SlashOutcome.Handled;
        }
    }

    private async Task<SlashOutcome> HandleModelAsync(
        string argument,
        SessionHandle session,
        IConversationProjection projection,
        CancellationToken ct)
    {
        var snapshot = projection.Snapshot();
        if (string.IsNullOrWhiteSpace(argument))
        {
            stdout.WriteLine($"Current model: {style.Cyan(ModelResolver.FormatSelection(snapshot.State.ModelSelection))}");
            foreach (var model in ModelResolver.ListModels(config))
            {
                var reasoning = model.ReasoningLevels.Count > 0 ? $" ({string.Join(",", model.ReasoningLevels)})" : string.Empty;
                stdout.WriteLine($"  {model.ProviderId}:{model.ModelId}{style.Dim(reasoning)}");
            }
            return SlashOutcome.Handled;
        }

        if (!ModelResolver.TryResolve(config, argument, reasoningOverride: null, out var selection, out var error)
            || selection is null)
        {
            stderr.WriteLine(error ?? "Unable to resolve model.");
            return SlashOutcome.Handled;
        }

        await SubmitAndReportAsync(
            projection,
            new SwitchModelCommand(StrongId.NewCommandId(), session.Id, snapshot.Revision, selection),
            "Model switch",
            $"Model set to {ModelResolver.FormatSelection(selection)}.",
            ct).ConfigureAwait(false);
        return SlashOutcome.Handled;
    }

    private async Task<SlashOutcome> HandleModeAsync(
        string argument,
        SessionHandle session,
        IConversationProjection projection,
        CancellationToken ct)
    {
        var snapshot = projection.Snapshot();
        if (string.IsNullOrWhiteSpace(argument))
        {
            stdout.WriteLine($"Current permission mode: {style.Cyan(snapshot.State.Mode.ToString().ToLowerInvariant())} (options: yolo, edit, build)");
            return SlashOutcome.Handled;
        }

        if (!CliArgs.TryParsePermissionMode(argument, out var mode))
        {
            stderr.WriteLine($"Invalid mode '{argument}'. Expected one of: yolo, edit, build.");
            return SlashOutcome.Handled;
        }

        await SubmitAndReportAsync(
            projection,
            new SetModeCommand(StrongId.NewCommandId(), session.Id, snapshot.Revision, Mode: mode),
            "Mode switch",
            $"Permission mode set to {mode.ToString().ToLowerInvariant()}.",
            ct).ConfigureAwait(false);
        return SlashOutcome.Handled;
    }

    private async Task<SlashOutcome> HandlePlanAsync(
        string argument,
        SessionHandle session,
        IConversationProjection projection,
        CancellationToken ct)
    {
        var snapshot = projection.Snapshot();
        var lower = argument.Trim().ToLowerInvariant();
        if (lower.Length == 0 || lower is "on" or "off" or "toggle")
        {
            var next = lower switch
            {
                "on" => true,
                "off" => false,
                _ => !snapshot.State.PlanEnabled,
            };
            await SubmitAndReportAsync(
                projection,
                new SetModeCommand(StrongId.NewCommandId(), session.Id, snapshot.Revision, PlanEnabled: next),
                "Plan toggle",
                $"Plan mode {(next ? "enabled" : "disabled")}.",
                ct).ConfigureAwait(false);
            return SlashOutcome.Handled;
        }

        return SlashOutcome.SendPrompt(argument, planOverride: true);
    }

    private async Task<SlashOutcome> HandleOrchestratorAsync(
        string argument,
        SessionHandle session,
        IConversationProjection projection,
        CancellationToken ct)
    {
        var snapshot = projection.Snapshot();
        var active = snapshot.State.ActiveWorkflows?.ToList() ?? [];
        var hasOrchestrator = active.Contains("orchestrator", StringComparer.OrdinalIgnoreCase);
        var lower = argument.Trim().ToLowerInvariant();

        if (lower.Length == 0 || lower is "on" or "off" or "toggle")
        {
            var enable = lower switch
            {
                "on" => true,
                "off" => false,
                _ => !hasOrchestrator,
            };
            active.RemoveAll(w => string.Equals(w, "orchestrator", StringComparison.OrdinalIgnoreCase));
            if (enable)
                active.Add("orchestrator");

            await SubmitAndReportAsync(
                projection,
                new SetWorkflowsCommand(StrongId.NewCommandId(), session.Id, snapshot.Revision, active),
                "Workflow update",
                $"Orchestrator workflow {(enable ? "enabled" : "disabled")}.",
                ct).ConfigureAwait(false);
            return SlashOutcome.Handled;
        }

        if (!hasOrchestrator)
            active.Add("orchestrator");
        return SlashOutcome.SendPrompt(argument, workflowsOverride: active);
    }

    private async Task<SlashOutcome> HandleCompactAsync(
        string argument,
        SessionHandle session,
        IConversationProjection projection,
        ITurnRenderer renderer,
        CancellationToken ct)
    {
        var snapshot = projection.Snapshot();
        var previousRowCount = snapshot.Rows.Count;
        stdout.WriteLine(style.Dim("Compacting conversation..."));
        var ack = await CliTurnRunner.SubmitAndSyncAsync(
            runtime,
            projection,
            new CompactCommand(
                StrongId.NewCommandId(),
                session.Id,
                snapshot.Revision,
                string.IsNullOrWhiteSpace(argument) ? null : argument),
            ct).ConfigureAwait(false);
        if (!ack.Accepted)
        {
            stderr.WriteLine($"Compaction failed: {ack.RejectionReason ?? "rejected"}");
            return SlashOutcome.Handled;
        }

        var updated = projection.Snapshot();
        var notices = updated.Rows.Skip(previousRowCount).OfType<SystemNoticeRow>().ToList();
        if (notices.Count == 0)
            stdout.WriteLine(style.Dim("Compaction complete."));
        else
            foreach (var notice in notices)
                renderer.OnSystemNotice(notice);

        return SlashOutcome.Handled;
    }

    private async Task PrintSessionsAsync(string argument, string workspaceRoot, CancellationToken ct)
    {
        var limit = int.TryParse(argument, out var parsed) && parsed > 0 ? parsed : 10;
        var sessions = await SessionService.ListAsync(runtime, workspaceRoot, limit, SessionListKind.Active, ct).ConfigureAwait(false);
        if (sessions.Count == 0)
        {
            stdout.WriteLine(style.Dim("No sessions found for this workspace."));
            return;
        }
        foreach (var s in sessions)
        {
            var shortId = SessionService.ShortId(s.Id, sessions);
            var updated = s.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var title = string.IsNullOrWhiteSpace(s.Title) ? "(untitled)" : s.Title;
            stdout.WriteLine($"  {style.Cyan(shortId)}  {style.Dim(updated)}  {title}");
        }
    }

    private async Task<SlashOutcome> HandleResumeAsync(string argument, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            stderr.WriteLine("Usage: /resume <session-id-or-prefix>");
            return SlashOutcome.Handled;
        }
        try
        {
            var summary = await SessionService.ResolveSessionSummaryAsync(runtime, argument, includeArchived: true, ct).ConfigureAwait(false);
            var handle = await runtime.ResumeSessionAsync(summary.Id, ct).ConfigureAwait(false);
            return SlashOutcome.SwitchTo(handle, resumed: true);
        }
        catch (Exception ex)
        {
            stderr.WriteLine(ex.Message);
            return SlashOutcome.Handled;
        }
    }

    private void PrintSkills(string workspaceRoot)
    {
        var entries = skillCatalog.GetEntries(workspaceRoot, config.DisabledSkillPaths);
        if (entries.Count == 0)
        {
            stdout.WriteLine(style.Dim("No skills discovered for this workspace."));
            return;
        }
        foreach (var entry in entries)
        {
            var desc = string.IsNullOrWhiteSpace(entry.Description) ? string.Empty : $" - {entry.Description}";
            stdout.WriteLine($"  {style.Cyan($"/{entry.Name}")}{style.Dim(desc)}");
        }
    }

    private void PrintStatus(SessionHandle session, ConversationState state)
    {
        stdout.WriteLine($"Session:    {session.Id.Value} ({state.Title})");
        stdout.WriteLine($"Workspace:  {session.WorkspaceRoot}");
        stdout.WriteLine($"Model:      {ModelResolver.FormatSelection(state.ModelSelection)}");
        stdout.WriteLine($"Mode:       {state.Mode.ToString().ToLowerInvariant()} (plan: {(state.PlanEnabled ? "on" : "off")})");
        if (state.ActiveWorkflows is { Count: > 0 } workflows)
            stdout.WriteLine($"Workflows:  {string.Join(", ", workflows)}");
        var usage = state.ContextUsageTokens is { } used
            ? $"{used:N0} / {state.ContextWindowTokens:N0} tokens ({state.TokenSource})"
            : $"0 / {state.ContextWindowTokens:N0} tokens";
        stdout.WriteLine($"Context:    {usage}");
    }

    private async Task SubmitAndReportAsync(
        IConversationProjection projection,
        ConversationCommand command,
        string failureLabel,
        string successMessage,
        CancellationToken ct)
    {
        var ack = await CliTurnRunner.SubmitAndSyncAsync(runtime, projection, command, ct).ConfigureAwait(false);
        if (!ack.Accepted)
            stderr.WriteLine($"{failureLabel} failed: {ack.RejectionReason ?? "rejected"}");
        else
            stdout.WriteLine(style.Dim(successMessage));
    }
}
