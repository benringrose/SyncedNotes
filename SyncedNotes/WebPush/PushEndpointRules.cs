using SyncedNotes.Data;

namespace SyncedNotes.WebPush;

/// <summary>
/// Which push endpoints the server will POST to. The endpoint comes from the browser, so without these rules a
/// signed-in user could make the server send requests to any address it can reach (server-side request forgery).
/// Only HTTPS URLs on the default port of a known push service are accepted.
/// </summary>
public static class PushEndpointRules
{
    /// <summary>
    /// The push services of current browsers: Chrome, Android and other Chromium browsers (FCM), Firefox (Mozilla
    /// autopush), Edge (Windows Push Notification Services) and Safari (Apple). Subdomains are allowed too.
    /// </summary>
    public static readonly string[] DefaultHosts =
    [
        "fcm.googleapis.com",
        "android.googleapis.com",
        "push.services.mozilla.com",
        "notify.windows.com",
        "push.apple.com",
    ];

    public static bool IsAllowed(string? endpoint, IReadOnlyCollection<string>? extraHosts, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > PushLimits.MaxEndpointLength ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            error = "The push endpoint isn't a valid URL.";
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length > 0 || uri.HostNameType != UriHostNameType.Dns)
        {
            error = "Push endpoints must be HTTPS URLs on a push service's host name.";
            return false;
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        foreach (var allowed in DefaultHosts.Concat(extraHosts ?? []))
        {
            var suffix = allowed.Trim().TrimEnd('.').ToLowerInvariant();
            if (suffix.Length > 0 && (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal)))
            {
                return true;
            }
        }
        error = $"Push messages can't be sent to {host}. Add it to WebPush:AllowedHosts if it's a push service you trust.";
        return false;
    }
}
