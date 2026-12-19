using Alcoler.Adapters.Models;
using Alcoler.Adapters.Storage;
using Alcoler.Adapters.Tools;
using Alcoler.Audio;
using Alcoler.Browser;
using Alcoler.Browser.Chromium;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Storage;
using Alcoler.Contracts.Tools;
using Alcoler.Kernel.Runtime;
using Alcoler.Kernel.Subagents;
using Alcoler.Kernel.Tools;
using Alcoler.Logging;
using Alcoler.Auth;
using Alcoler.Git;
using Alcoler.Remote;
using Alcoler.Ui;
using Alcoler.ViewModel;
using System.Reflection;
using Microsoft.Extensions.Logging;

namespace Alcoler;

public static class Composition
{
    public static async Task<WorkbenchViewModel> BuildWorkbenchAsync(WorkbenchConfig config, CancellationToken ct)
    {
        var loggerFactory = AppLog.Factory;
        var mcpTools = new McpToolSource(config.McpServers, loggerFactory);
        const string ChromiumCapabilitiesText =
            "Headless Chromium-family browser running as a separate OS process, with the Chromium sandbox enabled by default. "
            + "Each session uses an isolated profile persisted on disk, and downloads land in that profile's downloads directory. "
            + "There is no visible browser window: observe pages through snapshots and screenshots. Visibility and window control "
            + "are unavailable in headless mode. "
            + "Tabs are session-scoped. Use snapshot to discover elements; refs expire on navigation. "
            + "File upload and external browser attachment are not supported.";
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
            backendName: backend, capabilitiesText: backend == "chromium" ? ChromiumCapabilitiesText : null,
            idleCloseTimeout: BrowserIdleCloseTimeout(config),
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
        var remoteArtifacts = new FileArtifactStore(WorkbenchDataPaths.ArtifactsPath);
        var remoteAccess = new RemoteAccessViewModel(
            () => runtime,
            Path.Combine(WorkbenchDataPaths.Root, "remote"),
            remoteArtifacts.TryLoadAsync,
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
                    : null,
            artifactStreamLoader: remoteArtifacts.OpenReadAsync);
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
                browser.IdleCloseTimeout = BrowserIdleCloseTimeout(saved);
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

    public static async Task<AgentRuntime> BuildRuntimeAsync(
        WorkbenchConfig config,
        CancellationToken ct,
        Func<CancellationToken, ValueTask<IReadOnlyList<ITool>>>? sessionTools = null,
        IReadOnlyList<ITool>? extraTools = null,
        Func<ShellEnvironment?>? shellPreference = null,
        ChatGptAccountService? chatGptAccount = null,
        Func<IReadOnlyList<string>>? disabledSkillPathsProvider = null,
        ILoggerFactory? loggerFactory = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(WorkbenchDataPaths.DatabasePath)!);
        Directory.CreateDirectory(WorkbenchDataPaths.ArtifactsPath);
        Directory.CreateDirectory(WorkbenchDataPaths.ExecPath);
        Directory.CreateDirectory(WorkbenchDataPaths.PlansPath);

        var store = new SqliteSessionStore(WorkbenchDataPaths.DatabasePath);
        await store.InitializeAsync(ct);
        var artifacts = new FileArtifactStore(WorkbenchDataPaths.ArtifactsPath);

        var todoStore = new InMemoryTodoStore();
        var messenger = new SubagentMessenger();
        AgentRuntime? runtime = null;
        var tools = new List<ITool>(DefaultToolSet.Create())
        {
            new TodoWriteTool(todoStore),
            new TodoReadTool(todoStore),
            new ExitPlanModeTool(),
            new AskUserQuestionTool(),
            new SkillTool(),
            new TaskOutputTool(),
            new TaskStopTool(),
            new ReadSessionContextTool(store),
            new SendMessageTool(messenger),
            SubagentWiring.CreateTool(
                () => runtime ?? throw new InvalidOperationException("runtime is not initialized"),
                messenger),
        };
        if (extraTools is not null)
        {
            tools.AddRange(extraTools);
        }

        runtime = new AgentRuntime(new AgentRuntimeOptions
        {
            Store = store,
            Artifacts = artifacts,
            Providers = BuildProviders(config, chatGptAccount),
            Tools = tools,
            SessionToolsProvider = sessionTools,
            WorkspaceFactory = root => new WorkspaceToolEnvironment(root, artifacts),
            DefaultModel = WorkbenchModelCatalog.DefaultSelection(config),
            SessionTitleGenerationEnabled = true,
            TodoStore = todoStore,
            PlanFileStore = new FilePlanFileStore(WorkbenchDataPaths.PlansPath),
            GitSnapshotProvider = GitSnapshotCollector.Collect,
            SubagentOutputRoot = WorkbenchDataPaths.ExecPath,
            ToolOutputRoot = WorkbenchDataPaths.ExecPath,
            ResolveShell = snapshot => ShellResolver.ResolveEnvironment(
                shellPreference is null ? config.IntegratedTerminalShell : shellPreference(), snapshot),
            DisabledSkillPathsProvider = disabledSkillPathsProvider,
            Logging = loggerFactory,
        });
        return runtime;
    }

