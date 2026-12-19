using System.Text.Json;
using System.Text.Json.Serialization;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Tools;

namespace Alcoler.Contracts.Models;

public enum CacheControlKind
{
    Ephemeral,
}

public sealed record CacheControl(CacheControlKind Kind = CacheControlKind.Ephemeral);

public sealed record MediaInfo(double DurationSeconds, int Width, int Height, double SourceFps, bool HasAudio)
{
    public long ByteLength { get; init; }
}

public sealed record InputMediaAttachment(string FileName, string MimeType, string? Base64Data = null)
{
    [JsonIgnore] public Func<Stream>? OpenRead { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(InputTextBlock), "text")]
[JsonDerivedType(typeof(InputReasoningBlock), "reasoning")]
[JsonDerivedType(typeof(InputImageBlock), "image")]
[JsonDerivedType(typeof(InputAudioBlock), "audio")]
[JsonDerivedType(typeof(InputVideoReferenceBlock), "video_reference")]
[JsonDerivedType(typeof(InputToolCallBlock), "tool_call")]
[JsonDerivedType(typeof(InputToolResultBlock), "tool_result")]
public abstract record ModelContentBlock;

public sealed record InputTextBlock(string Text) : ModelContentBlock;

public sealed record InputReasoningBlock(
    string Text,
    string? Signature = null,
    string? RedactedData = null,
    string? EncryptedContent = null,
    string? ProviderItemId = null) : ModelContentBlock;

public sealed record InputImageBlock(string MimeType, string Base64Data) : ModelContentBlock;

public sealed record InputAudioBlock(string MimeType, string Base64Data, MediaInfo? MediaInfo = null) : ModelContentBlock
{
    [JsonIgnore] public Func<CancellationToken, ValueTask<Stream?>>? OpenRead { get; init; }
    [JsonIgnore] public string? ArtifactUri { get; init; }
}

public sealed record InputVideoReferenceBlock(string VideoId, string? FileName, MediaInfo? MediaInfo = null) : ModelContentBlock
{
    [JsonIgnore] public Func<CancellationToken, ValueTask<Stream?>>? OpenRead { get; init; }
    [JsonIgnore] public string? ArtifactUri { get; init; }

    public static string IdFor(string uri)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(uri));
        return "clip_" + Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }
}

public sealed record VideoReadOutput(MediaInfo? MediaInfo)
{
    public const string MimeType = "application/vnd.alcoler.video-read+json";
    public const string MetadataTool = "VideoMetadata";
    public const string ReadTool = "VideoRead";
    public const string Unavailable = "[Video segment not available in this request. Read the segment again if needed.]";
    public const int MaxBytes = 16 * 1024 * 1024;

    [JsonIgnore] public Func<CancellationToken, ValueTask<Stream?>>? OpenRead { get; init; }
    [JsonIgnore] public string? ArtifactUri { get; init; }
}

public sealed record InputToolCallBlock(ToolCallId Id, string Name, JsonElement Input) : ModelContentBlock;

public sealed record InputToolResultBlock(
    ToolCallId Id,
    string Content,
    bool IsError = false,
    IReadOnlyList<InputImageBlock>? Images = null,
    IReadOnlyList<InputAudioBlock>? Audio = null,
    VideoReadOutput? VideoOutput = null) : ModelContentBlock;

public sealed record ModelInputMessage(
    MessageRole Role,
    IReadOnlyList<ModelContentBlock> Content,
    CacheControl? CacheControl = null,
    string? ProviderId = null,
    string? ModelId = null);

/// <summary>
/// Session identity for providers that route prefix caching per conversation; the
/// parent id marks subagent sessions so sibling requests can share a cache route.
/// </summary>
public sealed record ModelCacheAffinity(string SessionId, string? ParentSessionId = null);

public sealed record ModelRequest(
    IReadOnlyList<ModelInputMessage> Messages,
    IReadOnlyList<ToolContract> Tools,
    ModelCallOptions Options,
    ModelCacheAffinity? CacheAffinity = null);
