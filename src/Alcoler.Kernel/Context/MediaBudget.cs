using Alcoler.Contracts.Models;

namespace Alcoler.Kernel.Context;

internal sealed class MediaBudget
{
    public const int MaxDecodedAudioBytes = 64 * 1024 * 1024;
    private const int MaxReadBytes = 48 * 1024 * 1024;
    private long _decodedBytes;
    private long _encodedBytes;
    private long _videoBytes;
    private int _audioClips;

    public bool Reserve(string type, MediaInfo? info)
    {
        var segment = type == VideoReadOutput.MimeType;
        if (!segment && !type.StartsWith("audio/", StringComparison.Ordinal)) return true;
        var bytes = segment ? info?.ByteLength ?? VideoReadOutput.MaxBytes : 0;
        var audio = !segment || info?.HasAudio == true;
        var decoded = audio ? DecodedBytes(info) : 0;
        var encoded = segment ? bytes : MediaFormats.AudioUrlBytes(type, info?.ByteLength ?? 0);
        if (!segment && encoded > MediaFormats.MaxAudioUrlBytes) encoded = 128;
        if ((audio && _audioClips >= 16) || decoded > MaxDecodedAudioBytes - _decodedBytes
            || bytes > MaxReadBytes - _videoBytes || encoded > (384L << 20) - _encodedBytes)
            return false;
        _encodedBytes += encoded;
        if (audio) _audioClips++;
        _decodedBytes += decoded;
        _videoBytes += bytes;
        return true;
    }

    // The API budgets decoded audio, not container bytes. Use mono 24 kHz s16 for estimates.
    private static long DecodedBytes(MediaInfo? info) => info is { DurationSeconds: > 0 } known
        ? (long)Math.Ceiling(Math.Min(known.DurationSeconds, 3600) * 48_000)
        : Math.Max(0, info?.ByteLength ?? 0);

    public static int Tokens(MediaInfo? info, bool segment = false)
    {
        if (info is null) return 0;
        var estimate = info.HasAudio ? info.DurationSeconds * 10 : 0;
        if (segment)
            estimate += Math.Ceiling(info.DurationSeconds * info.SourceFps) * Math.Ceiling(info.Width / 32d) * Math.Ceiling(info.Height / 32d);
        return (int)Math.Clamp(Math.Ceiling(estimate), 0, 2_000_000);
    }

    public static int Tokens(string type, MediaInfo? info) => type == VideoReadOutput.MimeType
        ? Tokens(info, segment: true)
        : type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ? Tokens(info) : 0;

    public static int Tokens(ModelInputMessage message)
    {
        var total = 0;
        foreach (var block in message.Content)
        {
            if (block is InputAudioBlock audio) total += Tokens(audio.MediaInfo);
            if (block is not InputToolResultBlock result) continue;
            if (result.Audio is not null)
                foreach (var clip in result.Audio) total += Tokens(clip.MediaInfo);
            total += Tokens(result.VideoOutput?.MediaInfo, segment: true);
        }
        return total;
    }
}
