using System.Reflection;
using Alcoler.Cli.Commands;
using Alcoler.Cli.Rendering;
using Alcoler.Contracts.Events;
using Alcoler.Logging;

namespace Alcoler.Cli;

public sealed class CliEnvironment
{
    public required TextReader Input { get; init; }

    public required TextWriter Stdout { get; init; }

    public required TextWriter Stderr { get; init; }

    public bool IsInputRedirected { get; init; }

    public bool IsOutputRedirected { get; init; }

    public string CurrentDirectory { get; init; } = Directory.GetCurrentDirectory();

    public Func<WorkbenchConfig, HeadlessHostOptions, CancellationToken, Task<AlcolerHeadlessHost>>? CreateHostAsync { get; init; }

    public Action<string>? InitializeLogging { get; init; }

    public Action<CancellationTokenSource?>? SetActiveTurnInterrupt { get; init; }
}

public static class CliApp
{
    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        CliEnvironment env,
        CancellationToken hardCancelToken = default)
    {
        var parsed = CliArgs.Parse(args);
        if (!parsed.IsSuccess || parsed.Options is null)
        {
            env.Stderr.WriteLine($"Error: {parsed.Error}");
            return CliExitCodes.InvalidArguments;
        }

        var options = parsed.Options;
        var style = AnsiStyle.Detect(options.NoColor, env.IsOutputRedirected);

        if (options.Command == CliCommandKind.Help)
        {
            env.Stdout.WriteLine(CliArgs.GetHelpText(options.HelpTopic));
            return CliExitCodes.Success;
        }

        if (options.Command == CliCommandKind.Version)
        {
            env.Stdout.WriteLine($"Alcoler.Cli {GetVersion()}");
            return CliExitCodes.Success;
        }

        try
        {
            return await ExecuteAsync(options, env, style, hardCancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (hardCancelToken.IsCancellationRequested)
        {
            return ReportError(options, env, "Cancelled.", CliExitCodes.Cancelled);
        }
        catch (Exception ex)
        {
            AppLog.LogUnhandled("Cli.Execute", ex);
            return ReportError(options, env, ex.Message, CliExitCodes.Error);
        }
    }

    internal static int ReportError(CliOptions options, CliEnvironment env, string error, int code)
    {
        env.Stderr.WriteLine($"Error: {error}");
        if (options.Command == CliCommandKind.Run && options.OutputFormat != CliOutputFormat.Text
            && (options.Prompt is not null || env.IsInputRedirected))
        {
            ITurnRenderer renderer = options.OutputFormat == CliOutputFormat.Json
                ? new JsonTurnRenderer(env.Stdout) : new JsonlTurnRenderer(env.Stdout);
            var outcome = code == CliExitCodes.Cancelled ? TurnOutcome.Cancelled : TurnOutcome.Failed;
            renderer.OnTurnFinished(new CliTurnResult(default, outcome, string.Empty, error, 0, null, null, 0));
        }
        return code;
    }

    private static async Task<int> ExecuteAsync(
        CliOptions options, CliEnvironment env, AnsiStyle style, CancellationToken hardCancelToken)
    {
        var dataPaths = string.IsNullOrWhiteSpace(options.DataDirectory)
            ? AlcolerDataPaths.Default
            : new AlcolerDataPaths(Path.GetFullPath(options.DataDirectory, env.CurrentDirectory));
        env.InitializeLogging?.Invoke(dataPaths.LogsPath);
        var configPath = string.IsNullOrWhiteSpace(options.ConfigPath)
            ? dataPaths.ConfigPath
            : Path.GetFullPath(options.ConfigPath, env.CurrentDirectory);

        if (options.Command == CliCommandKind.Auth)
        {
            return await AuthCommand.ExecuteAsync(dataPaths, options, env.Stdout, env.Stderr, style, hardCancelToken)
                .ConfigureAwait(false);
        }

        WorkbenchConfig config;
        try
        {
            config = WorkbenchConfig.LoadOrDefault(configPath);
        }
        catch (Exception ex)
        {
            return ReportError(options, env, $"Failed to load config from '{configPath}': {ex.Message}", CliExitCodes.Error);
        }

        if (options.Command == CliCommandKind.Models)
        {
            return ModelsCommand.Execute(config, options, env.Stdout, style);
        }

        var workspaceRoot = SessionService.NormalizeWorkspaceRoot(options.WorkspaceRoot, env.CurrentDirectory);
        if (!Directory.Exists(workspaceRoot))
        {
            return ReportError(options, env, $"Workspace directory does not exist: {workspaceRoot}", CliExitCodes.InvalidArguments);
        }

        var isHeadlessRun = options.Command == CliCommandKind.Run
            && (options.Prompt is not null || env.IsInputRedirected);
        var hostOptions = new HeadlessHostOptions
        {
            EnableBrowser = !options.DisableBrowser && options.Command == CliCommandKind.Run,
            EnableMcp = !options.DisableMcp && options.Command == CliCommandKind.Run,
            SessionTitleGenerationEnabled = options.Command == CliCommandKind.Run && !isHeadlessRun,
            DataPaths = dataPaths,
            LoggerFactory = AppLog.Factory,
        };

        var hostFactory = env.CreateHostAsync ?? RuntimeHost.CreateHeadlessHostAsync;
        await using var host = await hostFactory(config, hostOptions, hardCancelToken).ConfigureAwait(false);

        if (options.Command == CliCommandKind.Sessions)
        {
            return await SessionsCommand.ExecuteAsync(
                host.Runtime, options, workspaceRoot, env.Stdout, env.Stderr, style, hardCancelToken).ConfigureAwait(false);
        }

        return await RunCommand.ExecuteAsync(
            host.Runtime, config, options, workspaceRoot, env, style, isHeadlessRun, hardCancelToken, dataPaths).ConfigureAwait(false);
    }

    private static string GetVersion() =>
        typeof(CliApp).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0]
        ?? "0.1.0";
}
