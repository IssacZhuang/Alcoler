using Alcoler.Cli.Rendering;
using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;
using Alcoler.Kernel.Skills;

namespace Alcoler.Cli.Commands;

internal static class RunCommand
{
    internal static async Task<int> ExecuteAsync(
        IAgentRuntime runtime,
        WorkbenchConfig config,
        CliOptions options,
        string workspaceRoot,
        CliEnvironment env,
        AnsiStyle style,
        bool isHeadlessRun,
        CancellationToken hardCancelToken,
        AlcolerDataPaths? dataPaths = null)
    {
        var prompt = isHeadlessRun
            ? await ResolveHeadlessPromptAsync(options.Prompt, env, hardCancelToken).ConfigureAwait(false)
            : null;
        if (isHeadlessRun && string.IsNullOrWhiteSpace(prompt))
            return CliApp.ReportError(options, env, "Prompt is empty.", CliExitCodes.InvalidArguments);

        var summary = await SessionService.FindAsync(
            runtime, workspaceRoot, options.ResumeSessionId, options.ContinueLatest, hardCancelToken).ConfigureAwait(false);
        if (!ModelResolver.TryResolve(config, options.ModelSpec, options.ReasoningLevel,
            out var modelSelection, out var modelError, summary?.ModelSelection))
        {
            return CliApp.ReportError(options, env, modelError ?? "No model configured.", CliExitCodes.InvalidArguments);
        }

        var initial = new SessionOptions(
            workspaceRoot,
            PermissionMode: options.PermissionMode ?? config.Composer?.DefaultMode ?? PermissionMode.Yolo,
            ModelSelection: modelSelection,
            ActiveWorkflows: options.Workflows.Count == 0 ? null : options.Workflows,
            PlanEnabled: options.PlanEnabled);
        var handle = await SessionService.OpenAsync(runtime, summary, initial, hardCancelToken).ConfigureAwait(false);
        var resumed = summary is not null;
        if (resumed)
            await ApplyResumedOverridesAsync(runtime, handle.Id, options, hardCancelToken).ConfigureAwait(false);

        if (prompt is not null)
        {
            ConversationSnapshot snapshot;
            using (var projection = runtime.Subscribe(handle.Id))
                snapshot = projection.Snapshot();
            var renderer = CreateRenderer(options, env, style);
            renderer.OnSessionOpened(handle, resumed, snapshot.State);

            var result = await CliTurnRunner.RunWithInterruptAsync(
                runtime,
                snapshot,
                new CliTurnRequest(handle.Id, prompt),
                renderer,
                new HeadlessCliInteractionHandler(env.Stderr),
                env.SetActiveTurnInterrupt,
                hardCancelToken).ConfigureAwait(false);
            return result.Outcome switch
            {
                TurnOutcome.Completed => CliExitCodes.Success,
                TurnOutcome.Cancelled => CliExitCodes.Cancelled,
                _ => CliExitCodes.Error,
            };
        }

        var repl = new CliRepl(
            runtime,
            config,
            env.Input,
            env.Stdout,
            env.Stderr,
            style,
            showReasoning: options.ShowReasoning,
            verbose: options.Verbose,
            setActiveTurnInterrupt: env.SetActiveTurnInterrupt,
            skillCatalog: new ComposerSkillCatalog(new SkillsCatalog(userDataDirectory: dataPaths?.UserDataDirectory)));
        return await repl.RunAsync(handle, resumed, hardCancelToken).ConfigureAwait(false);
    }

    private static async Task ApplyResumedOverridesAsync(
        IAgentRuntime runtime,
        SessionId sessionId,
        CliOptions options,
        CancellationToken ct)
    {
        using var projection = runtime.Subscribe(sessionId);
        if (projection.Snapshot().State.Queue.Count > 0)
            throw new InvalidOperationException("Session has queued input. Resolve it before continuing in the CLI.");

        if (options.PermissionMode is not null || options.PlanEnabled)
        {
            var ack = await CliTurnRunner.SubmitAndSyncAsync(
                runtime,
                projection,
                new SetModeCommand(
                    StrongId.NewCommandId(),
                    sessionId,
                    projection.Snapshot().Revision,
                    Mode: options.PermissionMode,
                    PlanEnabled: options.PlanEnabled ? true : null),
                ct).ConfigureAwait(false);
            if (!ack.Accepted)
                throw new InvalidOperationException(ack.RejectionReason ?? "Failed to apply mode override.");
        }

        if (options.Workflows.Count > 0)
        {
            var ack = await CliTurnRunner.SubmitAndSyncAsync(
                runtime,
                projection,
                new SetWorkflowsCommand(StrongId.NewCommandId(), sessionId, projection.Snapshot().Revision, options.Workflows),
                ct).ConfigureAwait(false);
            if (!ack.Accepted)
                throw new InvalidOperationException(ack.RejectionReason ?? "Failed to apply workflow override.");
        }
    }

    private static ITurnRenderer CreateRenderer(CliOptions options, CliEnvironment env, AnsiStyle style) =>
        options.OutputFormat switch
        {
            CliOutputFormat.Json => new JsonTurnRenderer(env.Stdout),
            CliOutputFormat.Jsonl => new JsonlTurnRenderer(env.Stdout),
            _ => new TerminalTurnRenderer(
                env.Stdout,
                env.Stderr,
                style,
                splitStreams: env.IsOutputRedirected,
                showReasoning: options.ShowReasoning,
                verbose: options.Verbose),
        };

    private static async Task<string> ResolveHeadlessPromptAsync(
        string? promptArg,
        CliEnvironment env,
        CancellationToken ct)
    {
        string? stdinText = null;
        if (env.IsInputRedirected)
        {
            stdinText = await env.Input.ReadToEndAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(stdinText))
                stdinText = null;
        }

        return (stdinText, promptArg) switch
        {
            (null, null) => string.Empty,
            (null, { } p) => p,
            ({ } s, null) => s.TrimEnd(),
            ({ } s, { } p) => $"{p}\n\n{s.TrimEnd()}",
        };
    }
}
