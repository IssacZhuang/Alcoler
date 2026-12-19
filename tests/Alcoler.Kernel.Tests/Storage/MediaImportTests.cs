using System.Buffers.Binary;
using Alcoler.Adapters.Media;
using Alcoler.Adapters.Storage;
using Alcoler.Adapters.Tools;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Storage;
using Alcoler.Contracts.Tools;
using Alcoler.Kernel.Tests.Tools;
using Xunit;

namespace Alcoler.Kernel.Tests.Storage;

public sealed class MediaImportTests : IDisposable
{
    private static readonly SessionId Session = new("sess_media");
    private readonly TempDirectory _temp = new();
    private FileArtifactStore Store => new(_temp.Root);

    [Theory]
    [InlineData("wav", "AUDIO/x-WAV", "audio/wav")]
    [InlineData("mp3", "audio/mp3", "audio/mpeg")]
    [InlineData("m4a", "audio/x-m4a", "audio/mp4")]
    [InlineData("ogg", "application/ogg", "audio/ogg")]
    [InlineData("webm", "video/webm;codecs=vp9", "video/webm")]
    [InlineData("mp4", "video/x-m4v", "video/mp4")]
    [InlineData("mov", "video/mov", "video/quicktime")]
    [InlineData("mkv", "video/mkv", "video/x-matroska")]
    [InlineData("avi", "video/avi", "video/x-msvideo")]
    public void SupportedFormats_AreCanonicalAndRoundTrip(string extension, string mime, string canonical)
    {
        Assert.Equal(canonical, MediaFormats.CanonicalMimeType(mime));
        Assert.Equal(extension, MediaFormats.Extension(mime));
        Assert.Contains(extension, MediaFormats.Extensions);
        Assert.Equal(canonical, MediaFormats.FromFileName("clip." + extension.ToUpperInvariant()));
        Assert.Equal(canonical.StartsWith("audio/") ? 100L << 20 : 512L << 20, MediaFormats.MaxBytes(mime));
    }

    [Fact]
    public void Formats_ExcludeImagesAndNonMedia()
    {
        Assert.Null(MediaFormats.CanonicalMimeType("image/png"));
        Assert.Null(MediaFormats.CanonicalMimeType("audio/wav;\r\nInjected: true"));
        Assert.Null(MediaFormats.CanonicalMimeType(null));
        Assert.Null(MediaFormats.FromFileName("clip.mp3.exe"));
        Assert.Equal("video/mp4", MediaFormats.FromFileName("clip.M4V"));
        Assert.Equal("webm", MediaFormats.Extension("audio/webm; codecs=opus"));
        Assert.Equal(0, MediaFormats.MaxBytes("text/plain"));
    }

    [Fact]
    public async Task Import_StreamsNonSeekableWaveAndSupportsReadAndRollback()
    {
        var store = Store;
        IToolWorkspace workspace = new WorkspaceToolEnvironment(_temp.Root, store);
        var bytes = Wave(2);
        using var input = new ChunkedStream(bytes);
        var artifact = await workspace.ImportMediaAsync(Session, "name with spaces.WAV", "audio/wave", input, default);

        Assert.True(input.CanRead);
        Assert.Equal("audio/wav", artifact.MimeType);
        Assert.Equal("name with spaces.WAV", artifact.FileName);
        Assert.Equal(new MediaInfo(2, 0, 0, 0, true) { ByteLength = bytes.Length }, artifact.MediaInfo);
        Assert.StartsWith("alcoler-artifact://sess_media/", artifact.Uri);
        Assert.DoesNotContain(_temp.Root, artifact.Uri);
        await using (var opened = await store.OpenReadAsync(artifact.Uri, default))
        {
            Assert.IsType<FileStream>(opened);
            Assert.False(opened.CanWrite);
            var copy = new byte[bytes.Length];
            await opened.ReadExactlyAsync(copy);
            Assert.Equal(bytes, copy);
        }
        var kept = await store.SaveAsync(Session, "keep.txt", "text/plain", new byte[] { 1 }, default);
        await store.DeleteAsync(artifact.Uri, default);
        await store.DeleteAsync(artifact.Uri, default);
        Assert.Null(await store.OpenReadAsync(artifact.Uri, default));
        Assert.True(await store.ExistsAsync(kept.Uri, default));
    }

