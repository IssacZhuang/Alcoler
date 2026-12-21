using Alcoler.Adapters.Storage;
using Alcoler.Adapters.Tools;
using Alcoler.Audio;
using Alcoler.Auth;
using Alcoler.Browser;
using Alcoler.Browser.Chromium;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Tools;
using Alcoler.Kernel.Runtime;
using Alcoler.Logging;
using Alcoler.Remote;
using Alcoler.Ui;
using Alcoler.ViewModel;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace Alcoler;

public static class Composition
{
    public static async Task<WorkbenchViewModel> BuildWorkbenchAsync(WorkbenchConfig config, CancellationToken ct)
    {
        var loggerFactory = AppLog.Factory;
        var mcpTools = new McpToolSource(config.McpServers, loggerFactory);
        var embedded = config.Browser?.EmbeddedView ?? OperatingSystem.IsWindows();
        IBrowserHost browserHost;
        if (embedded)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException(
                    "The embedded browser view requires Windows. Remove browser.embeddedView from the configuration to use the headless Chromium backend.");
            }
            browserHost = new WebViewBrowserHost(Path.Combine(WorkbenchDataPaths.Root, "browser"));
        }
        else
        {
            browserHost = new ChromiumBrowserHost(
                Path.Combine(WorkbenchDataPaths.Root, "browser"),
                new ChromiumBrowserOptions
                {
                    ExecutablePath = config.Browser?.ExecutablePath,
                    Headless = config.Browser?.Headless,
                    AllowInsecureMockKeychain = config.Browser?.AllowInsecureMockKeychain == true,
                },
                loggerFactory.CreateLogger<ChromiumBrowserHost>());
        }
        var backend = embedded ? "webview2" : "chromium";
        AgentRuntime? browserRuntime = null;
        var browser = new BrowserController(browserHost, loggerFactory.CreateLogger<BrowserController>(),
            backendName: backend, capabilitiesText: backend == "chromium" ? RuntimeHost.ChromiumCapabilitiesText : null,
            idleCloseTimeout: RuntimeHost.BrowserIdleCloseTimeout(config),
            isSessionActive: sessionId => browserRuntime is ISessionActivityRuntime activities
                && activities.GetSessionActivity(sessionId)?.HasActiveWork == true);
        browserHost.NewTabRequested += async (_, request) =>
        {
            try
            {
                await browser.OpenPopupAsync(request.SessionId, request.OpenerTabId, request.Url,
                    CancellationToken.None, request.TargetId);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
            }
        };
        var webFetch = new WebFetchTool();
        var webSearch = new WebSearchTool(
            config.BraveApiKey ?? Environment.GetEnvironmentVariable("ALCOLER_BRAVE_API_KEY"));
        var extraTools = new List<ITool> { new BrowserTool(browser), webFetch, webSearch };
        var currentConfig = config;
        var chatGptAccount = new ChatGptAccountService(Path.Combine(WorkbenchDataPaths.Root, "auth.json"));
        AgentRuntime runtime;
        try
        {
            runtime = await BuildRuntimeAsync(config, ct, mcpTools.GetToolsAsync, extraTools,
                () => Volatile.Read(ref currentConfig).IntegratedTerminalShell, chatGptAccount,
                () => Volatile.Read(ref currentConfig).DisabledSkillPaths ?? [], loggerFactory);
        }
        catch
        {
            browser.Dispose();
            webFetch.Dispose();
            webSearch.Dispose();
            await mcpTools.DisposeAsync();
            throw;
        }
        browserRuntime = runtime;
        var browserActivities = new BrowserActivityBridge(runtime, browser, loggerFactory.CreateLogger<BrowserActivityBridge>());
        // A second artifact store over the shared root is safe: FileArtifactStore is stateless
        // beyond the root path, and BuildRuntimeAsync keeps its own instance private.
        var remoteAccess = new RemoteAccessViewModel(
            () => runtime,
            Path.Combine(WorkbenchDataPaths.Root, "remote"),
            new FileArtifactStore(WorkbenchDataPaths.ArtifactsPath).TryLoadAsync,
            ProductVersion,
            () => BuildRemoteModelCatalog(Volatile.Read(ref currentConfig)),
            async (sessionId, workspaceRoot, cancellationToken) =>
            {
                if (sessionId is { } id)
                {
                    var session = await runtime.GetSessionHandleAsync(id, cancellationToken);
                    if (session is null)
                        return null;
                    workspaceRoot = session.WorkspaceRoot;
                }
                return BuildRemoteSlashCatalog(workspaceRoot, Volatile.Read(ref currentConfig).DisabledSkillPaths);
            },
            artifactThumbnailGenerator: async (bytes, cancellationToken) =>
                await ArtifactImageThumbnail.GenerateAsync(bytes, cancellationToken) is { } thumbnail
                    ? new ArtifactThumbnail(thumbnail, ArtifactImageThumbnail.MimeType)
                    : null);
        if (config.Remote?.Enabled == true)
        {
            // Start failures surface through the settings status line, not startup.
            await remoteAccess.ApplyConfigAsync(config.Remote, ct);
        }
        var workbench = new WorkbenchViewModel(
            runtime,
            AvaloniaUiScheduler.Instance,
            config,
            CombineDisposables(
                mcpTools,
                new AsyncActionDisposable(() =>
                {
                    browserActivities.Dispose();
                    browser.Dispose();
                    webFetch.Dispose();
                    webSearch.Dispose();
                })),
            chatGptAccount: chatGptAccount,
            browserPane: new BrowserPaneViewModel(browser, AvaloniaUiScheduler.Instance,
                pagePresenterFactory: browserHost is WebViewBrowserHost webViewHost ? webViewHost.CreatePagePresenter : null),
            saveComposer: composer => (WorkbenchConfig.LoadOrDefault() with { Composer = composer }).Save(),
            saveTaskOverlay: taskOverlay =>
                (WorkbenchConfig.LoadOrDefault() with { TaskOverlay = taskOverlay }).Save(),
            applySettings: saved =>
            {
                Volatile.Write(ref currentConfig, saved);
                browser.IdleCloseTimeout = RuntimeHost.BrowserIdleCloseTimeout(saved);
                runtime.ApplyProviderConfiguration(
                    BuildProviders(saved, chatGptAccount),
                    WorkbenchModelCatalog.DefaultSelection(saved));
                mcpTools.Update(saved.McpServers);
                _ = remoteAccess.ApplyConfigAsync(saved.Remote);
            },
            remoteAccess: remoteAccess,
            taskAlertSounds: TaskAlertSounds.Instance);
        await workbench.RefreshFromRuntimeAsync();
        return workbench;
    }

    public static Task<AgentRuntime> BuildRuntimeAsync(
        WorkbenchConfig config,
        CancellationToken ct,
        Func<CancellationToken, ValueTask<IReadOnlyList<ITool>>>? sessionTools = null,
        IReadOnlyList<ITool>? extraTools = null,
        Func<ShellEnvironment?>? shellPreference = null,
        ChatGptAccountService? chatGptAccount = null,
        Func<IReadOnlyList<string>>? disabledSkillPathsProvider = null,
        ILoggerFactory? loggerFactory = null) =>
        RuntimeHost.BuildRuntimeAsync(
            config, ct, sessionTools, extraTools, shellPreference, chatGptAccount, disabledSkillPathsProvider, loggerFactory);

    private static string? ProductVersion => typeof(WorkbenchViewModel).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+')[0];

    private static IAsyncDisposable? CombineDisposables(IAsyncDisposable? first, IAsyncDisposable? second) =>
        (first, second) switch
        {
            (null, null) => null,
            ({ } a, null) => a,
            (null, { } b) => b,
            ({ } a, { } b) => new CompositeAsyncDisposable(a, b),
        };

    private sealed class CompositeAsyncDisposable(IAsyncDisposable first, IAsyncDisposable second) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await first.DisposeAsync();
            await second.DisposeAsync();
        }
    }

    private sealed class AsyncActionDisposable(Action dispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            dispose();
            return ValueTask.CompletedTask;
        }
    }

    internal static RemoteModelCatalog BuildRemoteModelCatalog(WorkbenchConfig config)
    {
        var models = config.Providers.Where(provider => provider.Enabled)
            .SelectMany(provider => provider.Models.Where(model => model.Enabled)
                .Select(model => new RemoteModelChoice(
                    provider.EffectiveId,
                    provider.Label,
                    model.ModelId,
                    model.DisplayName ?? $"{provider.EffectiveId}:{model.ModelId}",
                    WorkbenchModelCatalog.Resolve(provider, model).ReasoningLevels ?? [])))
            .ToArray();
        return new RemoteModelCatalog(models, WorkbenchModelCatalog.DefaultSelection(config));
    }

    internal static RemoteSlashCatalog BuildRemoteSlashCatalog(
        string? workspaceRoot,
        IReadOnlyList<string>? disabledSkillPaths,
        ComposerSkillCatalog? skillCatalog = null)
    {
        List<RemoteSlashEntry> entries = [];
        foreach (var (name, description) in ComposerCommands.SuggestionsFor("/"))
        {
            if (ComposerCommands.TryParse("/" + name, out var command))
                entries.Add(new RemoteSlashEntry(name, description, command.Kind.ToString().ToLowerInvariant()));
        }
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var builtInNames = entries.Select(entry => entry.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            entries.AddRange((skillCatalog ?? new ComposerSkillCatalog()).GetEntries(workspaceRoot, disabledSkillPaths)
                .Where(entry => !builtInNames.Contains(entry.Name))
                .Select(entry => new RemoteSlashEntry(entry.Name, entry.Description, "skill")));
        }
        return new RemoteSlashCatalog(entries);
    }

    internal static IReadOnlyList<IModelProvider> BuildProviders(WorkbenchConfig config, ChatGptAccountService? chatGptAccount = null) =>
        RuntimeHost.BuildProviders(config, chatGptAccount);
}
