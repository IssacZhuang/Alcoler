using System.Globalization;
using System.Text.Json;
using Alcoler.Cli.Rendering;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;

namespace Alcoler.Cli.Commands;

public static class SessionsCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static async Task<int> ExecuteAsync(
        IAgentRuntime runtime,
        CliOptions options,
        string workspaceRoot,
        TextWriter stdout,
        TextWriter stderr,
        AnsiStyle style,
        CancellationToken ct)
    {
        switch (options.SessionsAction)
        {
            case SessionsSubcommand.List:
                return await ListAsync(runtime, options, workspaceRoot, stdout, style, ct);
            case SessionsSubcommand.Archive:
                return await SetArchivedAsync(runtime, options.TargetSessionId!, archived: true, stdout, ct);
            case SessionsSubcommand.Unarchive:
                return await SetArchivedAsync(runtime, options.TargetSessionId!, archived: false, stdout, ct);
            case SessionsSubcommand.PurgeArchived:
                return await PurgeArchivedAsync(runtime, options.AllWorkspaces ? null : workspaceRoot, stdout, ct);
            case SessionsSubcommand.Rename:
                return await RenameAsync(runtime, options.TargetSessionId!, options.RenameTitle!, stdout, stderr, ct);
            default:
                stderr.WriteLine($"Unsupported sessions action '{options.SessionsAction}'.");
                return CliExitCodes.InvalidArguments;
        }
    }

    private static async Task<int> ListAsync(
        IAgentRuntime runtime,
        CliOptions options,
        string workspaceRoot,
        TextWriter stdout,
        AnsiStyle style,
        CancellationToken ct)
    {
        var filterRoot = options.AllWorkspaces ? null : workspaceRoot;
        var kind = options.Archived ? SessionListKind.Archived : SessionListKind.Active;
        var sessions = await SessionService.ListAsync(runtime, filterRoot, options.Limit, kind, ct);

        if (options.JsonOutput)
        {
            var payload = sessions.Select(s => new
            {
                id = s.Id.Value,
                title = s.Title,
                workspaceRoot = s.WorkspaceRoot,
                permissionMode = s.PermissionMode.ToString().ToLowerInvariant(),
                planEnabled = s.PlanEnabled,
                model = s.ModelSelection is null ? null : ModelResolver.FormatSelection(s.ModelSelection),
                isArchived = s.IsArchived,
                createdAt = s.CreatedAt,
                updatedAt = s.UpdatedAt,
            });
            stdout.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
            return CliExitCodes.Success;
        }

        if (sessions.Count == 0)
        {
            var scope = options.AllWorkspaces ? "any workspace" : workspaceRoot;
            stdout.WriteLine(style.Dim($"No {(options.Archived ? "archived " : "")}sessions found in {scope}."));
            return CliExitCodes.Success;
        }

        foreach (var session in sessions)
        {
            var shortId = SessionService.ShortId(session.Id, sessions);
            var updated = session.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var model = session.ModelSelection is null ? "-" : ModelResolver.FormatSelection(session.ModelSelection);
            var title = string.IsNullOrWhiteSpace(session.Title) ? "(untitled)" : session.Title;
            var suffix = options.AllWorkspaces ? $"  {style.Dim(session.WorkspaceRoot)}" : string.Empty;
            stdout.WriteLine($"{style.Cyan(shortId)}  {style.Dim(updated)}  {style.Bold(title)}  {style.Dim($"[{model}]")}{suffix}");
        }
        return CliExitCodes.Success;
    }

    private static async Task<int> PurgeArchivedAsync(
        IAgentRuntime runtime,
        string? workspaceRoot,
        TextWriter stdout,
        CancellationToken ct)
    {
        var deleted = await runtime.DeleteArchivedSessionsAsync(workspaceRoot, ct);
        stdout.WriteLine($"Deleted {deleted} archived session(s).");
        return CliExitCodes.Success;
    }

    private static async Task<int> SetArchivedAsync(
        IAgentRuntime runtime,
        string idOrPrefix,
        bool archived,
        TextWriter stdout,
        CancellationToken ct)
    {
        var summary = await SessionService.ResolveSessionSummaryAsync(runtime, idOrPrefix, includeArchived: true, ct);
        await runtime.SetSessionArchivedAsync(summary.Id, archived, ct);
        stdout.WriteLine($"{(archived ? "Archived" : "Unarchived")} session {summary.Id.Value} ({summary.Title}).");
        return CliExitCodes.Success;
    }

    private static async Task<int> RenameAsync(
        IAgentRuntime runtime,
        string idOrPrefix,
        string title,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        var trimmed = title.Trim();
        if (trimmed.Length == 0)
        {
            stderr.WriteLine("Session title cannot be empty.");
            return CliExitCodes.InvalidArguments;
        }
        var summary = await SessionService.ResolveSessionSummaryAsync(runtime, idOrPrefix, includeArchived: true, ct);
        await runtime.RenameSessionAsync(summary.Id, trimmed, ct);
        stdout.WriteLine($"Renamed session {summary.Id.Value} to '{trimmed}'.");
        return CliExitCodes.Success;
    }
}
