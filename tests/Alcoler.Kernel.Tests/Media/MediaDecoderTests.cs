using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Alcoler.Adapters.Media;
using Alcoler.Contracts.Models;
using SkiaSharp;
using Xunit;

namespace Alcoler.Kernel.Tests.Media;

public sealed class MediaDecoderTests : IDisposable
{
    private const int Budget = 2 * 1024 * 1024;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("alcoler media ");

    public void Dispose() => _root.Delete(recursive: true);

    internal sealed class DecoderFactAttribute : FactAttribute
    {
        public DecoderFactAttribute()
        {
            if (!MediaDecoder.IsAvailable)
                Skip = "Set ALCOLER_FFMPEG and ALCOLER_FFPROBE or install FFmpeg to run decoder tests.";
        }
    }

    [DecoderFact]
    public async Task ClientRead_ReturnsOnlyRequestedMedia_CropsBeforeResizingAndStopsBeforeEnd()
    {
        var path = await MakeAsync("- customer's clip.mkv", "-filter_complex",
            "color=red:size=96x48:rate=10:duration=4,drawbox=x=48:y=0:w=48:h=48:color=blue:t=fill[v];sine=duration=4[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "ffv1", "-c:a", "pcm_s16le");
        var info = await MediaDecoder.ProbeAsync(path, default);
        Assert.Equal(new MediaInfo(4, 96, 48, 10, true), info);
        var call = JsonElement.Parse("""
            {"type":"video_read_call","execution":"client","id":"vrc_123","call_id":"call_123","status":"completed",
             "video_id":"checkout","start_seconds":1,"end_seconds":3,"modalities":["frames","audio"],"compression":0.05,
             "frames":{"fps":2,"crop":{"x":52,"y":4,"width":32,"height":36},"size":{"width":17,"height":11}}}
            """);
        var result = await MediaDecoder.ReadVideoAsync(path, info, call, Budget, default);
        Assert.Equal(2, result.EnumerateObject().Count());
        Assert.Equal<double[]>([1, 1.5, 2, 2.5], Stamps(result));
        foreach (var frame in result.GetProperty("frames").EnumerateArray())
        {
            using var image = SKBitmap.Decode(Data(frame, "image_url", "image/jpeg"));
            Assert.Equal((17, 11), (image.Width, image.Height));
            Assert.True(image.GetPixel(8, 5).Blue > 200);
        }
        var audio = result.GetProperty("audio");
        Assert.Equal(1, audio.GetProperty("start_seconds").GetDouble());
        AssertWave(Data(audio, "audio_url", "audio/wav"), 48_000);
        var size = Encoding.UTF8.GetByteCount(result.GetRawText());
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaDecoder.ReadVideoAsync(path, info, call, size - 1, default));
        Assert.Equal(size, (await MediaDecoder.ReadVideoAsync(path, info, call, size, default)).GetRawText().Length);
    }

