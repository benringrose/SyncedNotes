using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace SyncedNotes.HoneyTraps;

/// <summary>Everything known about one triggered trap. Text that came from the visitor has been cleaned (<see cref="Clean"/>).</summary>
public sealed record TrapAlert
{
    public required TrapKind Trap { get; init; }
    public required DateTimeOffset At { get; init; }

    /// <summary>The app's host name.</summary>
    public required string Site { get; init; }
    public required string Request { get; init; }
    /// <summary>What was typed, for traps in a form.</summary>
    public string? Input { get; init; }

    public string? UserId { get; init; }
    public string? UserName { get; init; }
    public string? DisplayName { get; init; }
    /// <summary>How the visitor was signed in, such as "a browser session".</summary>
    public string? SignedInWith { get; init; }

    public string? IpAddress { get; init; }
    public string? Country { get; init; }
    public string? UserAgent { get; init; }
    public string? Referer { get; init; }
    public string? CloudflareRay { get; init; }

    public bool UserBlocked { get; init; }
    /// <summary>The address or range that was blocked, or null if it wasn't.</summary>
    public string? BlockedAddress { get; init; }
    public long? BlockedUntil { get; init; }
    /// <summary>Why the address wasn't blocked.</summary>
    public string? NotBlockedReason { get; init; }

    /// <summary>
    /// Makes text from a request safe to put in a log line or an email: no line breaks or other control characters, and
    /// not too long.
    /// </summary>
    public static string? Clean(string? text, int maxLength = 300)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = new StringBuilder(Math.Min(text.Length, maxLength));
        foreach (var c in text)
        {
            if (clean.Length == maxLength) return clean.Append('…').ToString();
            // Format characters include the ones that reverse the direction of text.
            clean.Append(char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? ' ' : c);
        }
        return clean.ToString().Trim();
    }
}

/// <summary>Hands alerts from the requests that triggered them to <see cref="HoneyTrapWorker"/>.</summary>
public sealed class TrapAlertQueue
{
    // Every alert is logged when it happens, so losing some of a flood here doesn't lose the record of them.
    private readonly Channel<TrapAlert> _channel = Channel.CreateBounded<TrapAlert>(
        new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Add(TrapAlert alert) => _channel.Writer.TryWrite(alert);

    public bool TryTake(out TrapAlert? alert) => _channel.Reader.TryRead(out alert);

    public Task WaitAsync(CancellationToken ct) => _channel.Reader.WaitToReadAsync(ct).AsTask();
}
