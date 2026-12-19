using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Alcoler.Adapters.Media;
using Alcoler.Adapters.Storage;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Tools;
using Alcoler.Kernel.Context;
using SkiaSharp;

namespace Alcoler.Adapters.Tools;

public sealed class ReadTool : ITool
{
    private const int DefaultMaxLines = 2_000;
    private const int MaxFileSizeBytes = 256 * 1024;
    private const int MaxOutputTokens = 25_000;
    // 85% of the output budget, matching the reference partial-view shrink target.
    private static readonly int PartialViewTokenTarget = (int)Math.Floor(MaxOutputTokens * 0.85);

    private const string FileUnchangedStub =
        "Wasted call \u2014 file unchanged since your last Read. Refer to that earlier tool_result instead.";
    private const string EmptyFileReminder =
        "<system-reminder>Warning: the file exists but the contents are empty.</system-reminder>";

    private static readonly HashSet<string> UnsupportedBinaryExtensions = new(StringComparer.Ordinal)
    {
        ".7z", ".a", ".bin", ".bz2", ".class", ".dll", ".dmg", ".dylib", ".exe",
        ".gz", ".jar", ".o", ".pyc", ".rar", ".so", ".tar", ".tgz", ".wasm", ".zip",
        ".aac", ".aif", ".aiff", ".flac", ".opus", ".wma", ".flv", ".mpg", ".mpeg", ".wmv", ".3gp", ".m2ts",
    };

    public ToolContract Contract { get; } = new(
        "Read",
        """
        Reads a file from the local filesystem.

        - `file_path` must be an absolute path.
        - Reads up to 2000 lines by default.
        - You can optionally specify a line offset and limit (especially handy for long files), but it's recommended to read the whole file by not providing these parameters
        - Results are returned using cat -n format, with line numbers starting at 1
        - Reads images (PNG, JPG, …) and presents them visually.
        - Reads audio (WAV, MP3, M4A, OGG, WebM; up to 100 MiB and 20 minutes). For the whole recording, pass only file_path. Use start_seconds and/or end_seconds for a shorter segment.
        - For raw mono signed 16-bit little-endian .pcm, specify sample_rate in Hz.
        - Reads video (MP4, MOV, MKV, AVI, M4V, WebM; up to 512 MiB) as a video reference. Video and audio slicing require FFmpeg and ffprobe. Line ranges are for text only.
        - Use Read to inspect generated audio and video when verifying playback or rendering.
        - Reading a directory, a missing file, or an empty file returns an error or system reminder rather than content.
        - Do NOT re-read a text file you just edited to verify — Edit/Write would have errored if the change failed, and the harness tracks file state for you.
        """,
        ToolInput.ParseSchema("""
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "type": "object",
          "properties": {
            "file_path": { "type": "string", "description": "The absolute path to the file to read" },
            "offset": { "type": "integer", "minimum": 0, "description": "Text only. The line number to start reading from. Omit to start at the beginning." },
            "limit": { "type": "integer", "minimum": 1, "description": "Text only. The number of lines to read. Omit for the default limit." },
            "sample_rate": { "type": "integer", "minimum": 8000, "maximum": 48000, "description": "Required only for raw mono 16-bit little-endian .pcm files, in Hz." },
            "start_seconds": { "type": "number", "minimum": 0, "description": "Audio only. Start of the segment in seconds, default 0." },
            "end_seconds": { "type": "number", "exclusiveMinimum": 0, "description": "Audio only. End of the segment in seconds, default the end of the file." }
          },
          "required": ["file_path"],
          "additionalProperties": false
        }
        """));

    public ToolMetadata Metadata { get; } = new(
        ReadOnly: true,
        Destructive: false,
        ConcurrentSafe: true,
        RequiresUserInteraction: false,
        SideEffectScope: SideEffectScope.None,
        RiskLevel: RiskLevel.Low,
        NeedsApproval: false,
        AllowedInPlanMode: true);

