using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using SyncedNotes.Endpoints;
using SyncedNotes.Services;

namespace SyncedNotes.Pages;

/// <summary>
/// A note shared through a read-only public link. Anyone with the link can open it without signing in. The Markdown is
/// sent as text and rendered in the browser by the same code as the app's preview (wwwroot/js/public/note.js).
/// </summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.Public)]
public class PublicNoteModel(ShareService shares) : PageModel
{
    public SharedNote? Note { get; private set; }

    public string Token { get; private set; } = "";

    public string Title => Note is { Title.Length: > 0 } n ? n.Title : "Untitled";

    public string Description => Note is null ? "" : QuickEndpoints.Snippet(Note.Content, 200);

    public string UpdatedIso => Note is null ? "" :
        DateTimeOffset.FromUnixTimeMilliseconds(Note.UpdatedAt).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>Shown until the page's script replaces it with the visitor's local date and time.</summary>
    public string UpdatedText => Note is null ? "" :
        DateTimeOffset.FromUnixTimeMilliseconds(Note.UpdatedAt).UtcDateTime.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

    public async Task<IActionResult> OnGetAsync(string token, CancellationToken ct)
    {
        // Never cached anywhere, so turning a link off or editing the note takes effect on the next visit.
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Robots-Tag"] = PublicHeaders.RobotsTag;

        Note = await shares.FindNoteAsync(token, ct);
        if (Note is null)
        {
            // Unknown, turned off, expired or in the trash: all look the same.
            Response.StatusCode = StatusCodes.Status404NotFound;
            return Page();
        }

        Token = token;
        // The owner checking their own link (signed in on this browser) isn't a visit.
        if (User.FindFirstValue(ClaimTypes.NameIdentifier) != Note.OwnerId)
        {
            await shares.RecordViewAsync(Note.ShareId, ct);
        }
        return Page();
    }
}
