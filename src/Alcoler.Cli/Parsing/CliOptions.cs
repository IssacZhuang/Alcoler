using Alcoler.Contracts.Permissions;

namespace Alcoler.Cli;

public enum CliOutputFormat
{
    Text,
    Json,
    Jsonl,
}

public enum CliCommandKind
{
    Run,
    Sessions,
    Models,
    Auth,
    Help,
    Version,
}

public enum SessionsSubcommand
{
    List,
    Archive,
    Unarchive,
    PurgeArchived,
    Rename,
}

public enum AuthSubcommand
{
    Status,
    Login,
    Logout,
}

public sealed record CliOptions
{
    public CliCommandKind Command { get; init; } = CliCommandKind.Run;

    public string? Prompt { get; init; }

    public string? WorkspaceRoot { get; init; }

    public string? ResumeSessionId { get; init; }

    public bool ContinueLatest { get; init; }

    public string? ModelSpec { get; init; }

    public string? ReasoningLevel { get; init; }

    public PermissionMode? PermissionMode { get; init; }

    public bool PlanEnabled { get; init; }

    public IReadOnlyList<string> Workflows { get; init; } = [];

    public CliOutputFormat OutputFormat { get; init; } = CliOutputFormat.Text;

    public string? ConfigPath { get; init; }

    public string? DataDirectory { get; init; }

    public bool DisableBrowser { get; init; }

    public bool DisableMcp { get; init; }

    public bool NoColor { get; init; }

    public bool ShowReasoning { get; init; }

    public bool Verbose { get; init; }

    public SessionsSubcommand SessionsAction { get; init; } = SessionsSubcommand.List;

    public string? TargetSessionId { get; init; }

    public string? RenameTitle { get; init; }

    public bool AllWorkspaces { get; init; }

    public bool Archived { get; init; }

    public int Limit { get; init; } = 20;

    public bool JsonOutput { get; init; }

    public AuthSubcommand AuthAction { get; init; } = AuthSubcommand.Status;

    public string? HelpTopic { get; init; }
}

public sealed record CliParseResult(CliOptions? Options, string? Error)
{
    public bool IsSuccess => Options is not null && Error is null;

    public static CliParseResult Ok(CliOptions options) => new(options, null);

    public static CliParseResult Fail(string error) => new(null, error);
}