    public async ValueTask<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var rawPath = ToolInput.String(context.Input, "file_path");
        string path;
        try
        {
            path = context.Workspace.ResolvePath(rawPath);
        }
        catch (Exception ex)
        {
            return ToolExecutionResult.Text(ex.Message, isError: true);
        }

        if (path.EndsWith(".pcm", StringComparison.OrdinalIgnoreCase))
            return await ReadMediaAsync(context, path, "audio/pcm", cancellationToken).ConfigureAwait(false);
        if (context.Input.TryGetProperty("sample_rate", out _))
            return ToolExecutionResult.Text("sample_rate is only for raw .pcm files.", isError: true);
        if (MediaFormats.FromFileName(path) is { } mimeType)
            return await ReadMediaAsync(context, path, mimeType, cancellationToken).ConfigureAwait(false);

        if (context.Input.TryGetProperty("start_seconds", out _) || context.Input.TryGetProperty("end_seconds", out _))
            return ToolExecutionResult.Text("start_seconds and end_seconds are for audio files only.", isError: true);

        if (ImageMimeFromPath(path) is { } imageMime)
            return await ReadImageAsync(context, path, imageMime, cancellationToken).ConfigureAwait(false);

        if (BinaryExtension(path) is { } binaryExtension)
            return ToolExecutionResult.Text(
                $"This tool cannot read binary files. The file appears to be a binary {binaryExtension} file. Please use appropriate tools for binary file analysis.",
                isError: true);

        if (!File.Exists(path))
            return ToolExecutionResult.Text(
                MissingFileSuggestions.CreateMissingFileMessage(path, CurrentDirectory(context)),
                isError: true);

        var info = new FileInfo(path);
        var offset = ToolInput.IntOrNull(context.Input, "offset") ?? 1;
        var startLine = Math.Max(offset, 1);
        var explicitLimit = ToolInput.IntOrNull(context.Input, "limit");
        if (context.FileReads?.FindView(path, offset, explicitLimit) is { CompleteView: true } snapshot
            && snapshot.MatchesCurrent(info.Length, info.LastWriteTimeUtc))
            return ToolExecutionResult.Text(FileUnchangedStub);

        var limit = explicitLimit ?? DefaultMaxLines;

        if (explicitLimit is null && info.Length > MaxFileSizeBytes)
            return ToolExecutionResult.Text(
                $"File content ({FormatFileSize(info.Length)}) exceeds maximum allowed size ({FormatFileSize(MaxFileSizeBytes)}). Use offset and limit parameters to read specific portions of the file, or search for specific content instead of reading the whole file.",
                isError: true);

        var fullRead = explicitLimit is < 0 || explicitLimit is null && offset <= 1;
        string content;
        string[] lines;
        string[] selected;
        int totalLines;
        int selectedLineCount;
        long tokenCount;
        var selectedEnd = 0;
        if (fullRead)
        {
            content = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            lines = SplitNormalizedLines(content);
            selectedEnd = (int)Math.Min((long)startLine - 1 + limit, lines.Length);
            selected = startLine - 1 < lines.Length ? lines[(startLine - 1)..selectedEnd] : [];
            totalLines = lines.Length;
            selectedLineCount = selected.Length;
            tokenCount = EstimateJoinedTokens(selected);
        }
        else
        {
            content = string.Empty;
            (selected, totalLines, selectedLineCount, tokenCount) = await ReadLineRangeAsync(path, startLine, limit, cancellationToken).ConfigureAwait(false);
            lines = [];
        }

        if (selectedLineCount == 0)
        {
            var warning = totalLines == 0
                ? EmptyFileReminder
                : $"<system-reminder>Warning: the file exists but is shorter than the provided offset ({startLine}). The file has {totalLines} lines.</system-reminder>";
            context.FileReads?.RecordReadView(path, completeView: true, offset, explicitLimit,
                startLine == 1 && explicitLimit is null && totalLines == 0 ? FileReadGuards.HashContent(content) : null);
            return ToolExecutionResult.Text(warning);
        }

