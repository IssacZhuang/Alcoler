using System.Buffers.Text;
using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Alcoler.Remote;

internal static class CommandUpload
{
    private const int MaxCommandBytes = 30_000_000;
    private const long MaxRequestBytes = MediaFormats.MaxVideoBytes + MaxCommandBytes + 256 * 1024;

    public static MultipartReader? OpenMultipart(HttpContext context)
    {
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type)
            || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return null;
        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 128)
            throw new InvalidDataException("Invalid multipart boundary.");
        if (context.Request.ContentLength > MaxRequestBytes)
            throw TooLarge();
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxRequestBytes;
        return new MultipartReader(boundary, context.Request.Body) { BodyLengthLimit = MaxCommandBytes };
    }

    public static async Task<SendTextCommand> BindAsync(
        HttpContext context, MultipartReader reader, SendTextCommand send, CancellationToken cancellationToken)
    {
        var count = send.Images?.Count ?? 0;
        if (count >= MediaFormats.MaxCount)
            throw TooLarge();
        long remaining = MediaFormats.MaxVideoBytes;
        foreach (var image in send.Images ?? [])
        {
            if (image is null || !Base64.IsValid(image.Base64Data, out var length) || length == 0)
                throw new InvalidDataException("Invalid image data.");
            remaining -= length;
        }

        var uploads = new List<InputMediaAttachment>();
        reader.BodyLengthLimit = null;
        while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
        {
            if (section.AsFileSection() is not { Name: "media" } file)
                throw new InvalidDataException("Expected a media file.");
            if (++count > MediaFormats.MaxCount)
                throw TooLarge();
            var mime = ResolveMimeType(file.FileName, section.ContentType);
            var upload = await BufferAsync(context, section.Body, file.FileName, mime, remaining, cancellationToken);
            remaining -= upload.Length;
            uploads.Add(new InputMediaAttachment(file.FileName, mime) { OpenRead = upload.OpenReadStream });
        }
        if (uploads.Count == 0)
            throw new InvalidDataException("No media files.");
        return send with { Media = uploads };
    }

    internal static async Task<FormFile> BufferAsync(HttpContext context, Stream body, string fileName,
        string mimeType, long remaining, CancellationToken cancellationToken)
    {
        var limit = Math.Min(remaining, MediaFormats.MaxBytes(mimeType));
        // The kernel opens each file during submission. ASP.NET owns the spill file until the response completes.
        var buffer = new FileBufferingReadStream(body, memoryThreshold: 64 * 1024);
        context.Response.RegisterForDisposeAsync(buffer);
        try
        {
            await buffer.DrainAsync(limit, cancellationToken);
        }
        catch (InvalidDataException) when (buffer.Length > limit)
        {
            throw TooLarge();
        }
        if (buffer.Length == 0)
            throw new InvalidDataException("Empty media file.");
        return new FormFile(buffer, 0, buffer.Length, "media", fileName);
    }

    private static string ResolveMimeType(string fileName, string? contentType)
    {
        var mime = string.IsNullOrWhiteSpace(contentType) || contentType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)
            ? MediaFormats.FromFileName(fileName) : MediaFormats.CanonicalMimeType(contentType);
        try
        {
            return MediaFormats.ValidateDeclaration(fileName, mime ?? "");
        }
        catch (InvalidDataException error)
        {
            throw new BadHttpRequestException(error.Message, StatusCodes.Status415UnsupportedMediaType);
        }
    }

    private static BadHttpRequestException TooLarge() => new("Upload limit exceeded.", StatusCodes.Status413PayloadTooLarge);
}