    private static string? ProductVersion => typeof(WorkbenchViewModel).Assembly
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+')[0];

    private static TimeSpan? BrowserIdleCloseTimeout(WorkbenchConfig config)
    {
        var minutes = config.Browser?.EffectiveIdleCloseMinutes ?? WorkbenchBrowserConfig.DefaultIdleCloseMinutes;
        return minutes <= 0 ? null : TimeSpan.FromMinutes(minutes);
    }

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

    private sealed class BrowserActivityBridge : IDisposable
    {
        private readonly AgentRuntime _runtime;
        private readonly BrowserController _browser;
        private readonly ILogger _logger;
        private readonly ISessionActivityRuntime? _activities;
        private readonly Lock _sync = new();
        private readonly HashSet<SessionId> _activeSessions = [];
        private bool _disposed;

        public BrowserActivityBridge(AgentRuntime runtime, BrowserController browser, ILogger logger)
        {
            _runtime = runtime;
            _browser = browser;
            _logger = logger;
            _activities = runtime as ISessionActivityRuntime;
            if (_activities is not null)
            {
                foreach (var activity in _activities.GetSessionActivities())
                {
                    if (activity.HasActiveWork) _activeSessions.Add(activity.SessionId);
                }
                _activities.SessionActivityChanged += OnSessionActivityChanged;
            }
            _runtime.SessionDeleted += OnSessionDeleted;
        }

        private void OnSessionActivityChanged(SessionId sessionId)
        {
            if (_disposed || _activities is null) return;
            var active = _activities.GetSessionActivity(sessionId)?.HasActiveWork == true;
            bool becameIdle;
            lock (_sync)
            {
                if (active)
                {
                    _activeSessions.Add(sessionId);
                    return;
                }
                becameIdle = _activeSessions.Remove(sessionId);
            }
            if (becameIdle) _browser.TouchSession(sessionId);
        }

        private void OnSessionDeleted(SessionId sessionId)
        {
            if (_disposed) return;
            _ = CloseDeletedSessionAsync(sessionId);
        }

        private async Task CloseDeletedSessionAsync(SessionId sessionId)
        {
            try
            {
                await _browser.CloseSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                _logger.LogWarning(ex, "Closing the browser for deleted session {SessionId} failed", sessionId);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_activities is not null) _activities.SessionActivityChanged -= OnSessionActivityChanged;
            _runtime.SessionDeleted -= OnSessionDeleted;
        }
    }

    internal static RemoteModelCatalog BuildRemoteModelCatalog(WorkbenchConfig config)
    {
        var models = config.Providers.Where(provider => provider.Enabled)
            .SelectMany(provider => provider.Models.Where(model => model.Enabled)
                .Select(model =>
                {
                    var properties = WorkbenchModelCatalog.Resolve(provider, model);
                    var responses = provider.Kind.Equals("openai-responses", StringComparison.OrdinalIgnoreCase);
                    return new RemoteModelChoice(provider.EffectiveId, provider.Label, model.ModelId,
                        model.DisplayName ?? $"{provider.EffectiveId}:{model.ModelId}", properties.ReasoningLevels ?? [],
                        responses && properties.SupportsAudio, responses && properties.SupportsVideo && properties.SupportsToolCall);
                }))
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
        [.. config.Providers.Where(provider => provider.Enabled).Select(provider => BuildProvider(provider, chatGptAccount))];

    private static IModelProvider BuildProvider(WorkbenchProviderConfig provider, ChatGptAccountService? chatGptAccount) =>
        provider.Kind.ToLowerInvariant() switch
        {
            "anthropic" => new AnthropicModelProvider(
                provider.ApiKey ?? string.Empty,
                string.IsNullOrWhiteSpace(provider.BaseUrl) ? "https://api.anthropic.com" : provider.BaseUrl,
                modelProperties: ToProperties(provider),
                providerId: provider.EffectiveId),
            "openai-compatible" => new OpenAiCompatibleModelProvider(
                provider.BaseUrl,
                provider.ApiKey ?? string.Empty,
                modelProperties: ToProperties(provider),
                providerId: provider.EffectiveId),
            // The account channel resolves its bearer per request; the static
            // key stays empty so nothing but the OAuth token is ever sent.
            "openai-responses" when provider.AccessType == ProviderTemplate.ChatGptAccount => new OpenAiResponsesModelProvider(
                provider.BaseUrl,
                string.Empty,
                modelProperties: ToProperties(provider),
                providerId: provider.EffectiveId,
                accessTokenSource: chatGptAccount is null
                    ? null
                    : ct => chatGptAccount.GetAccessTokenAsync(ct)),
            "openai-responses" => new OpenAiResponsesModelProvider(
                provider.BaseUrl,
                provider.ApiKey ?? string.Empty,
                modelProperties: ToProperties(provider),
                providerId: provider.EffectiveId),
            _ => throw new InvalidOperationException($"Unknown provider kind '{provider.Kind}'."),
        };

    private static IReadOnlyDictionary<string, ModelProperties> ToProperties(WorkbenchProviderConfig provider) =>
        provider.Models
            .Where(model => model.Enabled)
            .ToDictionary(model => model.ModelId, model => WorkbenchModelCatalog.Resolve(provider, model));
}
