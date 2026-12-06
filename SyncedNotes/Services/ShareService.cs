using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SyncedNotes.Data;
using SyncedNotes.Infrastructure;

namespace SyncedNotes.Services;

/// <summary>A note shown through a working public link.</summary>
public sealed record SharedNote(Guid ShareId, string OwnerId, string Title, string Content, string? Icon, string? Color, long UpdatedAt);

/// <summary>An image in a note shown through a working public link.</summary>
public sealed record SharedAttachment(Guid Id, byte[] Data, string ContentType, string FileName);

/// <summary>A public link as its owner sees it.</summary>
public sealed record ShareInfo(
    Guid Id, Guid NoteId, string NoteTitle, string Token, long CreatedAt, long? ExpiresAt,
    long ViewCount, long? LastViewedAt, bool NoteInTrash);

/// <summary>
/// Read-only public links to single notes. A link works while it hasn't expired and its note exists and isn't in the
/// trash. Visitors get the same "not available" answer whatever the reason, so a link reveals nothing once it stops working.
/// </summary>
public sealed partial class ShareService(AppDbContext db, TimeProvider time)
{
    public const int MaxSharesPerUser = 200;
    public const int MaxExpiryHours = 366 * 24;

    /// <summary>
    /// Expired links are kept this long so their owner can still see and extend them, then the cleanup job deletes them.
    /// </summary>
    public static readonly TimeSpan ExpiredRetention = TimeSpan.FromDays(30);

    /// <summary>24 random bytes (192 bits), which encode to <see cref="TokenLength"/> URL-safe characters.</summary>
    private const int TokenBytes = 24;
    public const int TokenLength = 32;

    public static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));

    /// <summary>Rejects anything that can't be a token before it reaches the database.</summary>
    public static bool IsWellFormedToken(string? token) => token is { Length: TokenLength } && TokenRegex().IsMatch(token);

    /// <summary>Null means the link never expires.</summary>
    public static bool IsValidExpiry(int? hours) => hours is null or (>= 1 and <= MaxExpiryHours);

    public long? ExpiryFrom(int? hours) => hours is { } h ? time.NowMs() + h * 3_600_000L : null;

    /// <summary>The share/note pairs behind working links. Every public read goes through this filter.</summary>
    private IQueryable<ActiveShare> Active(string token, long now) =>
        from s in db.NoteShares.AsNoTracking()
        join n in db.Notes.AsNoTracking() on s.NoteId equals n.Id
        where s.Token == token && n.UserId == s.UserId && !n.IsDeleted && n.TrashedAt == null &&
              (s.ExpiresAt == null || s.ExpiresAt > now)
        select new ActiveShare { Share = s, Note = n };

    /// <summary>The note behind a working link, or null when the link is unknown, revoked or expired, or its note is in the trash.</summary>
    public async Task<SharedNote?> FindNoteAsync(string? token, CancellationToken ct = default)
    {
        if (!IsWellFormedToken(token)) return null;
        return await Active(token!, time.NowMs())
            .Select(a => new SharedNote(a.Share.Id, a.Share.UserId, a.Note.Title, a.Note.Content, a.Note.Icon, a.Note.Color, a.Note.UpdatedAt))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// An image the shared note uses. Only images the note's current text refers to are served, so a link never exposes
    /// the owner's other images.
    /// </summary>
    public async Task<SharedAttachment?> FindAttachmentAsync(string? token, Guid attachmentId, CancellationToken ct = default)
    {
        if (!IsWellFormedToken(token)) return null;
        // The app writes lower-case ids; the upper-case form covers notes edited by hand.
        var reference = $"/attachments/{attachmentId:D}";
        var upperReference = $"/attachments/{attachmentId.ToString("D").ToUpperInvariant()}";
        return await (
            from a in Active(token!, time.NowMs())
            join file in db.Attachments.AsNoTracking() on a.Share.UserId equals file.UserId
            where file.Id == attachmentId &&
                  (a.Note.Content.Contains(reference) || a.Note.Content.Contains(upperReference))
            select new SharedAttachment(file.Id, file.Data, file.ContentType, file.FileName))
            .FirstOrDefaultAsync(ct);
    }

    public Task RecordViewAsync(Guid shareId, CancellationToken ct = default)
    {
        var now = time.NowMs();
        return db.NoteShares
            .Where(s => s.Id == shareId)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.ViewCount, s => s.ViewCount + 1)
                .SetProperty(s => s.LastViewedAt, now), ct);
    }

    /// <summary>The user's links (optionally for one note), newest first. Links of deleted notes are left out.</summary>
    public Task<List<ShareInfo>> ListAsync(string userId, Guid? noteId = null, Guid? shareId = null, CancellationToken ct = default) =>
        (from s in db.NoteShares.AsNoTracking()
         join n in db.Notes.AsNoTracking() on s.NoteId equals n.Id
         where s.UserId == userId && n.UserId == userId && !n.IsDeleted &&
               (noteId == null || s.NoteId == noteId) && (shareId == null || s.Id == shareId)
         orderby s.CreatedAt descending
         select new ShareInfo(s.Id, s.NoteId, n.Title, s.Token, s.CreatedAt, s.ExpiresAt, s.ViewCount, s.LastViewedAt,
             n.TrashedAt != null))
        .ToListAsync(ct);

    public async Task<ShareInfo?> GetAsync(string userId, Guid shareId, CancellationToken ct = default) =>
        (await ListAsync(userId, shareId: shareId, ct: ct)).FirstOrDefault();

    private sealed class ActiveShare
    {
        public required NoteShare Share { get; init; }
        public required Note Note { get; init; }
    }

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex TokenRegex();
}
