using System.Globalization;
using System.Text;
using System.Text.Json;
using Alcoler.Contracts.Models;

namespace Alcoler.Adapters.Media;

public static partial class MediaDecoder
{
    private const double MaxSourceSeconds = 7 * 24 * 3600;
    private const int MaxPackets = 250_000;

    private readonly record struct Tracks(JsonElement Format, JsonElement Video, JsonElement Audio);

    public static Task<MediaInfo> ProbeAsync(string path, CancellationToken cancellationToken) =>
        DecodeAsync(path, cancellationToken, async (file, token) =>
        {
            var tracks = await InspectAsync(file, token).ConfigureAwait(false);
            var duration = Numeric(tracks.Format, "duration");
            if (duration <= 0)
                duration = Math.Max(Numeric(tracks.Video, "duration"), Numeric(tracks.Audio, "duration"));
            var hasVideo = Present(tracks.Video);
            var average = Ratio(Field(tracks.Video, "avg_frame_rate"), '/');
            var fps = average > 0 ? average : Ratio(Field(tracks.Video, "r_frame_rate"), '/');
            if (duration <= 0 || (hasVideo && fps <= 0))
            {
                var scan = await ScanPacketsAsync(file, tracks, fps, token).ConfigureAwait(false);
                if (duration <= 0)
                    duration = scan.Duration;
                if (average <= 0 && scan.MeasuredFps > 0)
                    fps = scan.MeasuredFps;
            }
            if (duration is <= 0 or > MaxSourceSeconds || (hasVideo && fps is <= 0 or > 1000))
                throw new InvalidDataException("The media needs a measurable duration and frame rate.");
            var (width, height) = hasVideo ? DisplaySize(tracks.Video) : (0, 0);
            return new MediaInfo(duration, width, height, fps, Present(tracks.Audio));
        });

    private static async Task<Tracks> InspectAsync(string path, CancellationToken token)
    {
        const string fields = "format=duration,start_time:stream=index,codec_type,codec_name,sample_rate,width,height,sample_aspect_ratio,"
            + "duration,avg_frame_rate,r_frame_rate:stream_disposition=default,attached_pic:stream_tags=rotate:stream_side_data=rotation";
        using var buffer = new MemoryStream();
        await RunAsync("ffprobe", path, ["-show_entries", fields, "-of", "json"], buffer, MiB, token).ConfigureAwait(false);
        var root = JsonElement.Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        JsonElement video = default, audio = default;
        foreach (var stream in Field(root, "streams").EnumerateArray())
        {
            var disposition = Field(stream, "disposition");
            var type = Field(stream, "codec_type").GetString();
            if (type is not ("video" or "audio") || Numeric(disposition, "attached_pic") != 0
                || !Present(Field(stream, "codec_name")) || (type == "audio" && Numeric(stream, "sample_rate") <= 0))
                continue;
            ref var selected = ref (type == "video" ? ref video : ref audio);
            if (!Present(selected) || (Numeric(disposition, "default") != 0 && Numeric(Field(selected, "disposition"), "default") == 0))
                selected = stream;
        }
        if (!Present(video) && !Present(audio))
            throw new InvalidDataException("No video or audio stream was found.");
        return new Tracks(Field(root, "format"), video, audio);
    }

    private static (int Width, int Height) DisplaySize(JsonElement video)
    {
        var width = Integer(video, "width");
        var height = Integer(video, "height");
        ValidateSourceSize(width, height);
        var aspect = Ratio(Field(video, "sample_aspect_ratio"), ':');
        if (aspect > 0)
            width = checked((int)Math.Max(1, Math.Round(width * aspect)));
        ValidateSourceSize(width, height);
        var rotation = Numeric(Field(video, "tags"), "rotate");
        var data = Field(video, "side_data_list");
        if (data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
                if (Present(Field(item, "rotation")))
                    rotation = Numeric(item, "rotation");
        }
        if (rotation % 90 != 0)
            throw new InvalidDataException("Only right-angle display rotations are supported.");
        return rotation % 180 == 0 ? (width, height) : (height, width);
    }

    private static void ValidateSourceSize(int width, int height)
    {
        if (width is <= 0 or > 16384 || height is <= 0 or > 16384 || (long)width * height > MaxSourcePixels)
            throw new InvalidDataException("The video dimensions are invalid or too large.");
    }

    private static async Task<(double Duration, double MeasuredFps)> ScanPacketsAsync(
        string path, Tracks tracks, double fps, CancellationToken token)
    {
        // Browser recordings can omit both the container duration and a seek index.
        using var buffer = new MemoryStream();
        await RunAsync("ffprobe", path, ["-read_intervals", $"%+#{MaxPackets + 1}", "-show_entries",
            "packet=stream_index,pts_time,duration_time", "-of", "csv=p=0"], buffer, 8 * MiB, token).ConfigureAwait(false);
        var origin = Numeric(tracks.Format, "start_time");
        var video = Present(tracks.Video) ? Integer(tracks.Video, "index") : -1;
        var audio = Present(tracks.Audio) ? Integer(tracks.Audio, "index") : -1;
        var duration = 0d;
        double first = double.PositiveInfinity, last = double.NegativeInfinity, lastLength = 0;
        int count = 0, videoPackets = 0;
        Span<Range> fields = stackalloc Range[4];
        var packets = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        foreach (var line in packets.AsSpan().EnumerateLines())
        {
            if (line.Split(fields, ',') < 3 || !int.TryParse(line[fields[0]], out var index))
                continue;
            if (++count > MaxPackets)
                throw new InvalidDataException("The recording is too long to determine its duration. Try a shorter clip.");
            if ((index != video && index != audio) || !TryNumber(line[fields[1]], out var time))
                continue;
            if (!TryNumber(line[fields[2]], out var length))
                length = 0;
            if (index == video)
            {
                videoPackets++;
                first = Math.Min(first, time);
                if (time > last)
                    (last, lastLength) = (time, length);
            }
            duration = Math.Max(duration, time - origin + Math.Max(0, length));
        }
        var measuredFps = last > first ? (videoPackets - 1) / (last - first) : fps;
        if (lastLength <= 0 && measuredFps > 0)
            duration = Math.Max(duration, last - origin + 1 / measuredFps);
        return (duration, measuredFps);
    }

    private static double Numeric(JsonElement value, string name) =>
        TryNumber(Field(value, name).ToString(), out var number) ? number : 0;

    private static bool TryNumber(ReadOnlySpan<char> value, out double number) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);

    private static double Ratio(JsonElement value, char separator)
    {
        var text = value.ToString().AsSpan();
        var split = text.IndexOf(separator);
        return split > 0 && TryNumber(text[..split], out var numerator) && TryNumber(text[(split + 1)..], out var denominator)
            && numerator > 0 && denominator > 0 ? numerator / denominator : 0;
    }
}
