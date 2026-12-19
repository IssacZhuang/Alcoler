using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Alcoler.Contracts.Models;

namespace Alcoler.Adapters.Models;

internal sealed class ResponsesAudioFiles(TimeProvider? clock = null)
{
    private const int Capacity = 64;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<Key, Uploaded> _files = [];
    private readonly Dictionary<Key, Pending> _pending = [];

    private readonly record struct Key(string Origin, string CredentialHash, string ArtifactUri);
    private readonly record struct Uploaded(string Id, DateTimeOffset ReuseUntil);

    private sealed class Pending(CancellationTokenSource cancellation, Func<Task<Uploaded>> start)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Lazy<Task<Uploaded>> Upload { get; } = new(start);
        public int Waiters;
    }

    internal async ValueTask<string> GetOrUploadAsync(
        HttpClient httpClient, Uri filesEndpoint, string apiKey, InputAudioBlock audio, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(apiKey) || !filesEndpoint.IsAbsoluteUri || filesEndpoint.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("OpenAI audio uploads require an API key and HTTPS.");
        if (audio.MediaInfo?.ByteLength > MediaFormats.MaxAudioBytes)
            throw new InvalidDataException("Audio exceeds the 100 MiB upload limit.");

        // Only an immutable artifact URI identifies the owning session. Identical bytes do not.
        if (string.IsNullOrWhiteSpace(audio.ArtifactUri))
            return (await UploadAsync(httpClient, filesEndpoint, apiKey, audio, cancellationToken).ConfigureAwait(false)).Id;

        var key = new Key(filesEndpoint.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped),
            Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(apiKey.AsSpan()))), audio.ArtifactUri);
        Pending pending;
        lock (_files)
        {
            if (_files.TryGetValue(key, out var file) && file.ReuseUntil > _clock.GetUtcNow())
                return file.Id;
            _files.Remove(key);
            if (!_pending.TryGetValue(key, out pending!))
            {
                if (_pending.Count >= Capacity)
                    throw new InvalidOperationException("Too many concurrent OpenAI audio uploads.");
                var stop = new CancellationTokenSource();
                pending = new Pending(stop, () => UploadAsync(httpClient, filesEndpoint, apiKey, audio, stop.Token));
                _pending.Add(key, pending);
            }
            pending.Waiters++;
        }

        var task = pending.Upload.Value;
        try
        {
            return (await task.WaitAsync(cancellationToken).ConfigureAwait(false)).Id;
        }
        finally
        {
            bool last;
            lock (_files)
            {
                last = --pending.Waiters == 0;
                if (last)
                {
                    _pending.Remove(key);
                    if (task.IsCompletedSuccessfully)
                    {
                        if (_files.Count >= Capacity)
                            _files.Remove(_files.MinBy(pair => pair.Value.ReuseUntil).Key);
                        _files.Add(key, task.Result);
                    }
                }
            }
            if (last)
            {
                using var stop = pending.Cancellation;
                if (!task.IsCompleted)
                {
                    await stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
        }
    }

    private async Task<Uploaded> UploadAsync(
        HttpClient httpClient, Uri filesEndpoint, string apiKey, InputAudioBlock audio, CancellationToken cancellationToken)
    {
        var mime = MediaFormats.CanonicalMimeType(audio.MimeType);
        if (mime is null || !mime.StartsWith("audio/", StringComparison.Ordinal) || MediaFormats.Extension(mime) is not { } extension)
            throw new InvalidDataException("Unsupported audio type for OpenAI upload.");

        string? id;
        long expiresAt;
        try
        {
            await using var source = (audio.OpenRead is null ? null : await audio.OpenRead(cancellationToken).ConfigureAwait(false))
                ?? Decode(audio.Base64Data);
            long? length = source.CanSeek ? source.Length - source.Position : null;
            if (!source.CanRead || length is <= 0 or > MediaFormats.MaxAudioBytes)
                throw new InvalidDataException();

            using var request = new HttpRequestMessage(HttpMethod.Post, filesEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            var form = new MultipartFormDataContent();
            request.Content = form;
            form.Add(new StringContent("user_data"), "purpose");
            form.Add(new StringContent("created_at"), "expires_after[anchor]");
            form.Add(new StringContent("3600"), "expires_after[seconds]");
            var content = new AudioContent(source, length, mime, request, filesEndpoint);
            content.Headers.ContentType = new MediaTypeHeaderValue(mime);
            form.Add(content, "file", $"audio.{extension}");

            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (request.RequestUri != filesEndpoint)
                throw new HttpRequestException();
            await response.Content.LoadIntoBufferAsync(64 * 1024, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
            var root = document.RootElement;
            id = root.GetProperty("id").GetString();
            expiresAt = root.TryGetProperty("expires_at", out var expiry) && expiry.ValueKind == JsonValueKind.Number
                && expiry.TryGetInt64(out var seconds) ? seconds : 0;
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw ex switch
            {
                HttpRequestException { StatusCode: { } status } =>
                    new HttpRequestException($"OpenAI audio upload failed (HTTP {(int)status}).", null, status),
                HttpRequestException => new HttpRequestException("OpenAI audio upload failed."),
                OperationCanceledException or TimeoutException => new TimeoutException("OpenAI audio upload timed out."),
                InvalidDataException => new InvalidDataException("Audio must be readable, nonempty and at most 100 MiB."),
                _ => new InvalidDataException("Unable to read the audio or the OpenAI upload response."),
            };
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (id is not { Length: > 5 and <= 256 } || !id.StartsWith("file-", StringComparison.Ordinal)
            || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new InvalidDataException("OpenAI returned an invalid audio file ID.");
        var now = _clock.GetUtcNow();
        if (expiresAt <= now.ToUnixTimeSeconds() || expiresAt > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            throw new InvalidDataException("OpenAI did not confirm audio file expiration. Check your OpenAI files.");
        var expiryTime = DateTimeOffset.FromUnixTimeSeconds(expiresAt);
        var reuseUntil = now.AddMinutes(50);
        return new Uploaded(id, expiryTime < reuseUntil ? expiryTime : reuseUntil);
    }

    private static Stream Decode(string data)
    {
        if (data.Length > (MediaFormats.MaxAudioBytes + 2) / 3 * 4 || !Base64.IsValid(data, out var length)
            || length is 0 or > MediaFormats.MaxAudioBytes)
            throw new InvalidDataException();
        return new MemoryStream(Convert.FromBase64String(data), writable: false);
    }

    private sealed class AudioContent(Stream source, long? length, string mime, HttpRequestMessage request, Uri endpoint) : HttpContent
    {
        protected override bool TryComputeLength(out long size)
        {
            size = length.GetValueOrDefault();
            return length.HasValue;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            if (request.RequestUri != endpoint)
                throw new HttpRequestException();
            return MediaFormats.CopyBoundedAsync(source, stream, mime, cancellationToken).AsTask();
        }
    }
}
