using System.Text.Json;
using System.Text.Json.Serialization;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Tools;
using Alcoler.Localization;

namespace Alcoler;

public sealed record WorkbenchModelConfig(
    string ModelId,
    int? ContextWindowTokens = null,
    string? DisplayName = null,
    bool Enabled = true,
    bool SmartConfiguration = true,
    int? MaxOutputTokens = null,
    bool? SupportsImage = null,
    bool? SupportsVideo = null,
    bool? SupportsAudio = null,
    bool? SupportsPdf = null,
    bool? SupportsJsonSchemaOutput = null,
    bool? SupportsNativeWebSearch = null,
    bool? SupportsMidConversationSystem = null,
    IReadOnlyList<string>? ReasoningLevels = null,
    string? ReasoningMapping = null,
    string? MaxOutputTokensMapping = null);

public sealed record WorkbenchProviderConfig(
    string Kind,
    string BaseUrl,
    string? ApiKey,
    IReadOnlyList<WorkbenchModelConfig> Models,
    string? Id = null,
    string? Name = null,
    bool Enabled = true,
    string? ApiKeyManagementUrl = null,
    string? TemplateId = null,
    string? AccessType = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveId => string.IsNullOrWhiteSpace(Id) ? Kind : Id;

    [System.Text.Json.Serialization.JsonIgnore]
    public string Label => string.IsNullOrWhiteSpace(Name) ? Kind : Name;
}

public sealed record WorkbenchDefaultModelConfig(string ProviderId, string ModelId);

public sealed record WorkbenchComposerConfig(
    PermissionMode DefaultMode = PermissionMode.Yolo,
    IReadOnlyDictionary<string, PermissionMode>? PendingSessionModes = null,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, ModelSelection>>? ModelSelections = null,
    IReadOnlyDictionary<string, ModelSelection>? RecentModelSelections = null,
    IReadOnlyList<string>? RemovedWorkspaceRoots = null,
    bool DefaultPlanEnabled = false)
{
    public const string DraftSessionKey = "__draft__";
}

public sealed record WorkbenchMcpServerConfig(
    string Name,
    string Command,
    IReadOnlyList<string>? Args = null,
    IReadOnlyDictionary<string, string>? Env = null);

// EmbeddedView selects the Windows browser backend: true embeds WebView2 in the app pane,
// false (and every non-Windows platform) runs the headless external Chromium backend.
// IdleCloseMinutes is the browser inactivity window; zero keeps browser sessions until app exit.
public sealed record WorkbenchBrowserConfig(
    bool? EmbeddedView = null,
    string? ExecutablePath = null,
    bool? Headless = null,
    bool? AllowInsecureMockKeychain = null,
    int? IdleCloseMinutes = null)
{
    public const int DefaultIdleCloseMinutes = 15;

    public int EffectiveIdleCloseMinutes =>
        Math.Clamp(IdleCloseMinutes ?? DefaultIdleCloseMinutes, 0, 1440);
}

// Remote gates the LAN mobile-control gateway; a null or disabled section keeps it off.
public sealed record WorkbenchRemoteConfig(
    bool? Enabled = null,
    int? Port = null,
    string? ConnectionCode = null)
{
    public const int DefaultPort = 8757;

    public int EffectivePort => Port is int port and >= 1 and <= 65535 ? port : DefaultPort;

    public WorkbenchRemoteConfig Clamped() => Port is int port
        ? this with { Port = Math.Clamp(port, 1, 65535) }
        : this;
}

// Alerts gates the task notification sounds; a null or unset entry keeps the sound on.
public sealed record WorkbenchAlertsConfig(
    bool? TaskCompleted = null,
    bool? AwaitingConfirmation = null);

// TaskOverlay gates the floating task window; a null or unset entry keeps it hidden.
public sealed record WorkbenchTaskOverlayConfig(bool? Visible = null);

public sealed record WorkbenchConfig(
    IReadOnlyList<WorkbenchProviderConfig> Providers,
    WorkbenchDefaultModelConfig? DefaultModel = null,
    IReadOnlyList<WorkbenchMcpServerConfig>? McpServers = null,
    string Theme = "dark",
    string Language = "auto",
    string? BraveApiKey = null,
    WorkbenchComposerConfig? Composer = null,
    ShellEnvironment? IntegratedTerminalShell = null,
    IReadOnlyList<string>? DisabledSkillPaths = null,
    bool AutoArchiveSessions = false,
    int AutoArchiveOlderThanDays = 7,
    WorkbenchBrowserConfig? Browser = null,
    WorkbenchRemoteConfig? Remote = null,
    WorkbenchAlertsConfig? Alerts = null,
    WorkbenchTaskOverlayConfig? TaskOverlay = null)
{
    public static string DefaultConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".alcoler",
        "config.json");

    public static WorkbenchConfig LoadOrDefault(string? path = null)
    {
        path ??= DefaultConfigPath;
        if (!File.Exists(path))
        {
            return new WorkbenchConfig([]);
        }

        var json = File.ReadAllText(path);
        var parsed = JsonSerializer.Deserialize<WorkbenchConfig>(json, JsonOptions);
        if (parsed is null)
        {
            return new WorkbenchConfig([]);
        }
        return parsed with
        {
            Theme = string.IsNullOrWhiteSpace(parsed.Theme) ? "dark" : parsed.Theme,
            Language = Loc.NormalizeConfiguredLanguage(parsed.Language),
            AutoArchiveOlderThanDays = Math.Clamp(parsed.AutoArchiveOlderThanDays, 1, 365),
            Remote = parsed.Remote?.Clamped(),
        };
    }

    public void Save(string? path = null)
    {
        path ??= DefaultConfigPath;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = Path.Combine(string.IsNullOrEmpty(directory) ? "." : directory, Path.GetRandomFileName());
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // temp cleanup is best effort; the original failure must propagate
            }
            throw;
        }
    }

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = WorkbenchConfigJsonContext.Default,
    };
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WorkbenchConfig))]
internal sealed partial class WorkbenchConfigJsonContext : JsonSerializerContext;

public static class WorkbenchDataPaths
{
    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".alcoler");

    public static string DatabasePath => Path.Combine(Root, "db", "db.sqlite");

    public static string ArtifactsPath => Path.Combine(Root, "artifacts");

    public static string ExecPath => Path.Combine(Root, "exec");

    public static string PlansPath => Path.Combine(Root, "plans");

    public static string LogsPath => Path.Combine(Root, "logs");
}
