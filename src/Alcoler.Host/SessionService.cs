using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;

namespace Alcoler;

public static class SessionService
{
    public static string NormalizeWorkspaceRoot(string? path, string basePath) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(string.IsNullOrWhiteSpace(path) ? "." : path, basePath));

    public static ValueTask<IReadOnlyList<SessionSummary>> ListAsync(
        IAgentRuntime runtime, string? workspaceRoot, int limit, SessionListKind kind, CancellationToken ct)
    {
        var root = workspaceRoot is null ? null : NormalizeWorkspaceRoot(workspaceRoot, Directory.GetCurrentDirectory());
        return runtime.ListSessionsAsync(root, limit, kind, ct);
    }

    public static async Task<SessionSummary?> FindAsync(
        IAgentRuntime runtime,
        string workspaceRoot,
        string? resumeIdOrPrefix,
        bool continueLatest,
        CancellationToken ct)
    {
        if (resumeIdOrPrefix is not null)
            return await ResolveSessionSummaryAsync(runtime, resumeIdOrPrefix, includeArchived: true, ct).ConfigureAwait(false);
        if (!continueLatest)
            return null;
        var sessions = await ListAsync(runtime, workspaceRoot, 1, SessionListKind.Active, ct).ConfigureAwait(false);
        return sessions.FirstOrDefault();
    }

    public static ValueTask<SessionHandle> OpenAsync(
        IAgentRuntime runtime, SessionSummary? summary, SessionOptions options, CancellationToken ct)
    {
        if (summary is null)
        {
            var root = NormalizeWorkspaceRoot(options.WorkspaceRoot, Directory.GetCurrentDirectory());
            return runtime.CreateSessionAsync(options with { WorkspaceRoot = root }, ct);
        }

        var modelOverride = options.ModelSelection == summary.ModelSelection ? null : options.ModelSelection;
        return runtime.ResumeSessionAsync(summary.Id, modelOverride, ct);
    }

    public static async Task<SessionSummary> ResolveSessionSummaryAsync(
        IAgentRuntime runtime,
        string idOrPrefix,
        bool includeArchived,
        CancellationToken ct)
    {
        var prefix = idOrPrefix.Trim();
        if (prefix.Length == 0)
            throw new InvalidOperationException("Session ID cannot be empty.");

        var matches = await runtime.FindSessionsByPrefixAsync(prefix, includeArchived, ct).ConfigureAwait(false);
        if (matches.Count == 0)
            throw new InvalidOperationException($"Session '{prefix}' was not found.");
        if (matches.Count == 1)
            return matches[0];
        var exact = matches.FirstOrDefault(s => string.Equals(s.Id.Value, prefix, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;

        var ids = string.Join(", ", matches.Take(5).Select(s => ShortId(s.Id, matches)));
        throw new InvalidOperationException($"Session prefix '{prefix}' is ambiguous ({ids}). Provide a longer prefix.");
    }

    public static string ShortId(SessionId id, IReadOnlyList<SessionSummary>? candidates = null)
    {
        var value = id.Value;
        var length = value.StartsWith("sess_", StringComparison.OrdinalIgnoreCase) ? 13 : 8;
        if (value.Length <= length)
            return value;
        var prefix = value[..length];
        if (candidates is not null && candidates.Any(s =>
            s.Id != id && s.Id.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return value;
        return prefix;
    }
}
