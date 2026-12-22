using Microsoft.AspNetCore.Identity;

namespace SyncedNotes.Data;

/// <summary>
/// The application user. Sign-in is passkey-first (no password is ever set).
/// All timestamps in this application are Unix epoch milliseconds (UTC).
/// </summary>
public class AppUser : IdentityUser
{
    [PersonalData]
    public string? DisplayName { get; set; }

    public long CreatedAt { get; set; }

    /// <summary>Whether the app lock (privacy screen) is enabled for this account.</summary>
    public bool AppLockEnabled { get; set; }

    /// <summary>
    /// Minutes of inactivity before the app locks itself.
    /// 0 = lock as soon as the app is hidden, -1 = never lock automatically (manual only).
    /// </summary>
    public int AppLockTimeoutMinutes { get; set; } = 5;

    /// <summary>Lock whenever the app is freshly launched (new window/tab).</summary>
    public bool AppLockOnLaunch { get; set; } = true;

    /// <summary>Optional unlock PIN, hashed with the Identity password hasher.</summary>
    public string? AppLockPinHash { get; set; }

    /// <summary>Consecutive failed PIN attempts; the PIN is disabled after too many failures.</summary>
    public int AppLockPinFailures { get; set; }

    /// <summary>When a honey trap blocked the account (null = not blocked). A blocked account can't sign in or use API tokens.</summary>
    public long? BlockedAt { get; set; }

    /// <summary>The trap that blocked the account.</summary>
    public string? BlockedReason { get; set; }
}

/// <summary>A note. Content is stored as Markdown.</summary>
public class Note
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = "";
    public Guid? BinderId { get; set; }
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public string? Color { get; set; }
    public string? Icon { get; set; }
    public List<string> Tags { get; set; } = [];
    public bool IsPinned { get; set; }
    public bool IsArchived { get; set; }
    /// <summary>When the note was moved to the trash (null = not trashed).</summary>
    public long? TrashedAt { get; set; }
    /// <summary>Manual (drag &amp; drop) ordering key; lower sorts first.</summary>
    public double SortOrder { get; set; }
    /// <summary>When to remind the user about this note (null = no reminder). Synced like any other field.</summary>
    public long? RemindAt { get; set; }
    /// <summary>
    /// Server-only: when the reminder for the current <see cref="RemindAt"/> was handled (notified or skipped).
    /// Cleared whenever <see cref="RemindAt"/> changes, which arms the reminder again. Never sent to clients and
    /// never bumps <see cref="Rev"/>.
    /// </summary>
    public long? ReminderSentAt { get; set; }
    public long CreatedAt { get; set; }
    /// <summary>Last time the title or content was modified.</summary>
    public long UpdatedAt { get; set; }
    /// <summary>Per-user change sequence number of the last change to any field.</summary>
    public long Rev { get; set; }
    /// <summary>Change sequence number of the last change to the title or content.</summary>
    public long ContentRev { get; set; }
    /// <summary>Tombstone: the note was permanently deleted (kept so other devices learn about it).</summary>
    public bool IsDeleted { get; set; }
}

/// <summary>A binder groups notes into a category such as Work, Home or Sport.</summary>
public class Binder
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Color { get; set; }
    public string? Icon { get; set; }
    public double SortOrder { get; set; }
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public long Rev { get; set; }
    public bool IsDeleted { get; set; }
}

/// <summary>
/// An image or other file (such as a PDF) pasted, dropped or attached into a note. Referenced from Markdown as
/// /attachments/{id}: images as <c>![alt](…)</c>, other files as download links <c>[name](…)</c>.
/// </summary>
public class Attachment
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
    public byte[] Data { get; set; } = [];
    public long CreatedAt { get; set; }
}

/// <summary>Personal access token used by integrations such as the PowerToys Command Palette extension.</summary>
public class ApiToken
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Lower-case hex SHA-256 of the full token. The token itself is never stored.</summary>
    public string TokenHash { get; set; } = "";
    /// <summary>The first few characters of the token, shown in the UI to identify it.</summary>
    public string Prefix { get; set; } = "";
    public long CreatedAt { get; set; }
    public long? LastUsedAt { get; set; }
}

/// <summary>
/// A browser that receives reminder notifications through Web Push (one per device and browser profile).
/// The endpoint and keys come from the browser's <c>PushSubscription</c>.
/// </summary>
public class PushSubscription
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = "";
    /// <summary>The push service URL. It works like a capability, so it is never sent back to clients.</summary>
    public string Endpoint { get; set; } = "";
    /// <summary>The browser's P-256 public key (65-byte uncompressed point, base64url).</summary>
    public string P256dh { get; set; } = "";
    /// <summary>The browser's 16-byte authentication secret (base64url).</summary>
    public string Auth { get; set; } = "";
    /// <summary>A label for the device, such as "Chrome on Windows".</summary>
    public string Name { get; set; } = "";
    /// <summary>The app's origin when the device subscribed; the default VAPID contact (sub) for its messages.</summary>
    public string? Origin { get; set; }
    public long CreatedAt { get; set; }
    public long? LastSuccessAt { get; set; }
    /// <summary>Consecutive failed deliveries; the subscription is removed after too many.</summary>
    public int FailureCount { get; set; }
}

/// <summary>An IP address that a honey trap blocked. The row is deleted once the block has ended.</summary>
public class BlockedAddress
{
    /// <summary>An IPv4 address (203.0.113.7), or the /64 network of an IPv6 address (2001:db8:1:2::/64).</summary>
    public string Address { get; set; } = "";
    /// <summary>The trap that blocked it.</summary>
    public string Reason { get; set; } = "";
    public long BlockedAt { get; set; }
    /// <summary>When the block ends (null = when someone unblocks it).</summary>
    public long? ExpiresAt { get; set; }
    /// <summary>When the address was added to the Cloudflare Zero Trust list (null = it isn't in the list).</summary>
    public long? CloudflareAddedAt { get; set; }
}

/// <summary>Server-wide values generated once and kept in the database, such as the VAPID key pair.</summary>
public class ServerSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>
/// A read-only public link to one note (<c>/s/{Token}</c>). Anyone with the link can read the note without signing in
/// until the link expires or its owner turns it off, which deletes the row so the link can never work again.
/// </summary>
public class NoteShare
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = "";
    public Guid NoteId { get; set; }
    /// <summary>
    /// The random secret in the link. Unlike API tokens it is stored as-is, so the owner can copy the link again
    /// later: it only grants read access to one note, whose text is in this same database anyway.
    /// </summary>
    public string Token { get; set; } = "";
    public long CreatedAt { get; set; }
    /// <summary>When the link stops working (null = it never expires).</summary>
    public long? ExpiresAt { get; set; }
    /// <summary>How many times the public page has been opened.</summary>
    public long ViewCount { get; set; }
    public long? LastViewedAt { get; set; }
}

/// <summary>One-time account recovery code (hashed), used when no passkey is available.</summary>
public class RecoveryCode
{
    public int Id { get; set; }
    public string UserId { get; set; } = "";
    public string CodeHash { get; set; } = "";
    public long CreatedAt { get; set; }
    public long? UsedAt { get; set; }
}

/// <summary>Per-user sync state: the change sequence counter and synced preferences.</summary>
public class UserState
{
    public string UserId { get; set; } = "";
    /// <summary>Last allocated change sequence number. Every change gets the next number.</summary>
    public long Seq { get; set; }
    public string? PreferencesJson { get; set; }
    public long PreferencesRev { get; set; }
}
