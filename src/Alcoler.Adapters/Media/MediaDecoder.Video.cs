using System.Globalization;
using System.Text.Json;
using Alcoler.Contracts.Models;

namespace Alcoler.Adapters.Media;

public static partial class MediaDecoder
{
    private const int MaxFrames = 16_384;

    private readonly record struct FramePlan(double Fps, int X, int Y, int CropWidth, int CropHeight, int Width, int Height)
    {
        public static FramePlan Create(JsonElement options, MediaInfo info, double start, double end)
        {
            var fps = RequiredNumber(options, "fps");
            if (fps is <= 0 or > 240)
                throw new InvalidDataException("Specify a positive sampling rate of at most 240 frames per second.");
            var crop = Field(options, "crop");
            var size = Field(options, "size");
            var x = Present(crop) ? Integer(crop, "x") : 0;
            var y = Present(crop) ? Integer(crop, "y") : 0;
            var w = Present(crop) ? Integer(crop, "width") : info.Width;
            var h = Present(crop) ? Integer(crop, "height") : info.Height;
            if (x < 0 || y < 0 || w <= 0 || h <= 0 || w > info.Width - x || h > info.Height - y)
                throw new InvalidDataException("Choose a crop inside the display dimensions.");
            var width = Present(size) ? Integer(size, "width") : w;
            var height = Present(size) ? Integer(size, "height") : h;
            var frames = Math.Ceiling((end - start) * fps);
            if (width is <= 0 or > 8192 || height is <= 0 or > 8192 || width * height > 4096 * 2160
                || frames > MaxFrames || width * height * frames > 1_000_000_000)
                throw new InvalidDataException(TooLarge);
            return new FramePlan(fps, x, y, w, h, width, height);
        }

        public string Filter(JsonElement video, double start, double end)
        {
            // Use real PTS, not the fps filter's synthetic timestamps and duplicated frames.
            var begin = Number(start);
            var rate = Number(Fps);
            var filter = $"trim=end={Number(end + 1)},select='gte(t,{begin})*lt(t,{Number(end)})*"
                + $"(isnan(prev_selected_t)+gt(floor((t-{begin}+TB/2)*{rate}),floor((prev_selected_t-{begin}+TB/2)*{rate})))'";
            // FFmpeg autorotates before filters. Normalize non-square pixels to display coordinates.
            if (Ratio(Field(video, "sample_aspect_ratio"), ':') is > 0 and not 1)
            {
                var display = DisplaySize(video);
                filter += FormattableString.Invariant($",scale={display.Width}:{display.Height},setsar=1");
            }
            filter += FormattableString.Invariant($",crop={CropWidth}:{CropHeight}:{X}:{Y}:exact=1");
            if (Width != CropWidth || Height != CropHeight)
                filter += FormattableString.Invariant($",scale={Width}:{Height}:flags=lanczos");
            return filter + ",setsar=1";
        }
    }

    private static async Task WriteFramesAsync(string path, JsonElement video, FramePlan plan, double start, double end,
        Utf8JsonWriter writer, int budget, CancellationToken token)
    {
        using var images = new MemoryStream();
        // Both muxers see the same encoded packets. framecrc supplies exact PTS and JPEG boundaries on fd 2.
        var index = await RunAsync("ffmpeg", path,
            ["-map", "0:" + Integer(video, "index"), "-an", "-sn", "-dn", "-map_metadata", "-1", "-vf", plan.Filter(video, start, end),
                "-frames:v", Number(MaxFrames + 1), "-fps_mode", "passthrough", "-enc_time_base", "-1", "-threads:v", "1",
                "-c:v", "mjpeg", "-q:v", "4", "-f", "tee", "[f=image2pipe]pipe:1|[f=framecrc]pipe:2"],
            images, budget / 4 * 3, token, Math.Max(0, start - 2), video: true).ConfigureAwait(false);

        var bytes = images.GetBuffer().AsSpan(0, (int)images.Length);
        var previous = -1d;
        int numerator = 0, denominator = 0, count = 0;
        Span<Range> fields = stackalloc Range[6];
        writer.WriteStartArray("frames");
        foreach (var line in index.AsSpan().EnumerateLines())
        {
            token.ThrowIfCancellationRequested();
            if (line.StartsWith("#tb 0: "))
            {
                var scale = line[7..];
                var slash = scale.IndexOf('/');
                if (slash <= 0 || !int.TryParse(scale[..slash], out numerator) || !int.TryParse(scale[(slash + 1)..], out denominator)
                    || numerator <= 0 || denominator <= 0)
                    throw new InvalidDataException(DecodeFailed);
                continue;
            }
            if (line.IsEmpty || line[0] == '#')
                continue;
            if (denominator == 0 || line.Split(fields, ',') < 5
                || !long.TryParse(line[fields[2]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pts)
                || !int.TryParse(line[fields[4]], out var length) || length < 4 || length > bytes.Length)
                throw new InvalidDataException(DecodeFailed);
            var jpeg = bytes[..length];
            bytes = bytes[length..];
            if (jpeg[0] != 0xff || jpeg[1] != 0xd8 || jpeg[^2] != 0xff || jpeg[^1] != 0xd9)
                throw new InvalidDataException(DecodeFailed);
            var stamp = pts * (double)numerator / denominator;
            if (stamp < start || stamp >= end || stamp <= previous)
                continue;
            if (++count > MaxFrames || length > 50 * MiB
                || writer.BytesCommitted + writer.BytesPending + ImagePrefix.Length + Base64Length(length) > budget)
                throw new InvalidDataException(TooLarge);
            writer.WriteStartObject();
            writer.WriteNumber("timestamp_seconds", stamp);
            WriteUrl(writer, "image_url", ImagePrefix, jpeg);
            writer.WriteEndObject();
            previous = stamp;
        }
        if (!bytes.IsEmpty)
            throw new InvalidDataException(DecodeFailed);
        if (count == 0)
            throw new InvalidDataException("No frame falls inside this interval. Try a wider interval.");
        writer.WriteEndArray();
    }
}
