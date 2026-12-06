using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using SyncedNotes.Data;
using SyncedNotes.Infrastructure;
using SyncedNotes.Services;
using SyncedNotes.Sync;

namespace SyncedNotes.Endpoints;

/// <summary>Sync, attachments (images and other files) and export for the signed-in (and unlocked) browser session.</summary>
public static class NoteEndpoints
{
    public const long MaxAttachmentBytes = 15 * 1024 * 1024;

    public static void MapNoteEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api")
            .RequireAuthorization()
            .AddEndpointFilter<AntiCsrfHeaderFilter>()
            .AddEndpointFilter<RequireActiveSessionFilter>()
            .WithTags("Notes");

        api.MapGet("/sync", (long? since, int? limit, ClaimsPrincipal principal, SyncService sync, CancellationToken ct) =>
            sync.PullAsync(principal.GetUserId(), since ?? 0, limit, ct));

        api.MapPost("/sync", async (SyncPushRequest request, ClaimsPrincipal principal, SyncService sync, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await sync.PushAsync(principal.GetUserId(), request, ct));
            }
            catch (SyncValidationException ex)
            {
                return ApiProblems.BadRequest("The changes couldn't be synced.", ex.Message);
            }
        }).WithMetadata(new RequestSizeLimitAttribute(64 * 1024 * 1024));

        api.MapPut("/attachments/{id:guid}", UploadAttachmentAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxAttachmentBytes + 1024));

        api.MapGet("/export", async (ClaimsPrincipal principal, ExportService export, CancellationToken ct) =>
        {
            var stream = await export.CreateZipAsync(principal.GetUserId(), ct);
            return Results.File(stream, "application/zip",
                $"SyncedNotes-{DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}.zip");
        });

        // Attachments are referenced from Markdown as /attachments/{id}, so they live outside /api.
        app.MapGet("/attachments/{id:guid}", DownloadAttachmentAsync)
            .RequireAuthorization()
            .AddEndpointFilter<RequireActiveSessionFilter>()
            .WithTags("Notes");
    }

    private static async Task<IResult> UploadAttachmentAsync(
        Guid id, HttpRequest request, ClaimsPrincipal principal, AppDbContext db, TimeProvider time, CancellationToken ct)
    {
        var userId = principal.GetUserId();
        var existing = await db.Attachments.AsNoTracking()
            .Where(a => a.Id == id)
            .Select(a => new { a.UserId, a.Size })
            .FirstOrDefaultAsync(ct);
        if (existing is not null)
        {
            // Uploads are idempotent: the client retries until it sees success.
            return existing.UserId == userId
                ? Results.Ok(new { id, size = existing.Size })
                : ApiProblems.Conflict("That attachment id is already in use.");
        }

        if (request.ContentLength > MaxAttachmentBytes)
        {
            return TooLarge();
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxAttachmentBytes)
            {
                return TooLarge();
            }
            buffer.Write(chunk, 0, read);
        }

        var data = buffer.ToArray();
        if (data.Length == 0)
        {
            return ApiProblems.BadRequest("The file is empty.");
        }

        // Images are recognised by their content and shown inline. Anything else is stored as a file that's only
        // ever downloaded; its type comes from its name, never from the client's Content-Type.
        var name = Uri.UnescapeDataString(request.Headers["X-File-Name"].ToString());
        var imageType = AttachmentRules.DetectImageType(data);
        string fileName, contentType;
        if (imageType is not null)
        {
            contentType = imageType;
            fileName = AttachmentRules.SanitizeFileName(name, contentType);
        }
        else
        {
            fileName = AttachmentRules.SanitizeFileName(name, AttachmentRules.BinaryType);
            contentType = AttachmentRules.FileContentType(fileName);
        }

        db.Attachments.Add(new Attachment
        {
            Id = id,
            UserId = userId,
            FileName = fileName,
            ContentType = contentType,
            Size = data.Length,
            Data = data,
            CreatedAt = time.NowMs(),
        });
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { id, size = data.Length, contentType, fileName });
    }

    private static IResult TooLarge() =>
        ApiProblems.Problem(StatusCodes.Status413PayloadTooLarge, "Attachments must be 15 MB or smaller.");

    private static async Task<IResult> DownloadAttachmentAsync(
        Guid id, HttpContext context, ClaimsPrincipal principal, AppDbContext db, CancellationToken ct)
    {
        var userId = principal.GetUserId();
        var attachment = await db.Attachments.AsNoTracking()
            .Where(a => a.Id == id && a.UserId == userId)
            .Select(a => new { a.Data, a.ContentType, a.FileName })
            .FirstOrDefaultAsync(ct);
        if (attachment is null)
        {
            return ApiProblems.NotFound("Attachment not found.");
        }

        // Attachments never change once uploaded, so they can be cached forever (privately).
        return AttachmentFile(context, id, attachment.Data, attachment.ContentType, attachment.FileName,
            "private, max-age=31536000, immutable");
    }

    /// <summary>
    /// Serves an attachment: images inline, every other file as a download, so the browser never renders it on this
    /// origin. The sandbox policy and nosniff (from SecurityHeadersMiddleware) apply to both. The ETag lets browsers
    /// revalidate with a cheap 304.
    /// </summary>
    internal static IResult AttachmentFile(
        HttpContext context, Guid id, byte[] data, string contentType, string fileName, string cacheControl)
    {
        var disposition = new ContentDispositionHeaderValue(AttachmentRules.IsImage(contentType) ? "inline" : "attachment");
        disposition.SetHttpFileName(fileName);

        var headers = context.Response.Headers;
        headers.CacheControl = cacheControl;
        headers.ContentSecurityPolicy = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; sandbox";
        headers.ContentDisposition = disposition.ToString();
        return Results.File(data, contentType, entityTag: new EntityTagHeaderValue($"\"{id:N}\""));
    }
}
