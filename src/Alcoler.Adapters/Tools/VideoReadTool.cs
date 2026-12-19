using System.Text.Json;
using Alcoler.Adapters.Media;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Tools;

namespace Alcoler.Adapters.Tools;

internal sealed class VideoReadTool(bool metadataOnly) : ITool
{
    private readonly Dictionary<string, ToolResultMedia> _segments = new(StringComparer.Ordinal);

    public ToolContract Contract { get; } = new(metadataOnly ? VideoReadOutput.MetadataTool : VideoReadOutput.ReadTool,
        "Inspect a video attached to the current request.", JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { video_id = new { type = "string" } },
            required = new[] { "video_id" },
        }));

    public ToolMetadata Metadata { get; } = new(ReadOnly: true, Destructive: false, ConcurrentSafe: false,
        RequiresUserInteraction: false, SideEffectScope.Session, RiskLevel.Low, NeedsApproval: false,
        AllowedInPlanMode: true, ProviderVisible: false, DefaultTimeoutMs: 90_000);

    public async ValueTask<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var call = context.Input;
        if (!call.TryGetProperty("video_id", out var id) || id.ValueKind != JsonValueKind.String
            || context.VideoSources?.GetValueOrDefault(id.GetString()!) is not { OpenRead: not null } source)
            return ToolExecutionResult.Text("Unknown video ID. Use a video from this request.", isError: true);

        string? temp = null;
        try
        {
            await using var stream = await source.OpenRead(cancellationToken).ConfigureAwait(false);
            if (stream is null) return ToolExecutionResult.Text("This video is no longer available.", isError: true);
            var path = (stream as FileStream)?.Name;
            if (path is null)
            {
                temp = path = Path.GetTempFileName();
                await using var file = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.None, 65536, true);
                await MediaFormats.CopyBoundedAsync(stream, file, "video/mp4", cancellationToken).ConfigureAwait(false);
            }
            var info = source.MediaInfo is { Width: > 0, Height: > 0, DurationSeconds: > 0 } known
                ? known : await MediaDecoder.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
            if (metadataOnly)
                return ToolExecutionResult.Text(JsonSerializer.Serialize(new
                {
                    duration_seconds = info.DurationSeconds, width = info.Width, height = info.Height,
                    source_fps = info.SourceFps, has_audio = info.HasAudio,
                }));

            // The cache holds references, never frames. Reads remain scoped to the authorized source and session.
            var parameters = call.EnumerateObject()
                .Where(p => p.Name is "start_seconds" or "end_seconds" or "frames" or "modalities")
                .OrderBy(p => p.Name, StringComparer.Ordinal).ToDictionary(p => p.Name, p => p.Value);
            var digest = System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parameters));
            var key = context.SessionId.Value + ":" + source.VideoId + ":" + Convert.ToHexString(digest);
            ToolResultMedia? cached;
            lock (_segments) _segments.TryGetValue(key, out cached);
            if (cached is not null && await context.Workspace.ArtifactExistsAsync(cached.ArtifactUri, cancellationToken).ConfigureAwait(false))
                return new ToolExecutionResult([cached]);
            var bytes = await MediaDecoder.ReadVideoBytesAsync(path, info, call, VideoReadOutput.MaxBytes, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(bytes);
            var output = document.RootElement;
            var artifact = await context.Workspace.SaveArtifactAsync(context.SessionId, "segment-" + Guid.NewGuid().ToString("N") + ".json", VideoReadOutput.MimeType,
                bytes, cancellationToken).ConfigureAwait(false);
            var duration = Math.Min(info.DurationSeconds, call.GetProperty("end_seconds").GetDouble()) - call.GetProperty("start_seconds").GetDouble();
            var frames = output.TryGetProperty("frames", out var images) ? images.GetArrayLength() : 0;
            var size = call.TryGetProperty("frames", out var frameSpec) && frameSpec.ValueKind == JsonValueKind.Object
                && frameSpec.TryGetProperty("size", out var dimensions) && dimensions.ValueKind == JsonValueKind.Object ? dimensions : (JsonElement?)null;
            var segment = new MediaInfo(duration, size?.GetProperty("width").GetInt32() ?? info.Width,
                size?.GetProperty("height").GetInt32() ?? info.Height, frames / duration, output.TryGetProperty("audio", out _))
                { ByteLength = bytes.Length };
            var result = new ToolResultMedia(artifact.Uri, artifact.MimeType, artifact.FileName, segment);
            lock (_segments)
            {
                if (_segments.Count >= 8) _segments.Remove(_segments.Keys.First());
                _segments[key] = result;
            }
            return new ToolExecutionResult([result], DisplaySummary: $"{duration:0.###} s, {frames} frames");
        }
        catch (InvalidDataException ex)
        {
            return ToolExecutionResult.Text(ex.Message, isError: true);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return ToolExecutionResult.Text("Unable to read this video. Check the requested range and try a shorter interval.", isError: true);
        }
        finally
        {
            if (temp is not null) File.Delete(temp);
        }
    }
}
