using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Storage;
using Alcoler.Contracts.Tools;

namespace Alcoler.Adapters.Storage;

public sealed class FileArtifactStore : IArtifactStore
{
    public const string UriScheme = "alcoler-artifact";

    private readonly string _root;

    public FileArtifactStore(string artifactsRootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactsRootDirectory);
        _root = Path.GetFullPath(artifactsRootDirectory);
    }

    public async ValueTask<ArtifactReference> SaveAsync(
        SessionId sessionId,
        string fileName,
        string mimeType,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
    {
        var session = ValidateSegment(sessionId.Value, nameof(sessionId));
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(mimeType);

        Span<char> guidChars = stackalloc char[32];
        Guid.NewGuid().TryFormat(guidChars, out _, "N");
        var segment = mimeType == VideoReadOutput.MimeType;
        if (segment && data.Length is 0 or > VideoReadOutput.MaxBytes)
            throw new InvalidDataException("Invalid video segment size.");
        var storedName = segment ? $"{new string(guidChars)}.video-segment" : $"{new string(guidChars[..8])}-{SanitizeFileName(fileName)}";
        var directory = Path.Combine(_root, session);
        if (Directory.CreateDirectory(directory).LinkTarget is not null)
            throw new InvalidDataException("Invalid artifact storage directory.");
        await File.WriteAllBytesAsync(Path.Combine(directory, storedName), data, cancellationToken)
            .ConfigureAwait(false);
        if (segment) TrimVideoSegments(directory, storedName, data.Length);
        return new ArtifactReference($"{UriScheme}://{session}/{storedName}", mimeType, fileName);
    }

    private static void TrimVideoSegments(string directory, string current, int bytes)
    {
        const int maxSegments = 32;
        const long maxBytes = 128L << 20;
        var count = 1;
        long total = bytes;
        try
        {
            // Ordinary artifacts have a short GUID prefix and a user-controlled suffix.
            var clips = new DirectoryInfo(directory).EnumerateFiles("*.video-segment")
                .Where(file => file.Name != current && Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _)
                    && file.LinkTarget is null)
                .OrderByDescending(file => file.LastWriteTimeUtc);
            foreach (var clip in clips)
            {
                if (++count <= maxSegments && (total += clip.Length) <= maxBytes) continue;
                try { clip.Delete(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async ValueTask<ArtifactReference> ImportMediaAsync(
        SessionId sessionId, string fileName, string mimeType, Stream source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var type = MediaFormats.ValidateDeclaration(fileName, mimeType);
        var session = sessionId.Value;
        if (string.IsNullOrWhiteSpace(session) || !IsSafeSegment(session))
            throw new InvalidDataException("Invalid media session identifier.");

        var directory = Path.Combine(_root, session);
        var storedName = $"{Guid.NewGuid():N}{Path.GetExtension(fileName).ToLowerInvariant()}";
        var pending = Path.Combine(directory, ".pending-" + storedName);
        var staged = false;
        try
        {
            if (Directory.CreateDirectory(directory).LinkTarget is not null)
                throw new InvalidDataException("Invalid media storage directory.");
            await using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                staged = true;
                await MediaFormats.CopyBoundedAsync(source, output, type, cancellationToken).ConfigureAwait(false);
            }
            var (mime, info) = await MediaFile.InspectAsync(pending, type, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pending, Path.Combine(directory, storedName));
            staged = false;
            return new ArtifactReference($"{UriScheme}://{session}/{storedName}", mime, fileName, info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("Unable to read or store the media file.");
        }
        finally
        {
            if (staged)
            {
                try { File.Delete(pending); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public async ValueTask<string> CopyMediaAsync(
        SessionId sourceSessionId, SessionId destinationSessionId, string artifactUri, string mimeType,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryParseArtifactUri(artifactUri, out var owner, out var storedName) || owner != sourceSessionId.Value)
            throw new InvalidDataException("The media artifact does not belong to the source session.");
        await using var source = await OpenReadAsync(artifactUri, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The source media artifact is missing.");
        var remaining = source.Length;
        var limit = mimeType == VideoReadOutput.MimeType ? VideoReadOutput.MaxBytes : MediaFormats.MaxBytes(mimeType);
        if (remaining <= 0 || remaining > limit)
            throw new InvalidDataException("Invalid media artifact size.");

        var session = ValidateSegment(destinationSessionId.Value, nameof(destinationSessionId));
        var directory = Path.Combine(_root, session);
        if (Directory.CreateDirectory(directory).LinkTarget is not null)
            throw new InvalidDataException("Invalid media storage directory.");
        var path = Path.Combine(directory, storedName);
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            await using (output)
            {
                var buffer = new byte[Math.Min(remaining, 64 * 1024)];
                while (remaining > 0)
                {
                    var chunk = buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length));
                    await source.ReadExactlyAsync(chunk, cancellationToken).ConfigureAwait(false);
                    await output.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                    remaining -= chunk.Length;
                }
            }
            return $"{UriScheme}://{session}/{storedName}";
        }
        catch
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public ValueTask<Stream?> OpenReadAsync(string artifactUri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryResolveArtifactPath(artifactUri, out var path) || !File.Exists(path))
            return ValueTask.FromResult<Stream?>(null);
        try
        {
            return ValueTask.FromResult<Stream?>(new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ValueTask.FromResult<Stream?>(null);
        }
    }

    public ValueTask DeleteAsync(string artifactUri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TryResolveArtifactPath(artifactUri, out var path) && File.Exists(path))
            File.Delete(path);
        return ValueTask.CompletedTask;
    }

    public async ValueTask<ReadOnlyMemory<byte>?> TryLoadAsync(
        string artifactUri,
        CancellationToken cancellationToken)
    {
        if (!TryResolveArtifactPath(artifactUri, out var filePath) || !File.Exists(filePath))
        {
            return null;
        }

        return await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<bool> ExistsAsync(string artifactUri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(TryResolveArtifactPath(artifactUri, out var filePath) && File.Exists(filePath));
    }

    private bool TryResolveArtifactPath(string artifactUri, out string filePath)
    {
        filePath = string.Empty;
        if (!TryParseArtifactUri(artifactUri, out var session, out var fileName))
            return false;
        if (fileName.StartsWith(".pending-", StringComparison.OrdinalIgnoreCase))
            return false;
        var directory = Path.Combine(_root, session);
        filePath = Path.GetFullPath(Path.Combine(directory, fileName));
        return PathGuard.IsUnderRoot(filePath, _root)
            && new DirectoryInfo(directory).LinkTarget is null && new FileInfo(filePath).LinkTarget is null;
    }

    public ValueTask DeleteSessionArtifactsAsync(SessionId sessionId, CancellationToken cancellationToken)
    {
        var session = ValidateSegment(sessionId.Value, nameof(sessionId));
        var directory = Path.GetFullPath(Path.Combine(_root, session));
        if (!PathGuard.IsUnderRoot(directory, _root) || !Directory.Exists(directory))
        {
            return ValueTask.CompletedTask;
        }

        cancellationToken.ThrowIfCancellationRequested();
        Directory.Delete(directory, recursive: true);
        return ValueTask.CompletedTask;
    }

    // "scheme://host/path" parsing would swallow the session id into the authority, so the reference format is parsed textually.
    private static bool TryParseArtifactUri(string artifactUri, out string session, out string fileName)
    {
        session = string.Empty;
        fileName = string.Empty;
        if (string.IsNullOrWhiteSpace(artifactUri))
        {
            return false;
        }

        var prefix = UriScheme + "://";
        if (!artifactUri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var remainder = artifactUri[prefix.Length..];
        var separator = remainder.IndexOf('/');
        if (separator <= 0 || separator == remainder.Length - 1)
        {
            return false;
        }

        session = remainder[..separator];
        fileName = remainder[(separator + 1)..];
        return IsSafeSegment(session) && IsSafeSegment(fileName);
    }

    private static string ValidateSegment(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) || !IsSafeSegment(value))
        {
            throw new ArgumentException("Value must be a single safe path segment.", paramName);
        }

        return value;
    }

    // Path.GetInvalidFileNameChars() allocates a fresh array per call.
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private static bool IsSafeSegment(string segment) =>
        segment is not ("." or "..") && segment.IndexOfAny(['/', '\\']) < 0
        && segment.IndexOfAny(InvalidFileNameChars) < 0;

    private static string SanitizeFileName(string fileName)
    {
        var sanitized = new char[fileName.Length];
        for (var index = 0; index < fileName.Length; index++)
            sanitized[index] = Array.IndexOf(InvalidFileNameChars, fileName[index]) >= 0 ? '_' : fileName[index];
        var length = sanitized.Length;
        while (length > 0 && sanitized[length - 1] is ' ' or '.')
            length--;
        return length > 0 ? new string(sanitized, 0, length) : "artifact";
    }
}
