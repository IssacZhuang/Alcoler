using System.Buffers.Binary;
using Alcoler.Adapters.Media;
using Alcoler.Contracts.Models;

namespace Alcoler.Adapters.Storage;

internal static class MediaFile
{
    public static async ValueTask<(string MimeType, MediaInfo Info)> InspectAsync(
        string path, string mimeType, CancellationToken cancellationToken, bool forAudioSlice = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var file = File.OpenRead(path);
        var length = file.Length;
        var info = InspectHeader(file, mimeType, cancellationToken);
        if (info is null && MediaDecoder.IsAvailable)
            info = await MediaDecoder.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            if (!mimeType.StartsWith("audio/", StringComparison.Ordinal))
                throw new InvalidDataException("Reading video requires an available media decoder.");
            info = new MediaInfo(0, 0, 0, 0, true);
        }
        if (!double.IsFinite(info.DurationSeconds) || info.DurationSeconds < 0
            || !double.IsFinite(info.SourceFps) || info.SourceFps < 0)
            throw InvalidMedia();

        // The .webm extension is shared by audio-only and video recordings.
        if (mimeType == "video/webm" && info is { Width: 0, Height: 0, HasAudio: true })
            mimeType = "audio/webm";
        if (mimeType.StartsWith("audio/", StringComparison.Ordinal))
        {
            if (info is not { Width: 0, Height: 0, HasAudio: true })
                throw new InvalidDataException("The file is not audio-only media.");
            if (!forAudioSlice && info.DurationSeconds > MediaFormats.MaxAudioSeconds)
                throw new InvalidDataException("Audio exceeds 20 minutes. Use start_seconds and end_seconds to read a shorter segment.");
            if (!forAudioSlice && length > MediaFormats.MaxAudioBytes)
                throw new InvalidDataException("Audio exceeds the 100 MB limit.");
        }
        else if (info.Width <= 0 || info.Height <= 0)
            throw new InvalidDataException("The file has no video track.");
        return (mimeType, info with { ByteLength = length });
    }

    private static MediaInfo? InspectHeader(FileStream file, string mimeType, CancellationToken cancellationToken)
    {
        Span<byte> buffer = stackalloc byte[4096];
        var header = buffer[..file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)];
        if (header.Length < 12)
            throw InvalidMedia();
        if (mimeType == "audio/wav")
            return InspectWave(file, header, cancellationToken);
        ReadOnlySpan<byte> ebml = [0x1a, 0x45, 0xdf, 0xa3];
        var valid = mimeType switch
        {
            "audio/mpeg" => IsMp3(file, header),
            "audio/ogg" => IsOggAudio(header, file.Length),
            "audio/mp4" or "video/mp4" or "video/quicktime" => IsMp4(file, header, mimeType, cancellationToken),
            "audio/webm" or "video/webm" or "video/x-matroska" =>
                header.StartsWith(ebml)
                && header[..Math.Min(header.Length, 128)].IndexOf(mimeType == "video/x-matroska" ? "matroska"u8 : "webm"u8) >= 0,
            "video/x-msvideo" => header.StartsWith("RIFF"u8) && header[8..].StartsWith("AVI "u8),
            _ => false,
        };
        if (!valid)
            throw InvalidMedia();
        if (mimeType is "audio/webm" or "video/webm" && !MediaDecoder.IsAvailable)
        {
            ReadOnlySpan<byte> clusterId = [0x1f, 0x43, 0xb6, 0x75];
            ReadOnlySpan<byte> audioTrack = [0x83, 0x81, 0x02];
            ReadOnlySpan<byte> videoTrack = [0x83, 0x81, 0x01];
            var cluster = header.IndexOf(clusterId);
            if (cluster <= 0 || cluster + 12 > file.Length)
                throw new InvalidDataException("Identifying this WebM file requires a media decoder.");
            var tracks = header[..cluster];
            if (tracks.IndexOf(audioTrack) >= 0 && tracks.IndexOf(videoTrack) < 0 && tracks.IndexOf("V_"u8) < 0
                && (tracks.IndexOf("A_OPUS"u8) >= 0 || tracks.IndexOf("A_VORBIS"u8) >= 0))
                return new MediaInfo(0, 0, 0, 0, true);
            throw new InvalidDataException("Reading WebM video requires an available media decoder.");
        }
        return null;
    }

    private static MediaInfo InspectWave(FileStream file, ReadOnlySpan<byte> header, CancellationToken token)
    {
        if (!header.StartsWith("RIFF"u8) || !header[8..].StartsWith("WAVE"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) + 8L != file.Length)
            throw InvalidMedia();

        uint byteRate = 0, dataLength = 0;
        ushort blockAlign = 0;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> format = stackalloc byte[40];
        file.Position = 12;
        while (file.Position < file.Length)
        {
            token.ThrowIfCancellationRequested();
            if (file.Length - file.Position < 8)
                throw InvalidMedia();
            file.ReadExactly(chunk);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var next = file.Position + size;
            if (next > file.Length)
                throw InvalidMedia();
            if (chunk.StartsWith("fmt "u8))
            {
                if (size < 16 || byteRate != 0)
                    throw InvalidMedia();
                file.ReadExactly(format[..(int)Math.Min(size, format.Length)]);
                var encoding = BinaryPrimitives.ReadUInt16LittleEndian(format);
                var channels = BinaryPrimitives.ReadUInt16LittleEndian(format[2..]);
                var sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(format[4..]);
                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(format[8..]);
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(format[12..]);
                var bits = BinaryPrimitives.ReadUInt16LittleEndian(format[14..]);
                if (encoding == 0xfffe && size >= 40)
                    encoding = BinaryPrimitives.ReadUInt16LittleEndian(format[24..]);
                if (channels == 0 || sampleRate == 0 || encoding is not (1 or 3)
                    || (encoding == 1 ? bits is not (8 or 16 or 24 or 32) : bits is not (32 or 64))
                    || blockAlign != channels * (bits / 8) || byteRate != (long)sampleRate * blockAlign)
                    throw InvalidMedia();
            }
            else if (chunk.StartsWith("data"u8))
            {
                if (dataLength != 0 || blockAlign == 0 || size == 0 || size % blockAlign != 0)
                    throw InvalidMedia();
                dataLength = size;
            }
            file.Position = next + (size & 1);
        }
        if (dataLength == 0)
            throw InvalidMedia();
        return new MediaInfo((double)dataLength / byteRate, 0, 0, 0, true);
    }

    private static bool IsMp3(FileStream file, ReadOnlySpan<byte> header)
    {
        var offset = 0;
        if (header.StartsWith("ID3"u8))
        {
            if (header[3] is < 2 or > 4 || header[6..10].ContainsAnyInRange((byte)128, byte.MaxValue))
                return false;
            offset = 10 + (header[6] << 21) + (header[7] << 14) + (header[8] << 7) + header[9];
            if (header[3] == 4 && (header[5] & 16) != 0)
                offset += 10;
        }
        if (file.Length - offset < 4)
            return false;
        file.Position = offset;
        Span<byte> frame = stackalloc byte[4];
        file.ReadExactly(frame);
        var version = (frame[1] >> 3) & 3;
        var rateIndex = (frame[2] >> 2) & 3;
        var bitrateIndex = frame[2] >> 4;
        if (frame[0] != 0xff || (frame[1] & 0xe6) != 0xe2 || version == 1 || rateIndex == 3 || bitrateIndex is 0 or 15)
            return false;
        ReadOnlySpan<int> bitrates = version == 3
            ? [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320]
            : [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        ReadOnlySpan<int> sampleRates = [44100, 48000, 32000];
        var rate = sampleRates[rateIndex] >> (version == 3 ? 0 : version == 2 ? 1 : 2);
        var size = (version == 3 ? 144000 : 72000) * bitrates[bitrateIndex] / rate + ((frame[2] >> 1) & 1);
        return offset + size <= file.Length;
    }

    private static bool IsOggAudio(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < 28 || !header.StartsWith("OggS"u8) || header[4] != 0 || (header[5] & 2) == 0)
            return false;
        var payload = 27 + header[26];
        if (header.Length < payload || header[26] == 0)
            return false;
        var pageSize = payload;
        foreach (var size in header[27..payload])
            pageSize += size;
        var packet = header[payload..];
        return pageSize < length && (packet.StartsWith("OpusHead"u8) || packet.StartsWith("\u0001vorbis"u8)
            || packet.StartsWith("Speex   "u8) || packet.StartsWith("\u007fFLAC"u8));
    }

    private static bool IsMp4(FileStream file, ReadOnlySpan<byte> header, string type, CancellationToken token)
    {
        if (!header[4..].StartsWith("ftyp"u8) && type != "video/quicktime")
            return false;
        var movie = false;
        var data = false;
        Span<byte> box = stackalloc byte[16];
        file.Position = 0;
        while (file.Position < file.Length)
        {
            token.ThrowIfCancellationRequested();
            var start = file.Position;
            if (file.Length - start < 8)
                return false;
            file.ReadExactly(box[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(box);
            if (size == 1)
            {
                if (file.Length - start < 16)
                    return false;
                file.ReadExactly(box[8..]);
                size = BinaryPrimitives.ReadInt64BigEndian(box[8..]);
            }
            else if (size == 0)
                size = file.Length - start;
            if (size < file.Position - start || size > file.Length - start)
                return false;
            if (size > file.Position - start)
            {
                movie |= box[4..8].SequenceEqual("moov"u8);
                data |= box[4..8].SequenceEqual("mdat"u8);
            }
            file.Position = start + size;
        }
        return movie && data;
    }

    private static InvalidDataException InvalidMedia() =>
        new("The media file is corrupt, incomplete, or does not match its declared format.");
}
