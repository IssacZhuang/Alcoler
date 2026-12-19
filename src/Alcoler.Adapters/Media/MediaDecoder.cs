using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Alcoler.Contracts.Models;

namespace Alcoler.Adapters.Media;

public static partial class MediaDecoder
{
    private const int AudioRate = 24_000;
    private const int WavHeaderBytes = 44;
    private const int MaxReadSeconds = 1200;
    private const string AudioPrefix = "data:audio/wav;base64,";
    private const string ImagePrefix = "data:image/jpeg;base64,";
    private const string InvalidCall = "Specify a completed client video read with valid times, modalities and frame options.";
    private const string NoAudio = "This media has no audio track.";

    public static async Task<JsonElement> ReadVideoAsync(string path, MediaInfo info, JsonElement call, int maxBytes,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadVideoBytesAsync(path, info, call, maxBytes, cancellationToken).ConfigureAwait(false);
        return JsonElement.Parse(bytes.Span);
    }

    internal static Task<ReadOnlyMemory<byte>> ReadVideoBytesAsync(string path, MediaInfo info, JsonElement call, int maxBytes,
        CancellationToken cancellationToken) => DecodeAsync(path, cancellationToken, async (file, token) =>
    {
        if (call.ValueKind != JsonValueKind.Object || !Matches(call, "type", "video_read_call")
            || !Matches(call, "execution", "client") || !Matches(call, "status", "completed") || Present(Field(call, "file_id")))
            throw new InvalidDataException(InvalidCall);
        if (info is null || !double.IsFinite(info.DurationSeconds) || info.DurationSeconds is <= 0 or > MaxSourceSeconds
            || !double.IsFinite(info.SourceFps) || info.SourceFps is <= 0 or > 1000)
            throw new InvalidDataException("Valid video metadata is required.");
        ValidateSourceSize(info.Width, info.Height);
        var start = RequiredNumber(call, "start_seconds");
        var end = Math.Min(RequiredNumber(call, "end_seconds"), info.DurationSeconds);
        ValidateInterval(start, end);
        var modes = Field(call, "modalities");
        if (modes.ValueKind != JsonValueKind.Array || modes.GetArrayLength() is < 1 or > 2)
            throw new InvalidDataException(InvalidCall);
        bool frames = false, audio = false;
        foreach (var mode in modes.EnumerateArray())
        {
            if (!frames && mode.ValueKind == JsonValueKind.String && mode.ValueEquals("frames"))
                frames = true;
            else if (!audio && mode.ValueKind == JsonValueKind.String && mode.ValueEquals("audio"))
                audio = true;
            else
                throw new InvalidDataException(InvalidCall);
        }
        var options = Field(call, "frames");
        if (frames != Present(options))
            throw new InvalidDataException(InvalidCall);
        if (!frames && !info.HasAudio)
            throw new InvalidDataException(NoAudio);
        audio &= info.HasAudio;
        var plan = frames ? FramePlan.Create(options, info, start, end) : default;
        var samples = audio ? AudioSamples(start, end) : 0;
        var audioBytes = audio ? AudioPrefix.Length + Base64Length(WavHeaderBytes + 2 * samples) : 0;
        var budget = Math.Min(maxBytes, 64 * MiB);
        if (audioBytes > 50 * MiB || budget <= audioBytes)
            throw new InvalidDataException(TooLarge);

        var tracks = await InspectAsync(file, token).ConfigureAwait(false);
        if (!Present(tracks.Video) || DisplaySize(tracks.Video) != (info.Width, info.Height) || (audio && !Present(tracks.Audio)))
            throw new InvalidDataException("The media no longer matches its video metadata.");
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        writer.WriteStartObject();
        if (frames)
            await WriteFramesAsync(file, tracks.Video, plan, start, end, writer, budget - audioBytes, token).ConfigureAwait(false);
        if (audio)
        {
            var wav = await ReadWavAsync(file, tracks.Audio, start, samples, token).ConfigureAwait(false);
            writer.WriteStartObject("audio");
            writer.WriteNumber("start_seconds", start);
            WriteUrl(writer, "audio_url", AudioPrefix, wav);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.Flush();
        if (buffer.WrittenCount > budget)
            throw new InvalidDataException(TooLarge);
        return buffer.WrittenMemory;
    });

    public static Task<byte[]> ExtractAudioAsync(string path, double startSeconds, double endSeconds,
        CancellationToken cancellationToken) => DecodeAsync(path, cancellationToken, async (file, token) =>
    {
        ValidateInterval(startSeconds, endSeconds);
        var samples = AudioSamples(startSeconds, endSeconds);
        var tracks = await InspectAsync(file, token).ConfigureAwait(false);
        if (!Present(tracks.Audio))
            throw new InvalidDataException(NoAudio);
        return await ReadWavAsync(file, tracks.Audio, startSeconds, samples, token).ConfigureAwait(false);
    });

    private static async Task<byte[]> ReadWavAsync(string path, JsonElement audio, double start, int samples, CancellationToken token)
    {
        // Keep AAC priming samples and align gaps on the source timeline before trimming.
        var seek = Math.Max(0, start - 0.1);
        var skip = (int)Math.Round((start - seek) * AudioRate);
        var filter = FormattableString.Invariant($"aresample=24000:async=1:first_pts=0,atrim=start_sample={skip}:end_sample={skip + samples}");
        var bytes = new byte[WavHeaderBytes + samples * 2];
        using var output = new MemoryStream(bytes) { Position = WavHeaderBytes };
        await RunAsync("ffmpeg", path, ["-map", "0:" + Integer(audio, "index"), "-vn", "-sn", "-dn", "-af", filter,
            "-ac", "1", "-ar", "24000", "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1"],
            output, samples * 2, token, seek).ConfigureAwait(false);
        if (output.Position == WavHeaderBytes || (output.Position & 1) != 0)
            throw new InvalidDataException("No audio samples were found in this interval.");

        // FFmpeg's non-seekable WAV output uses unknown lengths; both RIFF lengths must be exact.
        output.Position = 0;
        WriteMonoPcmHeader(output, samples, AudioRate);
        return bytes;
    }

    internal static void WriteMonoPcmHeader(Stream output, int samples, int sampleRate)
    {
        using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(WavHeaderBytes + samples * 2 - 8);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples * 2);
    }

