using System.Net;
using Alcoler.Adapters.Models;
using Alcoler.Contracts.Models;
using Xunit;

namespace Alcoler.Kernel.Tests.Models;

public class ResponsesAudioFilesTests
{
    private static readonly Uri Endpoint = new("https://api.openai.com/v1/files");
    private static readonly InputAudioBlock Audio = new("audio/mpeg", "YWJj")
    {
        ArtifactUri = "alcoler-artifact://session-one/private.mp3",
    };

    [Fact]
    public async Task StreamsMultipartWithTemporaryUserDataAndNoArtifactName()
    {
        var stream = new MemoryStream("audio bytes"u8.ToArray());
        var audio = Audio with { MimeType = "audio/mp3", Base64Data = "invalid", OpenRead = _ => new(stream) };
        var handler = new RecordingHandler((_, _) => Success());
        using var client = new HttpClient(handler);
        var files = new ResponsesAudioFiles();

        Assert.Equal("file-1", await files.GetOrUploadAsync(client, Endpoint, "secret-key", audio, default));
        Assert.False(stream.CanRead);
        Assert.Equal("file-1", await files.GetOrUploadAsync(client, Endpoint, "secret-key", audio, default));
        var request = Assert.Single(handler.Requests);
        Assert.Equal(Endpoint, request.RequestUri);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("Bearer secret-key", request.Headers.Authorization?.ToString());
        Assert.Null(client.DefaultRequestHeaders.Authorization);
        Assert.IsType<MultipartFormDataContent>(request.Content);
        Assert.Equal("multipart/form-data", request.Content.Headers.ContentType?.MediaType);
        var body = Assert.Single(handler.RequestBodies)!.Replace("\"", "");
        Assert.Contains("name=purpose\r\n\r\nuser_data\r\n", body);
        Assert.Contains("name=expires_after[anchor]\r\n\r\ncreated_at\r\n", body);
        Assert.Contains("name=expires_after[seconds]\r\n\r\n3600\r\n", body);
        Assert.Contains("name=file; filename=audio.mp3", body);
        Assert.Contains("Content-Type: audio/mpeg", body);
        Assert.Contains("\r\n\r\naudio bytes\r\n", body);
        Assert.DoesNotContain("private", body);
        Assert.DoesNotContain("session-one", body);
        Assert.DoesNotContain("secret-key", body);
    }

    [Fact]
    public async Task ReuseIsScopedToArtifactOriginCredentialsAndInstance()
    {
        var count = 0;
        var handler = new RecordingHandler((_, _) => Success(++count));
        using var client = new HttpClient(handler);
        var files = new ResponsesAudioFiles();
        Assert.Equal("file-1", await files.GetOrUploadAsync(client, Endpoint, "key", Audio, default));
        Assert.Equal("file-2", await files.GetOrUploadAsync(client, Endpoint, "other-key", Audio, default));
        var otherSession = Audio with { ArtifactUri = "alcoler-artifact://session-two/private.mp3" };
        Assert.Equal("file-3", await files.GetOrUploadAsync(client, Endpoint, "key", otherSession, default));
        Assert.Equal("file-4", await files.GetOrUploadAsync(client, new Uri("https://other.invalid/v1/files"), "key", Audio, default));
        Assert.Equal("file-5", await new ResponsesAudioFiles().GetOrUploadAsync(client, Endpoint, "key", Audio, default));
        Assert.Equal("file-1", await files.GetOrUploadAsync(client, Endpoint, "key", Audio, default));

        var anonymous = Audio with { ArtifactUri = null, OpenRead = _ => ValueTask.FromResult<Stream?>(null) };
        Assert.Equal("file-6", await files.GetOrUploadAsync(client, Endpoint, "key", anonymous, default));
        Assert.Equal("file-7", await files.GetOrUploadAsync(client, Endpoint, "key", anonymous, default));
        Assert.All(handler.RequestBodies, body => Assert.Contains("\r\n\r\nabc\r\n", body));
    }

