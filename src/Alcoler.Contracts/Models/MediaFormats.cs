using System.Buffers;

namespace Alcoler.Contracts.Models;

public static class MediaFormats
{
    public const int MaxCount = 8;
    public const int MaxAudioBytes = 100 * 1024 * 1024;
    public const int MaxAudioUrlBytes = 50 * 1024 * 1024;
    public static long AudioUrlBytes(string type, long byteLength) => 13 + type.Length + (byteLength + 2) / 3 * 4;
    public const int MaxVideoBytes = 512 * 1024 * 1024;
    public const int MaxAudioSeconds = 20 * 60;

    public static string? CanonicalMimeType(string? mimeType)
    {
        if (string.IsNullOrWhiteSpace(mimeType) || mimeType.AsSpan().ContainsAny('\r', '\n', '\0'))
            return null;
        var separator = mimeType.IndexOf(';');
        var type = separator < 0 ? mimeType : mimeType[..separator];
        return type.Trim().ToLowerInvariant() switch
        {
            "audio/wav" or "audio/wave" or "audio/x-wav" or "audio/vnd.wave" => "audio/wav",
            "audio/mpeg" or "audio/mp3" or "audio/x-mp3" or "audio/mpeg3" or "audio/x-mpeg" => "audio/mpeg",
            "audio/mp4" or "audio/m4a" or "audio/x-m4a" => "audio/mp4",
            "audio/ogg" or "audio/x-ogg" or "application/ogg" => "audio/ogg",
            "audio/webm" => "audio/webm",
            "video/webm" => "video/webm",
            "video/mp4" or "video/m4v" or "video/x-m4v" => "video/mp4",
            "video/quicktime" or "video/mov" or "video/x-quicktime" => "video/quicktime",
            "video/x-matroska" or "video/matroska" or "video/mkv" or "video/x-mkv" => "video/x-matroska",
            "video/x-msvideo" or "video/avi" or "video/x-avi" or "video/msvideo" => "video/x-msvideo",
            _ => null,
        };
    }

    private static readonly Dictionary<string, string> MimeByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wav"] = "audio/wav",
        ["mp3"] = "audio/mpeg",
        ["m4a"] = "audio/mp4",
        ["ogg"] = "audio/ogg",
        ["webm"] = "video/webm",
        ["mp4"] = "video/mp4",
        ["mov"] = "video/quicktime",
        ["mkv"] = "video/x-matroska",
        ["avi"] = "video/x-msvideo",
        ["m4v"] = "video/mp4",
    };

    public static IReadOnlyList<string> Extensions { get; } = Array.AsReadOnly(MimeByExtension.Keys.ToArray());

    public static string? FromFileName(string fileName) =>
        Path.GetExtension(fileName) is { Length: > 1 } extension ? MimeByExtension.GetValueOrDefault(extension[1..]) : null;

    public static string? Extension(string? mimeType)
    {
        var type = CanonicalMimeType(mimeType);
        if (type == "audio/webm")
            return "webm";
        foreach (var (extension, mime) in MimeByExtension)
            if (mime == type)
                return extension;
        return null;
    }

    public static long MaxBytes(string mimeType) => CanonicalMimeType(mimeType) switch
    {
        null => 0,
        var type when type.StartsWith("audio/", StringComparison.Ordinal) => MaxAudioBytes,
        _ => MaxVideoBytes,
    };

    public static string ValidateDeclaration(string fileName, string mimeType)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 255 || fileName.Any(char.IsControl)
            || fileName.AsSpan().ContainsAny("/\\:<>\"|?*") || Path.GetFileNameWithoutExtension(fileName).Trim(' ', '.').Length == 0
            || IsDeviceName(fileName))
            throw new InvalidDataException("Media requires a safe file name without a directory.");
        var type = CanonicalMimeType(mimeType) ?? throw new InvalidDataException("Unsupported audio or video type.");
        var expected = FromFileName(fileName);
        if (expected != type && !(expected == "video/webm" && type == "audio/webm"))
            throw new InvalidDataException("The media file extension does not match its type.");
        return type;
    }

    private static bool IsDeviceName(string fileName)
    {
        var dot = fileName.IndexOf('.');
        var name = (dot < 0 ? fileName : fileName[..dot]).TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL"
            || name.Length == 4 && name[..3] is "COM" or "LPT" && char.IsAsciiDigit(name[3]);
    }

    public static async ValueTask CopyBoundedAsync(
        Stream source, Stream destination, string mimeType, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var max = MaxBytes(mimeType);
        if (max == 0 || !source.CanRead)
            throw new InvalidDataException("Unsupported or unreadable media.");
        if (source.CanSeek && source.Length - source.Position > max)
            throw TooLarge(max);

        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long total = 0;
            while (true)
            {
                var count = (int)Math.Min(buffer.Length, max - total + 1);
                var read = await source.ReadAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (read == 0)
                    break;
                total += read;
                if (total > max)
                    throw TooLarge(max);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            if (total == 0)
                throw new InvalidDataException("The media file is empty.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        static InvalidDataException TooLarge(long max) => new($"Media exceeds the {max / (1024 * 1024)} MB limit.");
    }
}
