using System.Globalization;
using System.Text;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace SyncedNotes.HoneyTraps;

/// <summary>Writes the alert emails and sends them through the configured SMTP server.</summary>
public sealed class TrapAlertMailer(IOptions<HoneyTrapOptions> options)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <param name="cloudflare">What happened to the address in Cloudflare.</param>
    /// <param name="skipped">How many other alerts weren't emailed because there were too many.</param>
    public async Task SendAsync(TrapAlert alert, string cloudflare, int skipped, CancellationToken ct)
    {
        var email = options.Value.Email;
        using var message = CreateMessage(email, alert, cloudflare, skipped);
        using var client = new SmtpClient();
        client.Timeout = (int)Timeout.TotalMilliseconds;
        await client.ConnectAsync(email.Host.Trim(), email.Port, email.Security switch
        {
            SmtpSecurity.Tls => SecureSocketOptions.SslOnConnect,
            SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
            SmtpSecurity.None => SecureSocketOptions.None,
            _ => email.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
        }, ct);
        if (email.UserName.Length > 0) await client.AuthenticateAsync(email.UserName, email.Password, ct);
        await client.SendAsync(new SendRequest(message), ct);
        await client.DisconnectAsync(quit: true, ct);
    }

    /// <summary>
    /// The recipients and the sender. Throws <see cref="ParseException"/> when an address isn't valid, which the app
    /// checks on startup.
    /// </summary>
    public static (InternetAddressList To, MailboxAddress From) Addresses(HoneyTrapEmailOptions email)
    {
        var to = InternetAddressList.Parse(email.To);
        if (!string.IsNullOrWhiteSpace(email.From)) return (to, MailboxAddress.Parse(email.From));
        return (to, email.UserName.Contains('@') && MailboxAddress.TryParse(email.UserName, out var user)
            ? new MailboxAddress("SyncedNotes", user.Address)
            : new MailboxAddress("SyncedNotes", to.Mailboxes.First().Address));
    }

    public static MimeMessage CreateMessage(HoneyTrapEmailOptions email, TrapAlert alert, string cloudflare, int skipped)
    {
        var (to, from) = Addresses(email);
        var prefix = email.Prefix.Trim();
        var who = alert.UserName is null ? "" : $" by {alert.UserName}";
        var message = new MimeMessage { Date = alert.At };
        message.From.Add(from);
        message.To.AddRange(to);
        message.Subject = $"{prefix} Honey trap triggered on {alert.Site}{who} from {alert.IpAddress ?? "an unknown address"}".Trim();
        // Tells mail servers not to send out-of-office replies.
        message.Headers.Add("Auto-Submitted", "auto-generated");
        message.Body = new TextPart("plain") { Text = Body(alert, cloudflare, skipped, prefix) };
        return message;
    }

    private static string Body(TrapAlert alert, string cloudflare, int skipped, string prefix)
    {
        var text = new StringBuilder();
        void Line(string label, string? value)
        {
            if (value is not null) text.Append("  ").Append($"{label}:".PadRight(16)).Append(value).Append('\n');
        }

        text.Append($"A honey trap was triggered on {alert.Site}.\n");

        text.Append("\nWHAT HAPPENED\n");
        Line("Trap", alert.Trap.Describe());
        Line("Request", alert.Request);
        Line("Typed", alert.Input);
        Line("Time", Utc(alert.At));

        text.Append("\nWHO\n");
        Line("Account", alert.UserName is null
            ? "Not signed in"
            : $"{alert.UserName}{(alert.DisplayName is { } name && name != alert.UserName ? $" ({name})" : "")}, signed in with {alert.SignedInWith}");
        Line("IP address", alert.IpAddress ?? "Unknown");
        Line("Country", alert.Country);
        Line("Browser", alert.UserAgent ?? "Not given");
        Line("Came from", alert.Referer);
        Line("Cloudflare Ray", alert.CloudflareRay);

        text.Append("\nWHAT WAS DONE\n");
        if (alert.UserName is not null)
        {
            Line("Account", alert.UserBlocked
                ? "Blocked until you unblock it. It's signed out everywhere, and its API tokens don't work."
                : "Not blocked. HoneyTraps:Block is set to IpAddress.");
        }
        Line("This server", alert.BlockedAddress is { } blocked
            ? $"Blocked {blocked}{(alert.BlockedUntil is { } until ? $" until {Utc(DateTimeOffset.FromUnixTimeMilliseconds(until))}" : " until you unblock it")}."
            : $"IP address not blocked. {alert.NotBlockedReason}");
        if (alert.BlockedAddress is not null) Line("Cloudflare", cloudflare);

        var targets = new[] { alert.BlockedAddress, alert.UserBlocked ? alert.UserName : null }.OfType<string>().ToList();
        if (targets.Count > 0)
        {
            text.Append("\nIF THIS WAS A MISTAKE\n  Run this on the server (with Docker, put \"docker compose exec syncednotes\" in front):\n");
            foreach (var target in targets) text.Append($"    dotnet SyncedNotes.dll unblock {target}\n");
        }
        if (skipped > 0)
        {
            text.Append($"\n{skipped} other {(skipped == 1 ? "alert wasn't" : "alerts weren't")} emailed because there were too many in an hour. The server's log has them all.\n");
        }

        // "-- " on a line of its own is how mail programs recognise the signature.
        text.Append($"\n-- \n{prefix} SyncedNotes honey traps on {alert.Site}".TrimEnd()).Append('\n');
        return text.ToString();
    }

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}
