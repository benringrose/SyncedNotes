using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using SyncedNotes.Data;
using SyncedNotes.Infrastructure;
using SyncedNotes.Services;

namespace SyncedNotes.Endpoints;

/// <param name="ExpiresInHours">Hours from now until the link stops working; null for a link that never expires.</param>
public sealed record CreateShareRequest(Guid NoteId, int? ExpiresInHours);

/// <param name="ExpiresInHours">Hours from now until the link stops working; null for a link that never expires.</param>
public sealed record UpdateShareRequest(int? ExpiresInHours);

/// <summary>
/// Read-only public links to single notes. The owner manages them through <c>/api/shares</c> (signed in and unlocked);
/// visitors open <c>/s/{token}</c> (the PublicNote page) and the images it shows through <c>/s/{token}/attachments/{id}</c>.
/// </summary>
public static class ShareEndpoints
{
    public static void MapShareEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/shares")
            .RequireAuthorization()
            .AddEndpointFilter<AntiCsrfHeaderFilter>()
            .AddEndpointFilter<RequireActiveSessionFilter>()
            .WithTags("Sharing");

        group.MapGet("", async (Guid? noteId, HttpRequest http, ClaimsPrincipal principal, ShareService shares, TimeProvider time, CancellationToken ct) =>
        {
            var now = time.NowMs();
            var list = await shares.ListAsync(principal.GetUserId(), noteId, ct: ct);
            return Results.Ok(list.Select(s => ToDto(s, http, now)));
        });
        group.MapPost("", CreateAsync);
        group.MapPut("/{id:guid}", UpdateAsync);
        group.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var deleted = await db.NoteShares.Where(s => s.Id == id && s.UserId == userId).ExecuteDeleteAsync(ct);
            return deleted > 0 ? Results.NoContent() : ApiProblems.NotFound("Link not found.");
        });
        // Turns off every link, or every link of one note.
        group.MapDelete("", async (Guid? noteId, ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var deleted = await db.NoteShares
                .Where(s => s.UserId == userId && (noteId == null || s.NoteId == noteId))
                .ExecuteDeleteAsync(ct);
            return Results.Ok(new { deleted });
        });

        // Images in a shared note. Anonymous: the token in the path is the credential.
        app.MapGet("/s/{token}/attachments/{id:guid}", PublicAttachmentAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Public)
            .ExcludeFromDescription();
    }

    public static object ToDto(ShareInfo s, HttpRequest request, long now)
    {
        var expired = s.ExpiresAt is { } at && at <= now;
        return new
        {
            s.Id,
            s.NoteId,
            s.NoteTitle,
            url = PublicUrl(request, s.Token),
            s.CreatedAt,
            s.ExpiresAt,
            expired,
            s.NoteInTrash,
            // Whether a visitor can open the link right now.
            active = !expired && !s.NoteInTrash,
            s.ViewCount,
            s.LastViewedAt,
        };
    }

    public static string PublicUrl(HttpRequest request, string token) => $"{request.BaseUrl()}/s/{token}";

    private static IResult InvalidExpiry() =>
        ApiProblems.BadRequest("Choose when the link expires.", $"Use 1 to {ShareService.MaxExpiryHours} hours, or none for a link that doesn't expire.");

    private static async Task<IResult> CreateAsync(
        CreateShareRequest request,
        HttpRequest http,
        ClaimsPrincipal principal,
        AppDbContext db,
        ShareService shares,
        TimeProvider time,
        CancellationToken ct)
    {
        var userId = principal.GetUserId();
        if (!ShareService.IsValidExpiry(request.ExpiresInHours)) return InvalidExpiry();

        var note = await db.Notes.AsNoTracking()
            .Where(n => n.Id == request.NoteId && n.UserId == userId && !n.IsDeleted)
            .Select(n => new { n.TrashedAt })
            .FirstOrDefaultAsync(ct);
        if (note is null)
        {
            return ApiProblems.Problem(StatusCodes.Status404NotFound, "Note not found.",
                "If you've just written it, wait for it to sync and try again.");
        }
        if (note.TrashedAt is not null)
        {
            return ApiProblems.BadRequest("Notes in the trash can't be shared.", "Restore the note first.");
        }
        if (await db.NoteShares.CountAsync(s => s.UserId == userId, ct) >= ShareService.MaxSharesPerUser)
        {
            return ApiProblems.BadRequest("You have too many links.", "Turn some off first.");
        }

        var share = new NoteShare
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            NoteId = request.NoteId,
            Token = ShareService.NewToken(),
            CreatedAt = time.NowMs(),
            ExpiresAt = shares.ExpiryFrom(request.ExpiresInHours),
        };
        db.NoteShares.Add(share);
        await db.SaveChangesAsync(ct);

        var info = await shares.GetAsync(userId, share.Id, ct);
        return Results.Created(PublicUrl(http, share.Token), ToDto(info!, http, time.NowMs()));
    }

    private static async Task<IResult> UpdateAsync(
        Guid id,
        UpdateShareRequest request,
        HttpRequest http,
        ClaimsPrincipal principal,
        AppDbContext db,
        ShareService shares,
        TimeProvider time,
        CancellationToken ct)
    {
        var userId = principal.GetUserId();
        if (!ShareService.IsValidExpiry(request.ExpiresInHours)) return InvalidExpiry();

        var expiresAt = shares.ExpiryFrom(request.ExpiresInHours);
        var updated = await db.NoteShares
            .Where(s => s.Id == id && s.UserId == userId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.ExpiresAt, expiresAt), ct);
        if (updated == 0) return ApiProblems.NotFound("Link not found.");

        var info = await shares.GetAsync(userId, id, ct);
        return info is null ? ApiProblems.NotFound("Link not found.") : Results.Ok(ToDto(info, http, time.NowMs()));
    }

    private static async Task<IResult> PublicAttachmentAsync(
        string token, Guid id, HttpContext context, ShareService shares, CancellationToken ct)
    {
        var attachment = await shares.FindAttachmentAsync(token, id, ct);
        context.Response.Headers["X-Robots-Tag"] = PublicHeaders.RobotsTag;
        if (attachment is null)
        {
            context.Response.Headers.CacheControl = "no-store";
            return ApiProblems.NotFound("Image not found.");
        }

        // Revalidate on every view (a cheap 304) so a link that is turned off stops serving its images straight away.
        return NoteEndpoints.AttachmentFile(context, attachment.Id, attachment.Data, attachment.ContentType,
            attachment.FileName, "private, no-cache");
    }
}

/// <summary>Headers for anything served through a public link.</summary>
public static class PublicHeaders
{
    /// <summary>Keeps shared notes out of search engines even if a link is posted somewhere public.</summary>
    public const string RobotsTag = "noindex, nofollow, noarchive";
}
