using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Storage;
using Alcoler.Contracts.Tools;

namespace Alcoler.Adapters.Storage;

public sealed class WorkspaceToolEnvironment : IToolWorkspace
{
    private readonly IArtifactStore _artifactStore;

    public WorkspaceToolEnvironment(string workspaceRoot, IArtifactStore artifactStore)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(artifactStore);
        Root = Path.GetFullPath(workspaceRoot);
        _artifactStore = artifactStore;
    }

    public string Root { get; }

    public string ResolvePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path must not be empty or whitespace.", nameof(path));
        }

        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            throw new ArgumentException($"Path contains invalid characters: '{path}'.", nameof(path));
        }

        // Paths outside Root are intentionally allowed so tools can inspect sibling repositories
        // and user-requested external files.
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Root, path));
    }

    public ValueTask<ArtifactReference> ImportMediaAsync(
        SessionId sessionId, string fileName, string mimeType, Stream source, CancellationToken cancellationToken) =>
        _artifactStore.ImportMediaAsync(sessionId, fileName, mimeType, source, cancellationToken);

    public ValueTask<bool> ArtifactExistsAsync(string artifactUri, CancellationToken cancellationToken) =>
        _artifactStore.ExistsAsync(artifactUri, cancellationToken);

    public ValueTask<ArtifactReference> SaveArtifactAsync(
        SessionId sessionId,
        string fileName,
        string mimeType,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken) =>
        _artifactStore.SaveAsync(sessionId, fileName, mimeType, data, cancellationToken);
}
