using Alcoler.Contracts.Browser;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Tools;
using Alcoler.Contracts.Workspace;

namespace Alcoler.Browser.Tests;

internal sealed class FakeBrowserController : IBrowserController
{
    public List<(SessionId SessionId, BrowserAction Action)> Executed { get; } = [];

    public Func<BrowserAction, BrowserActionResult>? ResultFactory { get; set; }

    public BrowserSessionStatus? Status { get; set; }

    public bool Disposed { get; private set; }

    public event EventHandler<BrowserStatusChangedEventArgs>? StatusChanged;

    public void RaiseStatusChanged(SessionId sessionId, BrowserSessionStatus status) =>
        StatusChanged?.Invoke(this, new BrowserStatusChangedEventArgs(sessionId, status));

    public Task<BrowserActionResult> ExecuteAsync(SessionId sessionId, BrowserAction action, CancellationToken cancellationToken)
    {
        Executed.Add((sessionId, action));
        return Task.FromResult(ResultFactory?.Invoke(action) ?? new BrowserActionResult(Ok: true));
    }

    public BrowserSessionStatus? GetStatus(SessionId sessionId) => Status;

    public void Dispose() => Disposed = true;
}

internal sealed class FakeToolWorkspace : IToolWorkspace
{
    public string Root => @"C:\fake-workspace";

    public List<(SessionId SessionId, string FileName, string MimeType, byte[] Data)> SavedArtifacts { get; } = [];

    public CancellationToken LastSaveCancellationToken { get; private set; }

    public int ImportCount { get; private set; }
    public MediaInfo? ImportInfo { get; set; }
    public Exception? ImportError { get; set; }

    public string ResolvePath(string path) => Path.Combine(Root, path);

    public async ValueTask<ArtifactReference> ImportMediaAsync(SessionId sessionId, string fileName,
        string mimeType, Stream source, CancellationToken cancellationToken)
    {
        ImportCount++;
        if (ImportError is not null) throw ImportError;
        MediaFormats.ValidateDeclaration(fileName, mimeType);
        var bytes = new byte[source.Length];
        await source.ReadExactlyAsync(bytes, cancellationToken);
        var artifact = await SaveArtifactAsync(sessionId, fileName, mimeType, bytes, cancellationToken);
        return artifact with { MediaInfo = ImportInfo };
    }

    public ValueTask<ArtifactReference> SaveArtifactAsync(
        SessionId sessionId, string fileName, string mimeType,
        ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastSaveCancellationToken = cancellationToken;
        SavedArtifacts.Add((sessionId, fileName, mimeType, data.ToArray()));
        return ValueTask.FromResult(new ArtifactReference(Path.Combine(Root, fileName), mimeType, fileName));
    }
}
