using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Sessions;
using Alcoler.Contracts.Tools;

namespace Alcoler.Contracts.Storage;

public sealed record SessionBranch(
    MessageId CutAfterMessageId,
    IReadOnlyList<MessageId> KeptMessageIds,
    long? CutEventSequence = null);

public sealed record SessionRecord(
    SessionId Id,
    string WorkspaceRoot,
    string Title,
    PermissionMode PermissionMode,
    ModelSelection? ModelSelection,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    SessionBranch? Branch = null,
    bool IsArchived = false,
    SessionId? ParentSessionId = null,
    SessionTitleSource TitleSource = SessionTitleSource.Custom,
    ShellEnvironment? Shell = null,
    SessionId? ForkedFromSessionId = null,
    MessageId? ForkedFromMessageId = null,
    IReadOnlyList<string>? ActiveWorkflows = null,
    bool PlanEnabled = false);

public sealed record StoredMessage(long Sequence, ConversationMessage Message);

public sealed record ArchivedSessionDeletion(int ArchivedTaskCount, IReadOnlyList<SessionId> DeletedSessionIds);

public interface ISessionStore
{
    ValueTask InitializeAsync(CancellationToken cancellationToken);

    // Shared stores must reject other owners until the resident runtime releases the lease.
    IDisposable? AcquireSessionLease(SessionId sessionId) => null;

    ValueTask UpsertSessionAsync(SessionRecord record, CancellationToken cancellationToken);

    ValueTask<bool> TryUpdateSessionTitleAsync(SessionId sessionId, string title, SessionTitleSource source, CancellationToken cancellationToken);

    ValueTask<SessionRecord?> GetSessionAsync(SessionId sessionId, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<SessionSummary>> ListSessionsAsync(string? workspaceRoot, int limit, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<SessionSummary>> FindSessionsByPrefixAsync(
        string prefix, bool includeArchived, CancellationToken cancellationToken) =>
        SessionLookup.ByPrefixAsync(ListSessionsAsync, prefix, includeArchived, cancellationToken);

    ValueTask<IReadOnlyList<SessionSummary>> ListSessionsAsync(
        string? workspaceRoot,
        int limit,
        SessionListKind kind,
        CancellationToken cancellationToken) =>
        kind == SessionListKind.Active
            ? ListSessionsAsync(workspaceRoot, limit, cancellationToken)
            : ValueTask.FromException<IReadOnlyList<SessionSummary>>(
                new NotSupportedException("This session store does not support archived session listings."));

    ValueTask SetSessionArchivedAsync(SessionId sessionId, bool archived, CancellationToken cancellationToken) =>
        ValueTask.FromException(new NotSupportedException("This session store does not support archiving sessions."));

    ValueTask<int> ArchiveSessionsUpdatedBeforeAsync(
        DateTimeOffset cutoff,
        IReadOnlyCollection<SessionId> excludedSessionIds,
        CancellationToken cancellationToken) =>
        ValueTask.FromException<int>(new NotSupportedException("This session store does not support automatic session archiving."));

    ValueTask<int> CountArchivedSessionsAsync(CancellationToken cancellationToken) =>
        ValueTask.FromException<int>(new NotSupportedException("This session store does not support counting archived sessions."));

    ValueTask<ArchivedSessionDeletion> DeleteArchivedSessionsAsync(CancellationToken cancellationToken) =>
        ValueTask.FromException<ArchivedSessionDeletion>(new NotSupportedException("This session store does not support deleting archived sessions."));

    ValueTask<ArchivedSessionDeletion> DeleteArchivedSessionsAsync(string? workspaceRoot, CancellationToken cancellationToken) =>
        workspaceRoot is null
            ? DeleteArchivedSessionsAsync(cancellationToken)
            : ValueTask.FromException<ArchivedSessionDeletion>(new NotSupportedException("This store does not support workspace-scoped deletion."));

    ValueTask DeleteSessionAsync(SessionId sessionId, CancellationToken cancellationToken);

    ValueTask AppendMessagesAsync(SessionId sessionId, IReadOnlyList<ConversationMessage> messages, long startingSequence, CancellationToken cancellationToken);

    ValueTask ReplaceMessagesAsync(SessionId sessionId, IReadOnlyList<ConversationMessage> messages, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<StoredMessage>> LoadMessagesAsync(SessionId sessionId, CancellationToken cancellationToken);

    ValueTask AppendDurableEventsAsync(IReadOnlyList<SequencedEvent> events, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<SequencedEvent>> LoadDurableEventsAsync(SessionId sessionId, CancellationToken cancellationToken);

    ValueTask<long> GetNextMessageSequenceAsync(SessionId sessionId, CancellationToken cancellationToken);
}

internal static class SessionLookup
{
    internal static async ValueTask<IReadOnlyList<SessionSummary>> ByPrefixAsync(
        Func<string?, int, SessionListKind, CancellationToken, ValueTask<IReadOnlyList<SessionSummary>>> list,
        string prefix, bool includeArchived, CancellationToken ct)
    {
        var candidates = await list(null, int.MaxValue, SessionListKind.Active, ct).ConfigureAwait(false);
        IReadOnlyList<SessionSummary> archived = [];
        if (includeArchived)
        {
            try
            {
                archived = await list(null, int.MaxValue, SessionListKind.Archived, ct).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            {
            }
        }
        return candidates.Concat(archived)
            .Where(s => s.Id.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.Id.Value, StringComparer.OrdinalIgnoreCase)
            .Take(6).ToArray();
    }
}

public interface IArtifactStore
{
    ValueTask<Tools.ArtifactReference> SaveAsync(
        SessionId sessionId,
        string fileName,
        string mimeType,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken);

    ValueTask<ReadOnlyMemory<byte>?> TryLoadAsync(string artifactUri, CancellationToken cancellationToken);

    // Stores with metadata access should override this to avoid reading payload bytes.
    async ValueTask<bool> ExistsAsync(string artifactUri, CancellationToken cancellationToken) =>
        await TryLoadAsync(artifactUri, cancellationToken).ConfigureAwait(false) is not null;

    ValueTask DeleteSessionArtifactsAsync(SessionId sessionId, CancellationToken cancellationToken) =>
        ValueTask.FromException(new NotSupportedException("This artifact store does not support deleting session artifacts."));
}
