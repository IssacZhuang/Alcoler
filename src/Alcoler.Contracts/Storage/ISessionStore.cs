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

    ValueTask UpsertSessionAsync(SessionRecord record, CancellationToken cancellationToken);

    ValueTask<bool> TryUpdateSessionTitleAsync(SessionId sessionId, string title, SessionTitleSource source, CancellationToken cancellationToken);

    ValueTask<SessionRecord?> GetSessionAsync(SessionId sessionId, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<SessionSummary>> ListSessionsAsync(string? workspaceRoot, int limit, CancellationToken cancellationToken);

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

    ValueTask DeleteSessionAsync(SessionId sessionId, CancellationToken cancellationToken);

    ValueTask AppendMessagesAsync(SessionId sessionId, IReadOnlyList<ConversationMessage> messages, long startingSequence, CancellationToken cancellationToken);

    ValueTask ReplaceMessagesAsync(SessionId sessionId, IReadOnlyList<ConversationMessage> messages, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<StoredMessage>> LoadMessagesAsync(SessionId sessionId, CancellationToken cancellationToken);

    ValueTask AppendDurableEventsAsync(IReadOnlyList<SequencedEvent> events, CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<SequencedEvent>> LoadDurableEventsAsync(SessionId sessionId, CancellationToken cancellationToken);

    ValueTask<long> GetNextMessageSequenceAsync(SessionId sessionId, CancellationToken cancellationToken);
}

public interface IArtifactStore
{
    ValueTask<Tools.ArtifactReference> SaveAsync(
        SessionId sessionId,
        string fileName,
        string mimeType,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken);

    ValueTask<ArtifactReference> ImportMediaAsync(
        SessionId sessionId,
        string fileName,
        string mimeType,
        Stream source,
        CancellationToken cancellationToken) =>
        ImportBufferedAsync(SaveAsync, sessionId, fileName, mimeType, source, cancellationToken);

    internal static async ValueTask<ArtifactReference> ImportBufferedAsync(
        Func<SessionId, string, string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<ArtifactReference>> save,
        SessionId sessionId, string fileName, string mimeType, Stream source, CancellationToken cancellationToken)
    {
        var type = MediaFormats.ValidateDeclaration(fileName, mimeType);
        using var buffer = new MemoryStream();
        await MediaFormats.CopyBoundedAsync(source, buffer, type, cancellationToken).ConfigureAwait(false);
        var bytes = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        var artifact = await save(sessionId, fileName, type, bytes, cancellationToken).ConfigureAwait(false);
        var info = artifact.MediaInfo ?? (type.StartsWith("audio/", StringComparison.Ordinal) ? new MediaInfo(0, 0, 0, 0, true) : null);
        return info is null ? artifact : artifact with { MediaInfo = info with { ByteLength = bytes.Length } };
    }

    // The returned URI must belong to a new artifact, safe to delete on fork rollback.
    ValueTask<string> CopyMediaAsync(
        SessionId sourceSessionId, SessionId destinationSessionId, string artifactUri, string mimeType,
        CancellationToken cancellationToken) =>
        ValueTask.FromException<string>(new NotSupportedException("This artifact store does not support copying session media."));

    ValueTask<ReadOnlyMemory<byte>?> TryLoadAsync(string artifactUri, CancellationToken cancellationToken);

    async ValueTask<Stream?> OpenReadAsync(string artifactUri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var data = await TryLoadAsync(artifactUri, cancellationToken).ConfigureAwait(false);
        if (data is not { } bytes)
            return null;
        return System.Runtime.InteropServices.MemoryMarshal.TryGetArray(bytes, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(bytes.ToArray(), writable: false);
    }

    ValueTask DeleteAsync(string artifactUri, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    // Stores with metadata access should override this to avoid reading payload bytes.
    async ValueTask<bool> ExistsAsync(string artifactUri, CancellationToken cancellationToken) =>
        await TryLoadAsync(artifactUri, cancellationToken).ConfigureAwait(false) is not null;

    ValueTask DeleteSessionArtifactsAsync(SessionId sessionId, CancellationToken cancellationToken) =>
        ValueTask.FromException(new NotSupportedException("This artifact store does not support deleting session artifacts."));
}
