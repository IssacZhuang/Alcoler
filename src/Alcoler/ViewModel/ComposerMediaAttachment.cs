using Alcoler.Contracts.Models;
using Alcoler.Localization;

namespace Alcoler.ViewModel;

public sealed class ComposerMediaAttachment : IDisposable
{
    private readonly FileStream _payload;

    private ComposerMediaAttachment(FileStream payload, string mimeType, string name)
    {
        _payload = payload;
        MimeType = mimeType;
        Name = name;
        Size = payload.Length;
    }

    public string Name { get; }
    public string MimeType { get; }
    public long Size { get; }
    public bool IsAudio => MimeType.StartsWith("audio/", StringComparison.Ordinal);
    public string OpenLabel => Loc.Get("media_open", Name);
    public string Description => $"{Loc.Get(IsAudio ? "models_audio" : "models_video")} · " +
        (Size >= 1024 * 1024 ? $"{Size / (1024d * 1024):0.#} MiB" : $"{Math.Ceiling(Size / 1024d)} KiB");
    internal string PayloadPath => _payload.Name;

    public static async Task<ComposerMediaAttachment> FromStreamAsync(Stream stream, string mimeType, string name)
    {
        var mime = MediaFormats.ValidateDeclaration(name, mimeType);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.Read,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var payload = new FileStream(Path.Combine(Path.GetTempPath(), $"alcoler-{Guid.NewGuid():N}.media"), options);
        try
        {
            await MediaFormats.CopyBoundedAsync(stream, payload, mime, CancellationToken.None).ConfigureAwait(false);
            await payload.FlushAsync().ConfigureAwait(false);
            return new ComposerMediaAttachment(payload, mime, name);
        }
        catch
        {
            await payload.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal InputMediaAttachment Snapshot()
    {
        ObjectDisposedException.ThrowIf(!_payload.CanRead, this);
        return new InputMediaAttachment(Name, MimeType) { OpenRead = OpenRead };
    }

    internal Stream OpenRead()
    {
        ObjectDisposedException.ThrowIf(!_payload.CanRead, this);
        // Windows requires readers of a DeleteOnClose file to share deletion.
        return new FileStream(PayloadPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public void Dispose() => _payload.Dispose();
}