    [Fact]
    public async Task ReuseExpiresAfterFiftyMinutesOrEarlierServerExpiryWithoutSliding()
    {
        var count = 0;
        var clock = new ManualTimeProvider();
        using var client = new HttpClient(new RecordingHandler((_, _) => Success(++count, clock, count == 2 ? 120 : 3600)));
        var files = new ResponsesAudioFiles(clock);
        Assert.Equal("file-1", await files.GetOrUploadAsync(client, Endpoint, "key", Audio, default));
        clock.Advance(TimeSpan.FromMinutes(49));
        Assert.Equal("file-1", await files.GetOrUploadAsync(client, Endpoint, "key", Audio, default));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("file-2", await files.GetOrUploadAsync(client, Endpoint, "key", Audio, default));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("file-3", await files.GetOrUploadAsync(client, Endpoint, "key", Audio, default));
    }

    [Fact]
    public async Task RetainsAtMostSixtyFourFileIds()
    {
        var count = 0;
        var clock = new ManualTimeProvider();
        using var client = new HttpClient(new RecordingHandler((_, _) => Success(++count, clock)));
        var files = new ResponsesAudioFiles(clock);
        ValueTask<string> Upload(int i) => files.GetOrUploadAsync(client, Endpoint, "key",
            Audio with { ArtifactUri = $"alcoler-artifact://session/{i}.mp3" }, default);
        for (var i = 1; i <= 65; i++)
        {
            Assert.Equal($"file-{i}", await Upload(i));
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal("file-65", await Upload(65));
        Assert.Equal("file-66", await Upload(1));
    }

    [Fact]
    public async Task ConcurrentCallersShareOneUploadEvenWhenTheFirstCallerCancels()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opens = 0;
        var audio = Audio with
        {
            OpenRead = async token =>
            {
                Interlocked.Increment(ref opens);
                await release.Task.WaitAsync(token);
                return new SegmentedStream("sample"u8.ToArray(), 2);
            },
        };
        var handler = new RecordingHandler((_, _) => Success());
        using var client = new HttpClient(handler);
        using var stop = new CancellationTokenSource();
        var files = new ResponsesAudioFiles();
        var first = files.GetOrUploadAsync(client, Endpoint, "key", audio, stop.Token).AsTask();
        var others = Enumerable.Range(0, 8).Select(_ => files.GetOrUploadAsync(client, Endpoint, "key", audio, default).AsTask()).ToArray();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        release.SetResult();
        Assert.All(await Task.WhenAll(others), id => Assert.Equal("file-1", id));
        Assert.Equal(1, opens);
        Assert.Contains("\r\n\r\nsample\r\n", Assert.Single(handler.RequestBodies));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            files.GetOrUploadAsync(client, Endpoint, "key", audio, stop.Token).AsTask());
    }

    [Fact]
    public async Task CancellingLastCallerCancelsTheTransferAndAllowsRetry()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new StreamingHandler(async token =>
        {
            if (started.TrySetResult(token))
                await Task.Delay(Timeout.Infinite, token);
            return Success();
        }));
        using var stop = new CancellationTokenSource();
        var files = new ResponsesAudioFiles();
        var first = files.GetOrUploadAsync(client, Endpoint, "key", Audio, stop.Token).AsTask();
        var uploadToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(uploadToken.IsCancellationRequested);
        Assert.Equal("file-1", await files.GetOrUploadAsync(client, Endpoint, "key", Audio, default));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task HttpFailureDoesNotFollowRedirectsExposeBodiesOrCacheFailures(HttpStatusCode status)
    {
        var attempts = 0;
        var handler = new RecordingHandler((_, _) => ++attempts == 1 ? new HttpResponseMessage(status)
        {
            ReasonPhrase = "secret-reason",
            Content = new StringContent("secret-body"),
            Headers = { Location = new Uri("https://other.invalid/secret-path") },
        } : Success());
        using var client = new HttpClient(handler);
        var files = new ResponsesAudioFiles();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            files.GetOrUploadAsync(client, Endpoint, "secret-key", Audio, default).AsTask());
        Assert.Equal(status, error.StatusCode);
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Single(handler.Requests);
        Assert.Equal("file-1", await files.GetOrUploadAsync(client, Endpoint, "secret-key", Audio, default));
    }

    [Theory]
    [InlineData("secret-body")]
    [InlineData("{}")]
    [InlineData("{\"id\":\"file-secret\"}")]
    [InlineData("{\"id\":\"file-secret\",\"expires_at\":null}")]
    [InlineData("{\"id\":\"file-secret\",\"expires_at\":1}")]
    [InlineData("{\"id\":\"file-/secret/path\",\"expires_at\":4102444800}")]
    public async Task RejectsMalformedOrUnconfirmedTemporaryFiles(string body)
    {
        var handler = new RecordingHandler((_, _) => SegmentedStream.ToResponse(body));
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ResponsesAudioFiles().GetOrUploadAsync(client, Endpoint, "secret-key", Audio, default).AsTask());
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task InvalidSourcesFailBeforeSendingWithoutDisclosingLocalPaths()
    {
        var handler = new RecordingHandler((_, _) => Success());
        using var client = new HttpClient(handler);
        var files = new ResponsesAudioFiles();
        InputAudioBlock[] invalid =
        [
            Audio with { OpenRead = _ => throw new IOException("/secret/path.mp3") },
            Audio with { OpenRead = _ => new(new MemoryStream()) },
            Audio with { OpenRead = _ => new(new GeneratedStream(MediaFormats.MaxAudioBytes + 1, true)) },
            Audio with { Base64Data = "" },
            Audio with { Base64Data = "invalid" },
            Audio with { MimeType = "video/mp4" },
            Audio with { MediaInfo = new(1, 0, 0, 0, true) { ByteLength = MediaFormats.MaxAudioBytes + 1 } },
        ];
        foreach (var audio in invalid)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                files.GetOrUploadAsync(client, Endpoint, "secret-key", audio, default).AsTask());
            Assert.DoesNotContain("secret", error.ToString());
        }
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(MediaFormats.MaxAudioBytes)]
    [InlineData(MediaFormats.MaxAudioBytes + 1)]
    public async Task BoundsActualNonSeekableBytesWithoutBufferingTheFile(int length)
    {
        using var client = new HttpClient(new StreamingHandler(_ => Task.FromResult(Success())));
        var stream = new GeneratedStream(length, false);
        var audio = Audio with { OpenRead = _ => new(stream) };
        var upload = new ResponsesAudioFiles().GetOrUploadAsync(client, Endpoint, "key", audio, default);
        if (length == MediaFormats.MaxAudioBytes)
            Assert.Equal("file-1", await upload);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => upload.AsTask());
        Assert.Equal(length, stream.BytesRead);
        Assert.False(stream.CanRead);
    }

    private static HttpResponseMessage Success(int index = 1, TimeProvider? clock = null, int seconds = 3600)
    {
        var expiry = (clock ?? TimeProvider.System).GetUtcNow().AddSeconds(seconds).ToUnixTimeSeconds();
        return SegmentedStream.ToResponse($$"""{"id":"file-{{index}}","expires_at":{{expiry}}}""");
    }

    private sealed class StreamingHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await request.Content!.CopyToAsync(Stream.Null, cancellationToken);
            return await respond(cancellationToken);
        }
    }

    private sealed class GeneratedStream(int length, bool seekable) : MemoryStream
    {
        public int BytesRead { get; private set; }
        public override bool CanSeek => seekable;
        public override long Length => length;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = Math.Min(length - BytesRead, buffer.Length);
            BytesRead += count;
            return ValueTask.FromResult(count);
        }
    }
}
