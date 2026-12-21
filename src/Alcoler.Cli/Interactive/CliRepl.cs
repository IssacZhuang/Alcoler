using System.Text;
using Alcoler.Cli.Rendering;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;

namespace Alcoler.Cli;

public sealed class CliRepl
{
    private readonly IAgentRuntime _runtime;
    private readonly TextReader _input;
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly AnsiStyle _style;
    private readonly bool _showReasoning;
    private readonly bool _verbose;
    private readonly ICliInteractionHandler _interactionHandler;
    private readonly Action<CancellationTokenSource?>? _setActiveTurnInterrupt;
    private readonly CliSlashCommandHandler _slashHandler;

    public CliRepl(
        IAgentRuntime runtime,
        WorkbenchConfig config,
        TextReader input,
        TextWriter stdout,
        TextWriter stderr,
        AnsiStyle style,
        bool showReasoning = false,
        bool verbose = false,
        ICliInteractionHandler? interactionHandler = null,
        Action<CancellationTokenSource?>? setActiveTurnInterrupt = null,
        ComposerSkillCatalog? skillCatalog = null)
    {
        _runtime = runtime;
        _input = input;
        _stdout = stdout;
        _stderr = stderr;
        _style = style;
        _showReasoning = showReasoning;
        _verbose = verbose;
        _interactionHandler = interactionHandler ?? new InteractiveCliInteractionHandler(input, stdout, style);
        _setActiveTurnInterrupt = setActiveTurnInterrupt;
        _slashHandler = new CliSlashCommandHandler(
            runtime, config, stdout, stderr, style, skillCatalog ?? new ComposerSkillCatalog());
    }

    public async Task<int> RunAsync(
        SessionHandle initialSession,
        bool resumed,
        CancellationToken hardCancelToken)
    {
        var session = initialSession;
        var renderer = new TerminalTurnRenderer(
            _stdout, _stderr, _style, splitStreams: false, showReasoning: _showReasoning, verbose: _verbose);

        try
        {
            var initialSnapshot = CaptureSnapshot(session.Id);
            PrintBanner(session, initialSnapshot.State, resumed);
            if (resumed)
                PrintRecentHistory(initialSnapshot.Rows);

            while (!hardCancelToken.IsCancellationRequested)
            {
                var line = await ReadPromptInputAsync(CaptureSnapshot(session.Id).State, hardCancelToken).ConfigureAwait(false);
                if (line is null)
                    break;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (CliSlashCommands.TryParse(line, out var slash))
                {
                    var outcome = await _slashHandler.ExecuteAsync(
                        slash, session, renderer, hardCancelToken).ConfigureAwait(false);
                    if (outcome.ExitRequested)
                        break;
                    if (outcome.NewSession is { } switched)
                    {
                        if (session.Id != switched.Handle.Id)
                            await _runtime.UnloadIdleSessionsAsync(TimeSpan.Zero, switched.Handle.Id, hardCancelToken)
                                .ConfigureAwait(false);
                        session = switched.Handle;
                        var switchedSnapshot = CaptureSnapshot(session.Id);
                        PrintBanner(session, switchedSnapshot.State, switched.Resumed);
                        if (switched.Resumed)
                            PrintRecentHistory(switchedSnapshot.Rows);
                    }
                    if (outcome.PromptToSend is not { Length: > 0 } prompt)
                        continue;

                    await ExecuteTurnAsync(
                        session, renderer, prompt,
                        planEnabled: outcome.PlanOverride,
                        workflows: outcome.WorkflowsOverride,
                        hardCancelToken).ConfigureAwait(false);
                    continue;
                }

                await ExecuteTurnAsync(session, renderer, line, null, null, hardCancelToken).ConfigureAwait(false);
            }

            return hardCancelToken.IsCancellationRequested ? CliExitCodes.Cancelled : CliExitCodes.Success;
        }
        finally
        {
            _setActiveTurnInterrupt?.Invoke(null);
        }
    }

    private ConversationSnapshot CaptureSnapshot(SessionId sessionId)
    {
        using var projection = _runtime.Subscribe(sessionId);
        return projection.Snapshot();
    }

    private Task ExecuteTurnAsync(
        SessionHandle session,
        ITurnRenderer renderer,
        string prompt,
        bool? planEnabled,
        IReadOnlyList<string>? workflows,
        CancellationToken hardCancelToken) =>
        CliTurnRunner.RunWithInterruptAsync(
            _runtime,
            CaptureSnapshot(session.Id),
            new CliTurnRequest(session.Id, prompt, Workflows: workflows, PlanEnabled: planEnabled),
            renderer,
            _interactionHandler,
            _setActiveTurnInterrupt,
            hardCancelToken);

    private void PrintBanner(SessionHandle session, ConversationState state, bool resumed)
    {
        var action = resumed ? "Resumed session" : "Session";
        var planSuffix = state.PlanEnabled ? " | plan" : string.Empty;
        var wfSuffix = state.ActiveWorkflows is { Count: > 0 } wfs ? $" | workflows: {string.Join(",", wfs)}" : string.Empty;
        _stdout.WriteLine(_style.Bold("Alcoler CLI") + _style.Dim($"  ({action} {SessionService.ShortId(session.Id)})"));
        _stdout.WriteLine(_style.Dim(
            $"  workspace: {session.WorkspaceRoot} | model: {ModelResolver.FormatSelection(state.ModelSelection)} | mode: {state.Mode.ToString().ToLowerInvariant()}{planSuffix}{wfSuffix}"));
        _stdout.WriteLine(_style.Dim("  Type /help for commands, /exit to quit."));
    }

    private void PrintRecentHistory(IReadOnlyList<ConversationRow> rows)
    {
        var messages = rows.Where(r => r is UserMessageRow or AssistantMessageRow).TakeLast(6).ToList();
        if (messages.Count == 0)
            return;

        _stdout.WriteLine(_style.Dim("--- recent history ---"));
        foreach (var row in messages)
        {
            switch (row)
            {
                case UserMessageRow user:
                    _stdout.WriteLine(_style.Blue("you> ") + Preview(user.Text));
                    break;
                case AssistantMessageRow assistant:
                    var text = TerminalTurnRenderer.ExtractText(assistant.Parts);
                    if (text.Length > 0)
                        _stdout.WriteLine(_style.Dim("assistant> ") + Preview(text));
                    break;
            }
        }
        _stdout.WriteLine(_style.Dim("----------------------"));
    }

    private async Task<string?> ReadPromptInputAsync(ConversationState state, CancellationToken ct)
    {
        var prefix = state.PlanEnabled ? "plan> " : "> ";
        _stdout.Write(_style.Cyan(prefix));
        _stdout.Flush();

        var first = await _input.ReadLineAsync(ct).ConfigureAwait(false);
        if (first is null)
            return null;

        if (!first.EndsWith('\\'))
            return first;

        var builder = new StringBuilder();
        var current = first;
        while (current.EndsWith('\\'))
        {
            builder.Append(current[..^1]).Append('\n');
            _stdout.Write(_style.Dim("... "));
            _stdout.Flush();
            var next = await _input.ReadLineAsync(ct).ConfigureAwait(false);
            if (next is null)
                break;
            current = next;
        }
        if (!current.EndsWith('\\'))
            builder.Append(current);
        return builder.ToString();
    }

    private static string Preview(string text)
    {
        var single = text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        return single.Length <= 140 ? single : single[..137] + "...";
    }
}