    [Theory]
    [InlineData("../unsafe.wav", "audio/wav")]
    [InlineData("C:\\private\\file.wav", "audio/wav")]
    [InlineData("name\n.wav", "audio/wav")]
    [InlineData("NUL.wav", "audio/wav")]
    [InlineData("file.mp3", "audio/wav")]
    [InlineData("file.txt", "text/plain")]
    [InlineData("file.mp4", "video/mp4")]
    [InlineData("file.m4a", "audio/mp4")]
    [InlineData("file.mp3", "audio/mpeg")]
    [InlineData("file.ogg", "audio/ogg")]
    [InlineData("file.webm", "audio/webm")]
    [InlineData("file.mkv", "video/x-matroska")]
    [InlineData("file.avi", "video/x-msvideo")]
    [InlineData("file.mov", "video/quicktime")]
    public async Task Import_RejectsUnsafeNamesMismatchesAndSpoofedMedia(string fileName, string mimeType)
    {
        using var source = new MemoryStream(Wave());
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Store.ImportMediaAsync(Session, fileName, mimeType, source, default).AsTask());
        Assert.DoesNotContain(_temp.Root, error.Message);
        Assert.DoesNotContain(fileName, error.Message);
        Assert.Empty(Directory.GetFiles(_temp.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Import_RejectsEmptyTruncatedCorruptAndOverlongWave()
    {
        var corrupt = Wave();
        BinaryPrimitives.WriteInt32LittleEndian(corrupt.AsSpan(28), 1);
        foreach (var bytes in new[] { Array.Empty<byte>(), Wave()[..^1], corrupt, Wave(1201, 100) })
        {
            using var source = new MemoryStream(bytes);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                Store.ImportMediaAsync(Session, "file.wav", "audio/wav", source, default).AsTask());
        }
        Assert.Empty(Directory.GetFiles(_temp.Root, "*", SearchOption.AllDirectories));
        using var boundary = new MemoryStream(Wave(1200, 100));
        var accepted = await Store.ImportMediaAsync(Session, "file.wav", "audio/wav", boundary, default);
        Assert.Equal(1200, accepted.MediaInfo!.DurationSeconds);
    }

    [Fact]
    public async Task Import_RejectsOversizeAndCleansUpOnCancellation()
    {
        using var oversized = new OversizedStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Store.ImportMediaAsync(Session, "huge.wav", "audio/wav", oversized, default).AsTask());
        using var cancellation = new CancellationTokenSource();
        using var source = new ChunkedStream(Wave(), cancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Store.ImportMediaAsync(Session, "cancel.wav", "audio/wav", source, cancellation.Token).AsTask());
        Assert.Empty(Directory.GetFiles(_temp.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task BoundedCopy_StopsAtFirstExcessByteWithoutLength()
    {
        using var source = new UnboundedStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            MediaFormats.CopyBoundedAsync(source, Stream.Null, "audio/ogg", default).AsTask());
        Assert.Equal(MediaFormats.MaxAudioBytes + 1, source.BytesRead);
    }

    [Fact]
    public async Task BufferedDefaults_KeepLegacyStoresAndWorkspacesUsableAndBounded()
    {
        var legacy = new LegacyStore();
        IArtifactStore store = legacy;
        IToolWorkspace workspace = legacy;
        var bytes = Wave();
        using var source = new ChunkedStream(bytes);
        var artifact = await store.ImportMediaAsync(Session, "clip.wav", "audio/x-wav", source, default);
        Assert.Equal("audio/wav", artifact.MimeType);
        Assert.Equal(bytes.Length, artifact.MediaInfo!.ByteLength);
        await using var opened = await store.OpenReadAsync(artifact.Uri, default);
        Assert.NotNull(opened);
        Assert.False(opened.CanWrite);
        Assert.Equal(bytes.Length, opened.Length);
        await workspace.ImportMediaAsync(Session, "clip.wav", "audio/wav", opened, default);
        Assert.Equal(bytes, legacy.Data.ToArray());
        using var oversized = new OversizedStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            workspace.ImportMediaAsync(Session, "large.wav", "audio/wav", oversized, default).AsTask());
    }

    [Fact]
    public async Task Read_WaveReturnsMetadataInsteadOfText()
    {
        using var workspace = new TempWorkspace();
        var bytes = Wave(3);
        await File.WriteAllBytesAsync(Path.Combine(workspace.Root, "sample.wav"), bytes);
        var result = await new ReadTool().ExecuteAsync(workspace.ContextFor("""{"file_path":"sample.wav"}"""), default);
        var media = Assert.IsType<ToolResultMedia>(Assert.Single(result.Content));
        Assert.Equal("audio/wav", media.MimeType);
        Assert.Equal("sample.wav", media.FileName);
        Assert.Equal(new MediaInfo(3, 0, 0, 0, true) { ByteLength = bytes.Length }, media.MediaInfo);
    }

    [Theory]
    [InlineData("\"start_seconds\":-1")]
    [InlineData("\"start_seconds\":2,\"end_seconds\":2")]
    [InlineData("\"end_seconds\":\"2\"")]
    [InlineData("\"start_seconds\":1e3000")]
    [InlineData("\"start_seconds\":3")]
    [InlineData("\"limit\":1")]
    public async Task Read_RejectsInvalidAudioRangesWithoutSaving(string range)
    {
        using var workspace = new TempWorkspace();
        await File.WriteAllBytesAsync(Path.Combine(workspace.Root, "sample.wav"), Wave());
        var context = workspace.ContextFor($$"""{"file_path":"sample.wav",{{range}}}""");
        var result = await new ReadTool().ExecuteAsync(context, default);
        Assert.True(result.IsError);
        Assert.DoesNotContain(workspace.Root, result.SingleText());
        Assert.Single(Directory.GetFiles(workspace.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Read_SlicesAudioBeforeImportingIt()
    {
        using var workspace = new TempWorkspace();
        await File.WriteAllBytesAsync(Path.Combine(workspace.Root, "sample.wav"), Wave(2));
        var context = workspace.ContextFor("""{"file_path":"sample.wav","start_seconds":0.25,"end_seconds":0.75}""");
        var result = await new ReadTool().ExecuteAsync(context, default);
        if (!MediaDecoder.IsAvailable)
        {
            Assert.True(result.IsError);
            Assert.Contains("decoder", result.SingleText());
            return;
        }
        var media = Assert.IsType<ToolResultMedia>(Assert.Single(result.Content));
        Assert.Equal("audio/wav", media.MimeType);
        Assert.Equal(0.5, media.MediaInfo!.DurationSeconds);
        Assert.Single(Directory.GetFiles(Path.Combine(workspace.Root, ".alcoler"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Read_WebMIsClassifiedByTrackNotExtension()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "sample.webm");
        var context = workspace.ContextFor("""{"file_path":"sample.webm"}""");
        var read = new ReadTool();
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(OpusWebM));
        var audio = await read.ExecuteAsync(context, default);
        var clip = Assert.IsType<ToolResultMedia>(Assert.Single(audio.Content));
        Assert.Equal("audio/webm", clip.MimeType);
        Assert.True(clip.MediaInfo!.HasAudio);
        Assert.Equal(0, clip.MediaInfo.Width);
        Assert.Equal(MediaDecoder.IsAvailable, clip.MediaInfo.DurationSeconds > 0);

        var videoBytes = Convert.FromBase64String(Vp9WebM);
        await File.WriteAllBytesAsync(path, videoBytes);
        var video = await read.ExecuteAsync(context, default);
        if (MediaDecoder.IsAvailable)
        {
            var movie = Assert.IsType<ToolResultMedia>(Assert.Single(video.Content));
            Assert.Equal("video/webm", movie.MimeType);
            Assert.Equal(16, movie.MediaInfo!.Width);
            Assert.Equal(videoBytes.Length, movie.MediaInfo.ByteLength);
        }
        else
            Assert.True(video.IsError);
        using var disguised = new MemoryStream(videoBytes);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Store.ImportMediaAsync(Session, "sound.webm", "audio/webm", disguised, default).AsTask());
    }

    internal static byte[] Wave(int seconds = 1, int rate = 8000)
    {
        var bytes = new byte[44 + seconds * rate * 2];
        using var stream = new MemoryStream(bytes);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(bytes.Length - 8);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(bytes.Length - 44);
        return bytes;
    }

    private sealed class ChunkedStream(byte[] bytes, CancellationTokenSource? cancel = null) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position > 0)
                cancel?.Cancel();
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 257)], cancellationToken);
        }
    }

    private sealed class OversizedStream : MemoryStream
    {
        public override long Length => MediaFormats.MaxAudioBytes + 1;
    }

    private sealed class UnboundedStream : MemoryStream
    {
        public override bool CanSeek => false;
        public int BytesRead { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            BytesRead += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }
    }

    private sealed class LegacyStore : IArtifactStore, IToolWorkspace
    {
        public ReadOnlyMemory<byte> Data { get; private set; }
        public string Root => throw new NotSupportedException();
        public string ResolvePath(string path) => throw new NotSupportedException();
        public ValueTask<ArtifactReference> SaveAsync(SessionId sessionId, string fileName, string mimeType,
            ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            Data = data;
            return ValueTask.FromResult(new ArtifactReference("stored", mimeType, fileName));
        }

        public ValueTask<ArtifactReference> SaveArtifactAsync(SessionId sessionId, string fileName, string mimeType,
            ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => SaveAsync(sessionId, fileName, mimeType, data, cancellationToken);

        public ValueTask<ReadOnlyMemory<byte>?> TryLoadAsync(string artifactUri, CancellationToken cancellationToken) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>?>(Data);
    }

    private const string OpusWebM = """
        GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQRChYECGFOAZwEAAAAAAAHjEU2bdLpNu4tTq4QVSalmU6yBoU27i1OrhBZU
        rmtTrIHGTbuMU6uEElTDZ1OsggEwTbuMU6uEHFO7a1OsggHN7AEAAAAAAABZAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
        AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmoCrXsYMPQkBNgIRM
        YXZmV0GETGF2ZkSJiEBbAAAAAAAAFlSua+WuAQAAAAAAAFzXgQFzxYgAAAAAAAAAAZyBACK1nIN1bmSIgQCGhkFfT1BVU1aqg2Mu
        oFa7hATEtACDgQLhkZ+BAbWIQM9AAAAAAABiZIEQY6KTT3B1c0hlYWQBATgBgD4AAAAAABJUw2fRc3POY8CLY8WIAAAAAAAAAAFn
        yJlFo4dFTkNPREVSRIeMTGF2YyBsaWJvcHVzZ8ihRaOIRFVSQVRJT05Eh5MwMDowMDowMC4xMDgwMDAwMDAAH0O2dcLngQCjh4EA
        AIC4//6jh4EAFYC4//6jh4EAKYC4//6jh4EAPYC4//6jh4EAUYC4//6gkKGHgQBlALj//nWihADN/mAcU7trkbuPs4EAt4r3gQHx
        ggGG8IED
        """;

    internal const string Vp9WebM = """
        GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQJChYECGFOAZwEAAAAAAAG+EU2bdLpNu4tTq4QVSalmU6yBoU27i1OrhBZU
        rmtTrIHGTbuMU6uEElTDZ1OsggEXTbuMU6uEHFO7a1OsggGo7AEAAAAAAABZAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
        AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmoCrXsYMPQkBNgIRM
        YXZmV0GETGF2ZkSJiEBEAAAAAAAAFlSua8yuAQAAAAAAAEPXgQFzxYgAAAAAAAAAAZyBACK1nIN1bmSIgQCGhVZfVlA5g4EBI+OD
        hAJiWgDglLCBELqBEJqBAlWwiFWxgQBVuYECElTDZ9Rzc9FjwItjxYgAAAAAAAAAAWfInEWjh0VOQ09ERVJEh49MYXZjIGxpYnZw
        eC12cDlnyKFFo4hEVVJBVElPTkSHkzAwOjAwOjAwLjA0MDAwMDAwMAAfQ7Z1s+eBAKOugQAAgKJJg0LgAPAA9gA4JBwYSgAAMGAA
        ABC///2lzH/////tLmP/////aXMAABxTu2uRu4+zgQC3iveBAfGCAXDwgQM=
        """;

    public void Dispose() => _temp.Dispose();
}