    [DecoderFact]
    public async Task SilentSource_UsesDecodedTimestampsWithoutRepeats_AndOmitsAudio()
    {
        var path = await MakeAsync("silent.mkv", "-filter_complex", "testsrc=size=32x32:rate=30:duration=1", "-c:v", "ffv1");
        var info = await MediaDecoder.ProbeAsync(path, default);
        Assert.False(info.HasAudio);
        var result = await MediaDecoder.ReadVideoAsync(path, info, Call(0, 0.1, 30, true), Budget, default);
        Assert.False(result.TryGetProperty("audio", out _));
        Assert.Equal<double[]>([0, 0.033, 0.067], Stamps(result));
        Assert.Equal<double[]>([0.067], Stamps(await MediaDecoder.ReadVideoAsync(path, info, Call(0.0331, 0.1, 30), Budget, default)));
        Assert.Equal<double[]>([0.933, 0.967], Stamps(await MediaDecoder.ReadVideoAsync(path, info, Call(0.92, 10, 120), Budget, default)));
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaDecoder.ReadVideoAsync(path, info, Call(0, 1, null, true), Budget, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaDecoder.ReadVideoAsync(path, info, Call(0.01, 0.02, 1), Budget, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaDecoder.ExtractAudioAsync(path, 0, 1, default));
    }

    [DecoderFact]
    public async Task VariableFrameRate_SeeksInSourceTimeAndSkipsGaps()
    {
        var path = await MakeAsync("variable.mp4", "-filter_complex",
            "testsrc=size=48x32:rate=10:duration=6,select='lt(n,10)+eq(n,20)+eq(n,41)+eq(n,57)'",
            "-fps_mode", "vfr", "-c:v", "mpeg4");
        var info = await MediaDecoder.ProbeAsync(path, default);
        Assert.True(info.SourceFps < 5);
        Assert.Equal(10, Stamps(await MediaDecoder.ReadVideoAsync(path, info, Call(0, 1, 10), Budget, default)).Length);
        Assert.Equal<double[]>([4.1, 5.7], Stamps(await MediaDecoder.ReadVideoAsync(path, info, Call(3, 6, 10), Budget, default)));
    }

    [DecoderFact]
    public async Task RotationAndPixelAspect_UseDisplayCoordinates()
    {
        var original = await MakeAsync("original.mp4", "-filter_complex",
            "color=red:size=64x32:rate=2:duration=1,drawbox=x=32:y=0:w=32:h=32:color=blue:t=fill,setsar=2", "-c:v", "mpeg4");
        var path = await MakeAsync("turned.mp4", "-display_rotation", "90", "-i", original, "-c", "copy");
        var info = await MediaDecoder.ProbeAsync(path, default);
        Assert.Equal((32, 128), (info.Width, info.Height));
        var call = JsonElement.Parse("""
            {"type":"video_read_call","start_seconds":0,"end_seconds":1,"modalities":["frames"],
             "frames":{"fps":1,"crop":{"x":0,"y":80,"width":32,"height":40}}}
            """);
        var result = await MediaDecoder.ReadVideoAsync(path, info, call, Budget, default);
        using var image = SKBitmap.Decode(Data(result.GetProperty("frames")[0], "image_url", "image/jpeg"));
        Assert.Equal((32, 40), (image.Width, image.Height));
        Assert.True(image.GetPixel(16, 20).Red > 200);
    }

    [DecoderFact]
    public async Task StreamingWebM_NoDurationOrIndex_ProvidesVideoAndAudio()
    {
        var path = await MakeAsync("capture.webm", "-filter_complex", "testsrc=size=80x48:rate=5:duration=4[v];sine=duration=4[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "libvpx", "-c:a", "libopus", "-f", "webm", "pipe:1");
        var info = await MediaDecoder.ProbeAsync(path, default);
        Assert.Equal((80, 48, 5d, true), (info.Width, info.Height, info.SourceFps, info.HasAudio));
        Assert.InRange(info.DurationSeconds, 3.98, 4.05);
        var result = await MediaDecoder.ReadVideoAsync(path, info, Call(3, 3.8, 5, true), Budget, default);
        Assert.Equal(4, Stamps(result).Length);
        Assert.All(Stamps(result), stamp => Assert.InRange(stamp, 3, 3.79999));
        AssertWave(Data(result.GetProperty("audio"), "audio_url", "audio/wav"), 19_200);
    }

    [DecoderFact]
    public async Task StreamingAudioOnlyWebM_ExtractsRealPcmWithSeekableWavHeader()
    {
        var path = await MakeAsync("mic.webm", "-filter_complex", "sine=duration=2", "-ac", "2", "-c:a", "libopus", "-f", "webm", "pipe:1");
        var info = await MediaDecoder.ProbeAsync(path, default);
        Assert.Equal((0, 0, 0d, true), (info.Width, info.Height, info.SourceFps, info.HasAudio));
        Assert.InRange(info.DurationSeconds, 1.98, 2.05);
        AssertWave(await MediaDecoder.ExtractAudioAsync(path, 0.25, 1.5, default), 30_000);
        AssertWave(await MediaDecoder.ExtractAudioAsync(path, 0, 0.0125, default), 300);
        foreach (var (start, end) in new[] { (-1d, 1d), (0, 0.012), (0, 1200.1), (0, double.PositiveInfinity), (double.NaN, 1) })
            await Assert.ThrowsAsync<InvalidDataException>(() => MediaDecoder.ExtractAudioAsync(path, start, end, default));
    }

    [DecoderFact]
    public async Task AudioOnlyRequest_ClipsToSourceDurationAndPreservesOpeningAacSamples()
    {
        var path = await MakeAsync("tone.mp4", "-filter_complex", "testsrc=size=32x32:rate=5:duration=1[v];sine=duration=1[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "mpeg4", "-c:a", "aac");
        var info = await MediaDecoder.ProbeAsync(path, default);
        var first = await MediaDecoder.ReadVideoAsync(path, info, Call(0, 0.02, null, true), Budget, default);
        Assert.False(first.TryGetProperty("frames", out _));
        AssertWave(Data(first.GetProperty("audio"), "audio_url", "audio/wav"), 480);
        var last = await MediaDecoder.ReadVideoAsync(path, info, Call(0.5, 100, null, true), Budget, default);
        AssertWave(Data(last.GetProperty("audio"), "audio_url", "audio/wav"), 12_000);
    }

    [DecoderFact]
    public async Task InvalidReads_RejectMalformedShapes_Overflow_AndOversizedMedia()
    {
        var path = await MakeAsync("clip.mkv", "-filter_complex", "testsrc=size=64x32:rate=2:duration=1", "-c:v", "ffv1");
        var info = await MediaDecoder.ProbeAsync(path, default);
        foreach (var (name, value) in new[]
        {
            ("execution", "\"server\""), ("file_id", "\"x\""), ("status", "\"incomplete\""), ("type", "\"video_metadata_call\""),
            ("end_seconds", "1e500"), ("start_seconds", "-1"), ("end_seconds", "0"), ("end_seconds", "\"1\""),
            ("modalities", "[]"), ("modalities", """["frames","frames"]"""), ("modalities", """["other"]"""), ("modalities", """["audio"]"""),
            ("frames", "null"), ("frames", "{}"), ("frames", """{"fps":0}"""), ("frames", """{"fps":250}"""),
            ("frames", """{"fps":1,"size":{"width":8192,"height":8192}}"""),
            ("frames", """{"fps":1,"crop":{"x":2147483647,"y":0,"width":10,"height":10}}"""),
            ("frames", """{"fps":1,"crop":{"x":0,"y":-1,"width":10,"height":10}}"""),
        })
        {
            var fields = Call(0, 1, 1).EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            fields[name] = JsonElement.Parse(value);
            var call = JsonSerializer.SerializeToElement(fields);
            await Assert.ThrowsAsync<InvalidDataException>(() => MediaDecoder.ReadVideoAsync(path, info, call, Budget, default));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaDecoder.ReadVideoAsync(path, info, Call(0, 1, 1), 100, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaDecoder.ReadVideoAsync(path, info with { DurationSeconds = 1200 },
            Call(0, 1200, 240), Budget, default));
    }

    [DecoderFact]
    public async Task AudioGaps_ArePaddedInSourceTime()
    {
        var path = await MakeAsync("gaps.mkv", "-filter_complex",
            "color=size=16x16:rate=2:duration=1[v];sine=duration=0.5,asetpts=PTS+0.25/TB[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "ffv1", "-c:a", "pcm_s16le");
        var audio = await MediaDecoder.ExtractAudioAsync(path, 0, 1, default);
        AssertWave(audio, 24_000);
        Assert.False(audio.AsSpan(44, 10_000).ContainsAnyExcept((byte)0));
        Assert.True(audio.AsSpan(44 + 20_000, 8_000).ContainsAnyExcept((byte)0));
        Assert.False(audio.AsSpan(44 + 38_000).ContainsAnyExcept((byte)0));
    }

    [DecoderFact]
    public async Task PlaylistCannotReadAnotherLocalFile()
    {
        var audio = await MakeAsync("private.wav", "-filter_complex", "sine=duration=1", "-c:a", "pcm_s16le");
        Assert.True((await MediaDecoder.ProbeAsync(audio, default)).HasAudio);
        var playlist = Path.Combine(_root.FullName, "playlist.ffconcat");
        await File.WriteAllTextAsync(playlist, "ffconcat version 1.0\nfile 'private.wav'\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaDecoder.ProbeAsync(playlist, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaDecoder.ExtractAudioAsync(playlist, 0, 1, default));
    }

    [DecoderFact]
    public async Task CancelRunningDecoder_ReportsCallerTokenPromptly()
    {
        var path = await MakeAsync("clip.mkv", "-filter_complex", "testsrc=size=320x180:rate=20:duration=5", "-c:v", "ffv1");
        var info = await MediaDecoder.ProbeAsync(path, default);
        using var cancellation = new CancellationTokenSource();
        var read = MediaDecoder.ReadVideoAsync(path, info, Call(0, 5, 20), Budget, cancellation.Token);
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public async Task BadFileAndProtocolErrors_DoNotDisclosePrivatePathsOrDecoderDiagnostics()
    {
        var path = Path.Combine(_root.FullName, "confidential-playlist.txt");
        await File.WriteAllTextAsync(path, "ffconcat version 1.0\nfile 'private-file'\n");
        foreach (var source in new[] { path, "https://example.invalid/private-file", "concat:" + path, _root.FullName })
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => MediaDecoder.ProbeAsync(source, default));
            Assert.DoesNotContain(_root.FullName, error.ToString());
            Assert.DoesNotContain("private-file", error.ToString());
            Assert.Null(error.InnerException);
        }
    }

    [Fact]
    public async Task CallerCancellation_WinsOverMissingFileAndInvalidCall()
    {
        var canceled = new CancellationToken(true);
        var info = new MediaInfo(1, 32, 32, 1, true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaDecoder.ProbeAsync("", canceled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaDecoder.ExtractAudioAsync("", 0, 1, canceled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaDecoder.ReadVideoAsync("", info, default, 0, canceled));
    }

    private static JsonElement Call(double start, double end, double? fps, bool audio = false) => JsonSerializer.SerializeToElement(new
    {
        type = "video_read_call", start_seconds = start, end_seconds = end,
        modalities = fps is null ? ["audio"] : audio ? ["frames", "audio"] : new[] { "frames" },
        frames = fps is null ? null : new { fps },
    });

    private static double[] Stamps(JsonElement result) => result.GetProperty("frames").EnumerateArray()
        .Select(frame => frame.GetProperty("timestamp_seconds").GetDouble()).ToArray();

    private static byte[] Data(JsonElement item, string name, string mime)
    {
        var url = item.GetProperty(name).GetString()!;
        var prefix = $"data:{mime};base64,";
        Assert.StartsWith(prefix, url);
        return Convert.FromBase64String(url[prefix.Length..]);
    }

    private static void AssertWave(byte[] bytes, int samples)
    {
        Assert.Equal(44 + 2 * samples, bytes.Length);
        Assert.True(bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8));
        Assert.Equal(bytes.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)));
        Assert.True(bytes.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(20)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(22)));
        Assert.Equal(24_000, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24)));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(34)));
        Assert.True(bytes.AsSpan(36, 4).SequenceEqual("data"u8));
        Assert.Equal(2 * samples, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(40)));
        Assert.True(bytes.AsSpan(44).ContainsAnyExcept((byte)0));
    }

    private async Task<string> MakeAsync(string fileName, params string[] args)
    {
        var path = Path.Combine(_root.FullName, fileName);
        var pipe = args[^1] == "pipe:1";
        var start = new ProcessStartInfo(MediaDecoder.Resolve("ffmpeg")!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = pipe,
            RedirectStandardError = true,
            ArgumentList = { "-nostdin", "-v", "error" },
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        if (!pipe)
            start.ArgumentList.Add(path);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var registration = timeout.Token.Register(() => { if (!process.HasExited) process.Kill(true); });
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        if (pipe)
        {
            await using var output = File.Create(path);
            await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
        }
        await process.WaitForExitAsync(timeout.Token);
        var diagnostic = await error;
        if (process.ExitCode != 0 && args[0] == "-display_rotation" && diagnostic.Contains("display_rotation", StringComparison.Ordinal))
            return await MakeAsync(fileName, "-i", args[3], "-c", "copy", "-metadata:s:v:0", "rotate=" + args[1]);
        Assert.True(process.ExitCode == 0, diagnostic);
        return path;
    }
}