        if (tokenCount > MaxOutputTokens)
        {
            // The token-cap partial view is reserved for initial whole-file reads; explicit
            // ranges must error so the model narrows its own request.
            if (startLine > 1 || explicitLimit is not null)
                return ToolExecutionResult.Text(
                    $"File content ({tokenCount} tokens) exceeds maximum allowed tokens ({MaxOutputTokens}). Use offset and limit parameters to read specific portions of the file, or search for specific content instead of reading the whole file.",
                    isError: true);
            return RenderPartialView(context, path, lines, selected, tokenCount);
        }

        context.FileReads?.RecordReadView(path, completeView: true, offset, explicitLimit,
            startLine == 1 && explicitLimit is null && selectedEnd >= lines.Length ? FileReadGuards.HashContent(content) : null);
        return ToolExecutionResult.Text(AddLineNumbers(selected, offset == 0 ? 0 : startLine));
    }

    private ToolExecutionResult RenderPartialView(
        ToolExecutionContext context,
        string path,
        string[] lines,
        string[] selected,
        long tokenCount)
    {
        string notice;
        string numbered;
        if (LargestPrefixWithinTokenBudget(selected) is > 0 and var lineCount)
        {
            notice = $"The file is too large to display in full ({tokenCount} estimated tokens, limit {MaxOutputTokens}). "
                + $"Showing a partial view of lines 1-{lineCount} of {lines.Length}. "
                + $"Use Read with offset {lineCount + 1} and limit {DefaultMaxLines} to continue, or use a search tool to find a specific section.";
            numbered = AddLineNumbers(selected[..lineCount], 1);
        }
        else
        {
            var content = string.Join("\n", selected);
            var charCount = LargestCharPrefixWithinTokenBudget(content);
            if (charCount <= 0)
                return ToolExecutionResult.Text(
                    $"File content ({tokenCount} tokens) exceeds maximum allowed tokens ({MaxOutputTokens}). Use offset and limit parameters to read specific portions of the file, or search for specific content instead of reading the whole file.",
                    isError: true);
            notice = $"The file is too large to display in full ({tokenCount} estimated tokens, limit {MaxOutputTokens}). "
                + "Showing a partial view of the first line because the first line alone exceeds the token budget. "
                + "Use Read with a smaller range or use a search tool to find a specific section.";
            numbered = AddLineNumbers([content[..charCount]], 1);
        }

        context.FileReads?.RecordRead(path, completeView: false);
        return ToolExecutionResult.Text($"<system-reminder>{notice}</system-reminder>\n\n{numbered}");
    }

    private static string CurrentDirectory(ToolExecutionContext context) =>
        context.Shell?.CurrentDirectory ?? context.WorkspaceRoot;

    private static async ValueTask<ToolExecutionResult> ReadMediaAsync(
        ToolExecutionContext context, string path, string mimeType, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return ToolExecutionResult.Text(
                MissingFileSuggestions.CreateMissingFileMessage(path, CurrentDirectory(context)), isError: true);
        if (context.Input.TryGetProperty("offset", out _) || context.Input.TryGetProperty("limit", out _))
            return ToolExecutionResult.Text("offset and limit are for text files only.", isError: true);

        try
        {
            var start = Seconds(context.Input, "start_seconds");
            var end = Seconds(context.Input, "end_seconds");
            var fileName = Path.GetFileName(path);
            ArtifactReference artifact;
            if (mimeType == "audio/pcm")
            {
                if (!context.Input.TryGetProperty("sample_rate", out var rate) || rate.ValueKind != JsonValueKind.Number
                    || !rate.TryGetInt32(out var hz) || hz is < 8000 or > 48000)
                    throw new InvalidDataException("Specify sample_rate (8000 to 48000 Hz) for mono 16-bit little-endian PCM.");
                await using var raw = File.OpenRead(path);
                var duration = raw.Length / (2d * hz);
                var from = start ?? 0;
                var until = end ?? duration;
                if ((raw.Length & 1) != 0 || until > duration || until <= from || until - from > MediaFormats.MaxAudioSeconds)
                    throw new InvalidDataException("Invalid 16-bit PCM data or range. Choose up to 20 minutes within the file.");
                var first = (long)Math.Round(from * hz);
                var samples = (int)(Math.Round(until * hz) - first);
                if (samples <= 0 || 2 * samples + 44 > MediaFormats.MaxAudioBytes)
                    throw new InvalidDataException("Select a nonempty PCM segment under 100 MiB.");
                var bytes = new byte[44 + samples * 2];
                using var source = new MemoryStream(bytes);
                MediaDecoder.WriteMonoPcmHeader(source, samples, hz);
                raw.Position = 2 * first;
                await raw.ReadExactlyAsync(bytes.AsMemory(44), cancellationToken).ConfigureAwait(false);
                source.Position = 0;
                artifact = await context.Workspace.ImportMediaAsync(context.SessionId, Path.ChangeExtension(fileName, ".wav"),
                    "audio/wav", source, cancellationToken).ConfigureAwait(false);
            }
            else if (start is null && end is null)
            {
                await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                artifact = await context.Workspace.ImportMediaAsync(context.SessionId, fileName, mimeType, source, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                var clip = await ReadAudioSegmentAsync(path, mimeType, start ?? 0, end, cancellationToken).ConfigureAwait(false);
                using var source = new MemoryStream(clip, writable: false);
                artifact = await context.Workspace.ImportMediaAsync(context.SessionId, Path.ChangeExtension(fileName, ".wav"),
                    "audio/wav", source, cancellationToken).ConfigureAwait(false);
            }
            return new ToolExecutionResult([new ToolResultMedia(artifact.Uri, artifact.MimeType, artifact.FileName, artifact.MediaInfo)]);
        }
        catch (InvalidDataException ex)
        {
            return ToolExecutionResult.Text(ex.Message, isError: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return ToolExecutionResult.Text("Unable to read or decode the media file.", isError: true);
        }
    }

    private static double? Seconds(JsonElement input, string name)
    {
        if (!input.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var seconds)
            || !double.IsFinite(seconds) || seconds < 0)
            throw new InvalidDataException($"{name} must be a finite, non-negative number.");
        return seconds;
    }

    private static async Task<byte[]> ReadAudioSegmentAsync(
        string path, string mimeType, double start, double? end, CancellationToken cancellationToken)
    {
        if (mimeType != "video/webm" && !mimeType.StartsWith("audio/", StringComparison.Ordinal))
            throw new InvalidDataException("start_seconds and end_seconds are for audio files only.");
        if (end <= start)
            throw new InvalidDataException("end_seconds must be greater than start_seconds.");
        if (!MediaDecoder.IsAvailable)
            throw new InvalidDataException("Reading an audio segment requires an available media decoder.");
        var (type, info) = await MediaFile.InspectAsync(path, mimeType, cancellationToken, forAudioSlice: true).ConfigureAwait(false);
        if (!type.StartsWith("audio/", StringComparison.Ordinal))
            throw new InvalidDataException("start_seconds and end_seconds are for audio files only.");
        var stop = end ?? info.DurationSeconds;
        if (stop <= start || info.DurationSeconds > 0 && stop > info.DurationSeconds)
            throw new InvalidDataException("The requested range is outside the audio file. Specify a valid start_seconds and end_seconds.");
        if (stop - start > MediaFormats.MaxAudioSeconds)
            throw new InvalidDataException("Audio segments must be at most 20 minutes long.");
        return await MediaDecoder.ExtractAudioAsync(path, start, stop, cancellationToken).ConfigureAwait(false);
    }

    private const int ReadImageMaxInputBytes = 20 * 1024 * 1024;
    // Original bytes pass through untouched within these caps; they sit at or below the
    // strictest mainstream vision-API limits (dimension 8000, ~5 MB payload), so no
    // per-model branching is needed.
    private const int ReadImageMaxPayloadBytes = 5 * 1024 * 1024;
    private const int ReadImageMaxDimension = 8_192;
    private const long ReadImageMaxPixels = 16_777_216;
    private static readonly int[] FallbackEdges = [4_096, 3_072, 2_048, 1_536, 1_024, 768, 512];
    private static readonly int[] FallbackJpegQualities = [90, 75, 50];

    private static async ValueTask<ToolExecutionResult> ReadImageAsync(
        ToolExecutionContext context, string path, string mimeType, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return ToolExecutionResult.Text(
                MissingFileSuggestions.CreateMissingFileMessage(path, CurrentDirectory(context)), isError: true);

        var info = new FileInfo(path);
        if (info.Length > ReadImageMaxInputBytes)
            return ToolExecutionResult.Text(
                $"Image file is too large ({FormatFileSize(info.Length)}). Image reads are capped at {FormatFileSize(ReadImageMaxInputBytes)}.",
                isError: true);

        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        if (bytes.Length == 0)
            return ToolExecutionResult.Text("Image file is empty (0 bytes)", isError: true);
        try
        {
            (bytes, mimeType) = PrepareImage(bytes, mimeType, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return ToolExecutionResult.Text(ex.Message, isError: true);
        }
        var fileName = mimeType == "image/jpeg" && ImageMimeFromPath(path) != mimeType
            ? Path.ChangeExtension(Path.GetFileName(path), ".jpg") : Path.GetFileName(path);
        var artifact = await context.Workspace.SaveArtifactAsync(
            context.SessionId, fileName, mimeType, bytes, cancellationToken).ConfigureAwait(false);
        return new ToolExecutionResult([new ToolResultMedia(artifact.Uri, artifact.MimeType, artifact.FileName)]);
    }

    private static (byte[] Bytes, string Mime) PrepareImage(byte[] input, string mime, CancellationToken token)
    {
        using var data = SKData.CreateCopy(input);
        using var codec = SKCodec.Create(data);
        if (codec is null)
            throw new InvalidOperationException("Unable to decode image data");
        var info = codec.Info;
        mime = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => "image/jpeg",
            SKEncodedImageFormat.Png => "image/png",
            SKEncodedImageFormat.Gif => "image/gif",
            SKEncodedImageFormat.Webp => "image/webp",
            _ => mime,
        };
        if (FitsImageBudget(info.Width, info.Height) && input.Length <= ReadImageMaxPayloadBytes)
            return (input, mime);
        var scale = Math.Min(1.0, ReadImageMaxDimension / (double)Math.Max(info.Width, info.Height));
        scale = Math.Min(scale, Math.Sqrt(ReadImageMaxPixels / (double)((long)info.Width * info.Height)));
        var desired = codec.GetScaledDimensions((float)scale);
        using var decoded = new SKBitmap(new SKImageInfo(desired.Width, desired.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var result = codec.GetPixels(decoded.Info, decoded.GetPixels());
        if (result != SKCodecResult.Success)
            throw new InvalidOperationException("Unable to decode image data");
        token.ThrowIfCancellationRequested();
        foreach (var edge in FallbackEdges)
        {
            token.ThrowIfCancellationRequested();
            var ratio = Math.Min(1, edge / (double)Math.Max(decoded.Width, decoded.Height));
            var width = Math.Max(1, (int)Math.Round(decoded.Width * ratio));
            var height = Math.Max(1, (int)Math.Round(decoded.Height * ratio));
            using var frame = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(frame))
            {
                canvas.Clear(SKColors.Transparent);
                if (ratio >= 1)
                    canvas.DrawBitmap(decoded, 0, 0);
                else
                {
                    using var resized = decoded.Resize(new SKImageInfo(width, height), SKFilterQuality.High);
                    if (resized is null)
                        throw new InvalidOperationException("Unable to resize image data");
                    canvas.DrawBitmap(resized, 0, 0);
                }
            }
            using var frameImage = SKImage.FromBitmap(frame);
            using var png = frameImage.Encode(SKEncodedImageFormat.Png, 100);
            if (png is not null && png.Size <= ReadImageMaxPayloadBytes)
                return (png.ToArray(), "image/png");
            using var opaque = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using (var canvas = new SKCanvas(opaque))
            {
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(frame, 0, 0);
            }
            using var flatImage = SKImage.FromBitmap(opaque);
            foreach (var quality in FallbackJpegQualities)
            {
                token.ThrowIfCancellationRequested();
                using var encoded = flatImage.Encode(SKEncodedImageFormat.Jpeg, quality);
                if (encoded is not null && encoded.Size <= ReadImageMaxPayloadBytes)
                    return (encoded.ToArray(), "image/jpeg");
            }
        }
        throw new InvalidOperationException($"Unable to compress image ({input.Length} bytes) within the requested model image budget");
    }

    private static bool FitsImageBudget(int width, int height) =>
        Math.Max(width, height) <= ReadImageMaxDimension && (long)width * height <= ReadImageMaxPixels;

    private static string? ImageMimeFromPath(string path)
    {
        var extension = Path.GetExtension(path.AsSpan());
        if (Matches(extension, ".jpg") || Matches(extension, ".jpeg")) return "image/jpeg";
        if (Matches(extension, ".png")) return "image/png";
        if (Matches(extension, ".gif")) return "image/gif";
        if (Matches(extension, ".webp")) return "image/webp";
        return null;

        static bool Matches(ReadOnlySpan<char> extension, string candidate) =>
            extension.Equals(candidate, StringComparison.OrdinalIgnoreCase);
    }

    private static string? BinaryExtension(string path)
    {
        var name = Path.GetFileName(path);
        var dotIndex = name.LastIndexOf('.');
        if (dotIndex <= 0)
            return null;
        var extension = name[dotIndex..].ToLowerInvariant();
        return UnsupportedBinaryExtensions.Contains(extension) ? extension : null;
    }

    private static string AddLineNumbers(IReadOnlyList<string> lines, int startLine)
    {
        if (lines.Count == 0)
            return string.Empty;
        var builder = new StringBuilder();
        for (var index = 0; index < lines.Count; index++)
        {
            if (index > 0)
                builder.Append('\n');
            builder.Append(startLine + index).Append('\t').Append(lines[index]);
        }
        return builder.ToString();
    }

    private static int LargestPrefixWithinTokenBudget(string[] lines)
    {
        var weightedPrefix = new int[lines.Length + 1];
        for (var index = 0; index < lines.Length; index++)
            weightedPrefix[index + 1] = weightedPrefix[index] + (index == 0 ? 0 : 1) + WeightedLength(lines[index]);
        var low = 0;
        var high = lines.Length;
        while (low < high)
        {
            var mid = (int)Math.Ceiling((low + (double)high) / 2);
            if ((weightedPrefix[mid] + 2) / 3 <= PartialViewTokenTarget)
                low = mid;
            else
                high = mid - 1;
        }
        return low;
    }

    private static int LargestCharPrefixWithinTokenBudget(string content)
    {
        var low = 0;
        var high = content.Length;
        while (low < high)
        {
            var mid = (int)Math.Ceiling((low + (double)high) / 2);
            if ((WeightedLength(content.AsSpan(0, mid)) + 2) / 3 <= PartialViewTokenTarget)
                low = mid;
            else
                high = mid - 1;
        }
        return low;
    }

    // Must match TokenEstimator.EstimateTokens: CJK ideographs weigh 2, everything else 1.
    private static int WeightedLength(ReadOnlySpan<char> text)
    {
        var weighted = 0;
        foreach (var c in text)
            weighted += c is >= '\u4E00' and <= '\u9FFF' ? 2 : 1;
        return weighted;
    }

    private static int EstimateJoinedTokens(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
            return 0;
        var weighted = lines.Count - 1;
        foreach (var line in lines)
            weighted += WeightedLength(line);
        return (weighted + 2) / 3;
    }

    // Same line sequence as NormalizeLineEndings(content).Split('\n') without the whole-file copy.
    private static string[] SplitNormalizedLines(string content)
    {
        if (content.Length == 0)
            return [];
        var lines = new List<string>();
        var start = 0;
        for (var index = 0; index < content.Length; index++)
        {
            if (content[index] != '\n')
                continue;
            var end = index;
            if (end > start && content[end - 1] == '\r')
                end--;
            lines.Add(content[start..end]);
            start = index + 1;
        }
        lines.Add(content[start..]);
        return lines.ToArray();
    }

    private static async ValueTask<(string[] Lines, int TotalLines, int SelectedLineCount, long TokenCount)> ReadLineRangeAsync(
        string path,
        int startLine,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096);
        return await ReadLineRangeAsync(reader, startLine, limit, cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<(string[] Lines, int TotalLines, int SelectedLineCount, long TokenCount)> ReadLineRangeAsync(
        TextReader reader,
        int startLine,
        int limit,
        CancellationToken cancellationToken)
    {
        var chars = ArrayPool<char>.Shared.Rent(4096);
        var selection = new RangeSelection();
        var lineNumber = 0;
        var anyContent = false;
        var pendingCarriageReturn = false;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(chars.AsMemory(0, 4096), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                cancellationToken.ThrowIfCancellationRequested();
                anyContent = true;
                for (var index = 0; index < read; index++)
                {
                    var c = chars[index];
                    var isSelected = lineNumber + 1 >= startLine && selection.Count < limit;
                    if (c == '\n')
                    {
                        if (isSelected)
                            selection.EndLine();
                        pendingCarriageReturn = false;
                        lineNumber++;
                        if (limit > 0 && selection.Count == limit)
                            return (selection.ToArray(), -1, selection.Count, selection.TokenCount);
                        continue;
                    }
                    if (!isSelected)
                        continue;
                    if (pendingCarriageReturn)
                        selection.Append('\r');
                    pendingCarriageReturn = c == '\r';
                    if (!pendingCarriageReturn)
                        selection.Append(c);
                }
            }
            if (anyContent)
            {
                lineNumber++;
                if (lineNumber >= startLine && selection.Count < limit)
                {
                    if (pendingCarriageReturn)
                        selection.Append('\r');
                    selection.EndLine();
                }
            }
            return (selection.ToArray(), lineNumber, selection.Count, selection.TokenCount);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
        }
    }

    private sealed class RangeSelection
    {
        private readonly List<string> _lines = [];
        private readonly StringBuilder _line = new();
        private long _weightedLength;
        private bool _overBudget;

        public int Count { get; private set; }
        public long TokenCount => (_weightedLength + 2) / 3;

        public void Append(char value)
        {
            _weightedLength += value is >= '\u4E00' and <= '\u9FFF' ? 2 : 1;
            CheckBudget();
            if (!_overBudget)
                _line.Append(value);
        }

        public void EndLine()
        {
            if (Count > 0)
                _weightedLength++;
            Count++;
            CheckBudget();
            if (!_overBudget)
                _lines.Add(_line.ToString());
            _line.Clear();
        }

        public string[] ToArray() => _lines.ToArray();

        private void CheckBudget()
        {
            if (_overBudget || _weightedLength <= MaxOutputTokens * 3L)
                return;
            _overBudget = true;
            _lines.Clear();
            _line.Clear();
        }
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes}B";
        if (bytes < 1024 * 1024)
            return $"{FormatUnit(bytes / 1024.0)}KB";
        return $"{FormatUnit(bytes / (1024.0 * 1024))}MB";
    }

    private static string FormatUnit(double value) =>
        value == Math.Floor(value)
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.#", CultureInfo.InvariantCulture);
}
