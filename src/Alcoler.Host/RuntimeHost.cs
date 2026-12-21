using Alcoler.Adapters.Models;
using Alcoler.Adapters.Storage;
using Alcoler.Adapters.Tools;
using Alcoler.Auth;
using Alcoler.Browser;
using Alcoler.Browser.Chromium;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Tools;
using Alcoler.Git;
using Alcoler.Kernel.Runtime;
using Alcoler.Kernel.Subagents;
using Alcoler.Kernel.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Alcoler;

public sealed record HeadlessHostOptions
{
    public bool EnableBrowser { get; init; } = true;

    public bool EnableMcp { get; init; } = true;

    public bool SessionTitleGenerationEnabled { get; init; } = true;

    public AlcolerDataPaths? DataPaths { get; init; }

    public ILoggerFactory? LoggerFactory { get; init; }
}

public sealed class AlcolerHeadlessHost : IAsyncDisposable
{
    private readonly McpToolSource? _mcpTools;
    private readonly BrowserActivityBridge? _browserActivities;
    private readonly BrowserController? _browser;
    private readonly WebFetchTool _webFetch;
    private readonly WebSearchTool _webSearch;
    private bool _disposed;

    internal AlcolerHeadlessHost(
        AgentRuntime runtime,
        WorkbenchConfig config,
        AlcolerDataPaths dataPaths,
        ChatGptAccountService chatGptAccount,
        McpToolSource? mcpTools,
        BrowserActivityBridge? browserActivities,
        BrowserController? browser,
        WebFetchTool webFetch,
        WebSearchTool webSearch)
    {
        Runtime = runtime;
        Config = config;
        DataPaths = dataPaths;
        ChatGptAccount = chatGptAccount;
        _mcpTools = mcpTools;
        _browserActivities = browserActivities;
        _browser = browser;
        _webFetch = webFetch;
        _webSearch = webSearch;
    }

    public AgentRuntime Runtime { get; }

    public WorkbenchConfig Config { get; }

    public AlcolerDataPaths DataPaths { get; }

    public ChatGptAccountService ChatGptAccount { get; }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await Runtime.DisposeAsync().ConfigureAwait(false);
        _browserActivities?.Dispose();
        _browser?.Dispose();
        _webFetch.Dispose();
        _webSearch.Dispose();
        if (_mcpTools is not null)
            await _mcpTools.DisposeAsync().ConfigureAwait(false);
        ChatGptAccount.Dispose();
    }
}

public static class RuntimeHost
{
    public const string ChromiumCapabilitiesText =
        "Headless Chromium-family browser running as a separate OS process, with the Chromium sandbox enabled by default. "
        + "Each session uses an isolated profile persisted on disk, and downloads land in that profile's downloads directory. "
        + "There is no visible browser window: observe pages through snapshots and screenshots. Visibility and window control "
        + "are unavailable in headless mode. "
        + "Tabs are session-scoped. Use snapshot to discover elements; refs expire on navigation. "
        + "File upload and external browser attachment are not supported.";

