using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Text.Json;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Tools;

namespace Alcoler.Adapters.Mcp;

public sealed class McpTool : ITool
{
    internal static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(120);

    // MCP buffers a whole JSON response, including Base64, before media can be imported.
    private static readonly int MaxAudioBytesPerCall = Math.Min(MediaFormats.MaxAudioBytes, 8 * 1024 * 1024);
    private static readonly ToolResultText OmittedAudio = new("[MCP audio omitted: invalid, unsupported, or over the limit.]");

    private static readonly JsonElement PermissiveSchema =
        JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

    private readonly McpServerConnection _connection;
    private readonly string _remoteName;
    private readonly TimeSpan _callTimeout;

    internal McpTool(McpServerConnection connection, McpToolDefinition definition, TimeSpan? callTimeout = null)
    {
        _connection = connection;
        _remoteName = definition.Name!;
        _callTimeout = callTimeout ?? DefaultCallTimeout;
        // Tool names are prefixed "{serverName}_{toolName}" because model providers restrict tool names to letters, digits, '_' and '-'.
        Contract = new ToolContract(
            $"{connection.ServerName}_{_remoteName}",
            definition.Description ?? string.Empty,
            definition.InputSchema is { ValueKind: JsonValueKind.Object } schema ? schema : PermissiveSchema,
            ToolSource.Mcp);
        Metadata = BuildMetadata(definition.Annotations, (int)_callTimeout.TotalMilliseconds);
    }

    public ToolContract Contract { get; }

    public ToolMetadata Metadata { get; }

    public async ValueTask<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (context.Input.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return ToolExecutionResult.Text($"MCP tool '{Contract.Name}' arguments must be a JSON object.", isError: true);
        if (context.Input.ValueKind is not JsonValueKind.Object)
            return ToolExecutionResult.Text($"MCP tool '{Contract.Name}' arguments must be a JSON object.", isError: true);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_callTimeout);
        try
        {
            var outcome = await _connection.CallToolAsync(_remoteName, context.Input, timeoutCts.Token).ConfigureAwait(false);
            return await BuildResultAsync(outcome, context, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ToolExecutionResult.Text(
                $"MCP tool '{Contract.Name}' timed out after {_callTimeout.TotalSeconds:0.#}s.",
                isError: true);
        }
        catch (McpProtocolException ex)
        {
            return ToolExecutionResult.Text(ex.Message, isError: true);
        }
        catch (ObjectDisposedException)
        {
            return ToolExecutionResult.Text(
                $"MCP server '{_connection.ServerName}' is no longer connected; tool '{Contract.Name}' cannot run.",
                isError: true);
        }
    }

    private static async ValueTask<ToolExecutionResult> BuildResultAsync(
        McpToolCallOutcome outcome, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (outcome.Parts.Count == 0)
            return ToolExecutionResult.Text("", isError: outcome.IsError);

        var blocks = new List<ToolResultBlock>(outcome.Parts.Count);
        var remainingBytes = MaxAudioBytesPerCall;
        var audioCount = 0;
        foreach (var part in outcome.Parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (part.Type == "text")
            {
                blocks.Add(new ToolResultText(part.Text!));
                continue;
            }
            if (++audioCount > MediaFormats.MaxCount)
            {
                if (audioCount == MediaFormats.MaxCount + 1)
                    blocks.Add(new ToolResultText("[Additional MCP audio omitted: count limit reached.]"));
                continue;
            }
            if (DecodeAudio(part, remainingBytes) is not { } audio)
            {
                blocks.Add(OmittedAudio);
                continue;
            }

            remainingBytes -= audio.Bytes.Length;
            var fileName = $"mcp-audio-{audioCount}.{MediaFormats.Extension(audio.MimeType)}";
            using var source = new MemoryStream(audio.Bytes, writable: false);
            try
            {
                var artifact = await context.Workspace.ImportMediaAsync(
                    context.SessionId, fileName, audio.MimeType, source, cancellationToken).ConfigureAwait(false);
                blocks.Add(new ToolResultMedia(artifact.Uri, artifact.MimeType, artifact.FileName, artifact.MediaInfo));
            }
            catch (InvalidDataException)
            {
                blocks.Add(OmittedAudio);
            }
        }
        return new ToolExecutionResult(blocks, outcome.IsError);
    }

    internal static (string MimeType, byte[] Bytes)? DecodeAudio(McpContentPart part, int remainingBytes)
    {
        if (remainingBytes <= 0 || part.Data.ValueKind != JsonValueKind.String)
            return null;
        var mimeType = MediaFormats.CanonicalMimeType(StringValue(part.MimeType));
        if (mimeType is null && part.MimeType.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            return null;

        var data = StringValue(part.Data).AsSpan();
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            const string marker = ";base64";
            var comma = data.IndexOf(',');
            if (comma is <= 5 or > 256)
                return null;
            var header = data[5..comma];
            if (!header.EndsWith(marker, StringComparison.OrdinalIgnoreCase)
                || !MediaTypeHeaderValue.TryParse(header[..^marker.Length].ToString(), out var mediaType)
                || mediaType.Parameters.Any(parameter => string.IsNullOrEmpty(parameter.Value)))
                return null;
            var urlType = MediaFormats.CanonicalMimeType(mediaType.MediaType);
            if (mimeType is not null && mimeType != urlType)
                return null;
            mimeType = urlType;
            data = data[(comma + 1)..];
        }

        if (mimeType is null || !mimeType.StartsWith("audio/", StringComparison.Ordinal)
            || data.Length > (remainingBytes + 2) / 3 * 4
            || !Base64.IsValid(data, out var length) || length == 0 || length > remainingBytes)
            return null;
        var bytes = new byte[length];
        return Convert.TryFromBase64Chars(data, bytes, out _) ? (mimeType, bytes) : null;
    }

    private static string? StringValue(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return element.GetString();
        }
        catch (InvalidOperationException)
        {
            // JsonElement defers validation of escaped surrogate pairs until GetString.
            return null;
        }
    }

    internal static ToolMetadata BuildMetadata(McpToolAnnotations? annotations, int defaultTimeoutMs)
    {
        if (annotations?.ReadOnlyHint == true)
        {
            return new ToolMetadata(
                ReadOnly: true,
                Destructive: false,
                ConcurrentSafe: true,
                RequiresUserInteraction: false,
                SideEffectScope: SideEffectScope.None,
                RiskLevel: RiskLevel.Low,
                NeedsApproval: false,
                AllowedInPlanMode: true,
                DefaultTimeoutMs: defaultTimeoutMs);
        }
        // Unannotated remote tools cannot be proven safe, so approval stays required.
        var destructive = annotations?.DestructiveHint == true;
        return new ToolMetadata(
            ReadOnly: false,
            Destructive: destructive,
            ConcurrentSafe: annotations?.IdempotentHint == true,
            RequiresUserInteraction: false,
            SideEffectScope: SideEffectScope.System,
            RiskLevel: destructive ? RiskLevel.High : RiskLevel.Medium,
            NeedsApproval: true,
            AllowedInPlanMode: !destructive,
            DefaultTimeoutMs: defaultTimeoutMs);
    }
}
