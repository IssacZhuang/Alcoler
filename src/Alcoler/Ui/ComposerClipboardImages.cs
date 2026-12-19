using System.Buffers;
using System.Runtime.InteropServices;
using Alcoler.Contracts.Models;
using Alcoler.Localization;
using Alcoler.ViewModel;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace Alcoler.Ui;

public static class ComposerClipboardImages
{
    private static readonly (string Format, string Mime, string Name)[] ImageFormats =
    [
        ("image/png", "image/png", "Clipboard image.png"),
        ("PNG", "image/png", "Clipboard image.png"),
        ("public.png", "image/png", "Clipboard image.png"),
        ("image/jpeg", "image/jpeg", "Clipboard image.jpg"),
    ];

    internal static async Task WriteAsync(IClipboard clipboard, Bitmap bitmap)
    {
        using var png = new MemoryStream();
        bitmap.Save(png, quality: 100);
        var data = new DataObject();
        var format = OperatingSystem.IsWindows() ? "PNG" : OperatingSystem.IsMacOS() ? "public.png" : "image/png";
        data.Set(format, png.ToArray());
        await clipboard.SetDataObjectAsync(data);
        if (OperatingSystem.IsWindows())
            await clipboard.FlushAsync();
    }

    private static Func<Task<byte[]?>> NativeReader(IClipboard clipboard)
    {
        ArgumentNullException.ThrowIfNull(clipboard);
        return clipboard.GetType().Assembly.GetName().Name == "Avalonia.Win32"
            ? WindowsClipboardImages.ReadAsync
            : () => Task.FromResult<byte[]?>(null);
    }

    public static Task<IReadOnlyList<ComposerImageAttachment>> ReadAsync(IClipboard clipboard) =>
        ReadAsync(clipboard, NativeReader(clipboard));

    internal static async Task<IReadOnlyList<ComposerImageAttachment>> ReadAsync(
        IClipboard clipboard, Func<Task<byte[]?>> readNativeDib) =>
        (await ReadClipboardAsync(clipboard, readNativeDib, MediaFormats.MaxCount, includeMedia: false)).Images;

    internal static Task<ComposerAttachmentBatch> ReadAttachmentsAsync(IClipboard clipboard, int remaining) =>
        ReadClipboardAsync(clipboard, NativeReader(clipboard), remaining, includeMedia: true);

    private static async Task<ComposerAttachmentBatch> ReadClipboardAsync(
        IClipboard clipboard, Func<Task<byte[]?>> readNativeDib, int remaining, bool includeMedia)
    {
        ArgumentNullException.ThrowIfNull(clipboard);
        try
        {
            var formats = await clipboard.GetFormatsAsync();
            // A copied file list can also advertise a single image preview.
            if (formats.Contains(DataFormats.Files) && await clipboard.GetDataAsync(DataFormats.Files) is IEnumerable<IStorageItem> files)
            {
                var batch = await ReadFilesAsync(files, remaining, includeMedia);
                if (batch.Count > 0 || includeMedia && batch.HasUnsupported)
                    return batch;
            }
            foreach (var imageFormat in ImageFormats)
            {
                var format = formats.FirstOrDefault(format => string.Equals(format, imageFormat.Format, StringComparison.OrdinalIgnoreCase));
                if (format is null)
                    continue;
                var data = await clipboard.GetDataAsync(format);
                if (data is null)
                    continue;
                var bytes = await ReadBytesAsync(data);
                return new ComposerAttachmentBatch { Images = { ComposerImageAttachment.FromBytes(bytes, imageFormat.Mime, imageFormat.Name) } };
            }

            foreach (var dibFormat in new[] { "DeviceIndependentBitmapV5", "DeviceIndependentBitmap", "CF_DIBV5", "CF_DIB", "Unknown_Format_17", "Unknown_Format_8" })
            {
                var format = formats.FirstOrDefault(format => string.Equals(format, dibFormat, StringComparison.OrdinalIgnoreCase));
                if (format is not null && await clipboard.GetDataAsync(format) is { } data)
                    return new ComposerAttachmentBatch { Images = { FromDib(await ReadBytesAsync(data)) } };
            }

            var dib = await readNativeDib();
            return dib is null ? new() : new ComposerAttachmentBatch { Images = { FromDib(dib) } };
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or COMException or TimeoutException or NotSupportedException)
        {
            throw new IOException("The clipboard image could not be read.", exception);
        }
    }