    public static async Task<AlcolerHeadlessHost> CreateHeadlessHostAsync(
        WorkbenchConfig config,
        HeadlessHostOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new HeadlessHostOptions();
        var dataPaths = options.DataPaths ?? AlcolerDataPaths.Default;
        var loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        var mcpTools = options.EnableMcp ? new McpToolSource(config.McpServers, loggerFactory) : null;
        var webFetch = new WebFetchTool();
        var webSearch = new WebSearchTool(
            config.BraveApiKey ?? Environment.GetEnvironmentVariable("ALCOLER_BRAVE_API_KEY"));
        var chatGptAccount = new ChatGptAccountService(dataPaths.AuthPath);

        AgentRuntime? browserRuntime = null;
        BrowserController? browser = null;
        var extraTools = new List<ITool> { webFetch, webSearch };

        if (options.EnableBrowser)
        {
            var browserHost = new ChromiumBrowserHost(
                dataPaths.BrowserPath,
                new ChromiumBrowserOptions
                {
                    ExecutablePath = config.Browser?.ExecutablePath,
                    BinaryCacheRoot = dataPaths.BrowserRuntimePath,
                    Headless = config.Browser?.Headless,
                    AllowInsecureMockKeychain = config.Browser?.AllowInsecureMockKeychain == true,
                },
                loggerFactory.CreateLogger<ChromiumBrowserHost>());
            browser = new BrowserController(
                browserHost,
                loggerFactory.CreateLogger<BrowserController>(),
                backendName: "chromium",
                capabilitiesText: ChromiumCapabilitiesText,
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
            extraTools.Insert(0, new BrowserTool(browser));
        }

        AgentRuntime runtime;
        try
        {
            runtime = await BuildRuntimeAsync(
                config,
                ct,
                sessionTools: mcpTools is null ? null : mcpTools.GetToolsAsync,
                extraTools: extraTools,
                shellPreference: () => config.IntegratedTerminalShell,
                chatGptAccount: chatGptAccount,
                disabledSkillPathsProvider: () => config.DisabledSkillPaths ?? [],
                loggerFactory: loggerFactory,
                dataPaths: dataPaths,
                sessionTitleGenerationEnabled: options.SessionTitleGenerationEnabled);
        }
        catch
        {
            browser?.Dispose();
            webFetch.Dispose();
            webSearch.Dispose();
            if (mcpTools is not null)
                await mcpTools.DisposeAsync().ConfigureAwait(false);
            chatGptAccount.Dispose();
            throw;
        }

        browserRuntime = runtime;
        var browserActivities = browser is null
            ? null
            : new BrowserActivityBridge(runtime, browser, loggerFactory.CreateLogger<BrowserActivityBridge>());

        return new AlcolerHeadlessHost(
            runtime, config, dataPaths, chatGptAccount, mcpTools, browserActivities, browser, webFetch, webSearch);
    }

    public static async Task<AgentRuntime> BuildRuntimeAsync(
        WorkbenchConfig config,
        CancellationToken ct,
        Func<CancellationToken, ValueTask<IReadOnlyList<ITool>>>? sessionTools = null,
        IReadOnlyList<ITool>? extraTools = null,
        Func<ShellEnvironment?>? shellPreference = null,
        ChatGptAccountService? chatGptAccount = null,
        Func<IReadOnlyList<string>>? disabledSkillPathsProvider = null,
        ILoggerFactory? loggerFactory = null,
        AlcolerDataPaths? dataPaths = null,
        bool sessionTitleGenerationEnabled = true)
    {
        dataPaths ??= AlcolerDataPaths.Default;
        Directory.CreateDirectory(Path.GetDirectoryName(dataPaths.DatabasePath)!);
        Directory.CreateDirectory(dataPaths.ArtifactsPath);
        Directory.CreateDirectory(dataPaths.ExecPath);
        Directory.CreateDirectory(dataPaths.PlansPath);

        var store = new SqliteSessionStore(dataPaths.DatabasePath);
        try
        {
            await store.InitializeAsync(ct);
            var artifacts = new FileArtifactStore(dataPaths.ArtifactsPath);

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
                OwnsStore = true,
                Artifacts = artifacts,
                Providers = BuildProviders(config, chatGptAccount),
                Tools = tools,
                SessionToolsProvider = sessionTools,
                WorkspaceFactory = root => new WorkspaceToolEnvironment(root, artifacts),
                DefaultModel = WorkbenchModelCatalog.DefaultSelection(config),
                SessionTitleGenerationEnabled = sessionTitleGenerationEnabled,
                TodoStore = todoStore,
                PlanFileStore = new FilePlanFileStore(dataPaths.PlansPath),
                GitSnapshotProvider = GitSnapshotCollector.Collect,
                UserDataDirectory = dataPaths.UserDataDirectory,
                SubagentOutputRoot = dataPaths.ExecPath,
                ToolOutputRoot = dataPaths.ExecPath,
                ResolveShell = snapshot => ShellResolver.ResolveEnvironment(
                    shellPreference is null ? config.IntegratedTerminalShell : shellPreference(), snapshot),
                DisabledSkillPathsProvider = disabledSkillPathsProvider,
                Logging = loggerFactory,
            });
            return runtime;
        }
        catch
        {
            await store.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static TimeSpan? BrowserIdleCloseTimeout(WorkbenchConfig config)
    {
        var minutes = config.Browser?.EffectiveIdleCloseMinutes ?? WorkbenchBrowserConfig.DefaultIdleCloseMinutes;
        return minutes <= 0 ? null : TimeSpan.FromMinutes(minutes);
    }

    public static IReadOnlyList<IModelProvider> BuildProviders(
        WorkbenchConfig config,
        ChatGptAccountService? chatGptAccount = null) =>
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

public sealed class BrowserActivityBridge : IDisposable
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