    private static int AudioSamples(double start, double end)
    {
        var samples = (int)Math.Round((end - start) * AudioRate);
        if (samples < 300)
            throw new InvalidDataException("Request at least 12.5 milliseconds of audio.");
        return samples;
    }

    private static void ValidateInterval(double start, double end)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end <= start || end > MaxSourceSeconds)
            throw new InvalidDataException("Choose a finite, nonempty interval inside the media.");
        if (end - start > MaxReadSeconds)
            throw new InvalidDataException(TooLarge);
    }

    private static void WriteUrl(Utf8JsonWriter writer, string name, string prefix, ReadOnlySpan<byte> data)
    {
        writer.WritePropertyName(name);
        writer.WriteStringValueSegment(prefix, isFinalSegment: false);
        Span<char> segment = stackalloc char[4096];
        while (!data.IsEmpty)
        {
            var count = Math.Min(data.Length, segment.Length / 4 * 3);
            if (!Convert.TryToBase64Chars(data[..count], segment, out var written))
                throw new InvalidDataException(TooLarge);
            data = data[count..];
            writer.WriteStringValueSegment(segment[..written], isFinalSegment: data.IsEmpty);
        }
    }

    private static int Base64Length(int bytes) => 4 * ((bytes + 2) / 3);

    private static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    private static bool Present(JsonElement value) => value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private static bool Matches(JsonElement value, string name, string expected)
    {
        var field = Field(value, name);
        return !Present(field) || (field.ValueKind == JsonValueKind.String && field.ValueEquals(expected));
    }

    private static double RequiredNumber(JsonElement value, string name)
    {
        var field = Field(value, name);
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetDouble(out var number) || !double.IsFinite(number))
            throw new InvalidDataException(InvalidCall);
        return number;
    }

    private static int Integer(JsonElement value, string name)
    {
        var field = Field(value, name);
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt32(out var number))
            throw new InvalidDataException(InvalidCall);
        return number;
    }
}