    internal static async Task<ComposerAttachmentBatch> ReadFilesAsync(
        IEnumerable<IStorageItem> files, int remaining, bool includeMedia = true)
    {
        var items = files.ToArray();
        var batch = new ComposerAttachmentBatch();
        try
        {
            List<(IStorageFile File, string Mime)> supported = [];
            foreach (var item in items)
            {
                var mime = GetFileMimeType(item.Name) ?? (includeMedia ? MediaFormats.FromFileName(item.Name) : null);
                if (item is not IStorageFile file || mime is null)
                {
                    batch.HasUnsupported = true;
                    continue;
                }
                if (supported.Count >= remaining)
                    throw new InvalidDataException(Loc.Get("composer_attachment_limit"));
                supported.Add((file, mime));
            }
            foreach (var (file, mime) in supported)
            {
                var properties = await file.GetBasicPropertiesAsync();
                var limit = mime.StartsWith("image/", StringComparison.Ordinal)
                    ? ComposerImageAttachment.MaxImageBytes : MediaFormats.MaxBytes(mime);
                if (properties.Size is { } size && (size == 0 || size > (ulong)limit))
                    throw new InvalidDataException(Loc.Get("composer_invalid_size", file.Name, limit / (1024 * 1024)));
                await using var stream = await file.OpenReadAsync();
                await batch.ReadAsync(stream, mime, file.Name);
            }
            return batch;
        }
        catch
        {
            batch.Dispose();
            throw;
        }
        finally
        {
            foreach (var item in items)
                item.Dispose();
        }
    }

    internal static ComposerImageAttachment FromDib(byte[] dib) =>
        ComposerImageAttachment.FromBitmapBytes(WindowsClipboardImages.CreateBitmapFile(dib), "Clipboard image.png");

    internal static string? GetFileMimeType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => null,
    };

    private static async Task<byte[]> ReadBytesAsync(object data)
    {
        switch (data)
        {
            case byte[] bytes:
                ComposerImageAttachment.ValidateSize(bytes.LongLength);
                return bytes;
            case ReadOnlyMemory<byte> memory:
                ComposerImageAttachment.ValidateSize(memory.Length);
                return memory.ToArray();
            case Memory<byte> memory:
                ComposerImageAttachment.ValidateSize(memory.Length);
                return memory.ToArray();
            case Stream stream:
                return await ReadStreamAsync(stream);
            default:
                throw new InvalidDataException("The clipboard image has an unsupported data representation.");
        }
    }

    internal static async Task<byte[]> ReadStreamAsync(Stream stream)
    {
        if (stream.CanSeek)
            ComposerImageAttachment.ValidateSize(stream.Length - stream.Position);
        using var output = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, ComposerImageAttachment.MaxImageBytes - (int)output.Length + 1)));
                if (read == 0)
                    break;
                var size = checked((int)output.Length + read);
                ComposerImageAttachment.ValidateSize(size);
                if (size > output.Capacity)
                    output.Capacity = (int)Math.Min(ComposerImageAttachment.MaxImageBytes, Math.Max(size, (long)output.Capacity * 2));
                output.Write(buffer, 0, read);
            }
            ComposerImageAttachment.ValidateSize(output.Length);
            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

internal sealed class ComposerAttachmentBatch : IDisposable
{
    public List<ComposerImageAttachment> Images { get; } = [];
    public List<ComposerMediaAttachment> Media { get; } = [];
    public int Count => Images.Count + Media.Count;
    public bool HasUnsupported { get; set; }

    public async Task ReadAsync(Stream stream, string mimeType, string? fileName)
    {
        if (MediaFormats.CanonicalMimeType(mimeType) is { } mime)
        {
            var name = string.IsNullOrWhiteSpace(fileName) ? $"attachment.{MediaFormats.Extension(mime)}" : fileName;
            var remaining = MediaFormats.MaxVideoBytes - Media.Sum(item => item.Size);
            if (stream.CanSeek && stream.Length - stream.Position > remaining)
                throw new InvalidDataException(Loc.Get("composer_media_limit"));
            var media = await ComposerMediaAttachment.FromStreamAsync(stream, mime, name);
            if (media.Size > remaining)
            {
                media.Dispose();
                throw new InvalidDataException(Loc.Get("composer_media_limit"));
            }
            Media.Add(media);
            return;
        }
        if (!mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Loc.Get("composer_unsupported_file"));
        var bytes = await ComposerClipboardImages.ReadStreamAsync(stream);
        var imageName = fileName ?? Loc.Get("conversation_image_fallback");
        Images.Add(mimeType.Equals("image/bmp", StringComparison.OrdinalIgnoreCase)
            ? ComposerImageAttachment.FromBitmapBytes(bytes, Path.ChangeExtension(imageName, ".png"))
            : ComposerImageAttachment.FromBytes(bytes, mimeType, imageName));
    }

    public void TransferTo(ComposerViewModel composer)
    {
        composer.AddAttachments(Images, Media);
        Images.Clear();
        Media.Clear();
        if (HasUnsupported)
            composer.InputError = Loc.Get("composer_unsupported_file");
    }

    public void Dispose()
    {
        foreach (var image in Images)
            image.Dispose();
        foreach (var media in Media)
            media.Dispose();
    }
}
