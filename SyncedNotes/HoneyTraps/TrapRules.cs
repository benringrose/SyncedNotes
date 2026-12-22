using System.Collections.Frozen;
using Microsoft.Extensions.Options;

namespace SyncedNotes.HoneyTraps;

public enum TrapKind
{
    DecoyPage,
    DecoyApi,
    HiddenLink,
    HiddenField,
    DecoyUserName,
}

public static class TrapKindExtensions
{
    public static string Describe(this TrapKind trap) => trap switch
    {
        TrapKind.DecoyPage => "Decoy page (a path this app doesn't have, which attack tools look for)",
        TrapKind.DecoyApi => "Decoy API (an admin or debug API that doesn't exist)",
        TrapKind.HiddenLink => "Hidden link (invisible on the sign-in pages, and off limits in robots.txt)",
        TrapKind.HiddenField => "Hidden form field (invisible on the sign-in pages, so only a bot fills it in)",
        TrapKind.DecoyUserName => "Decoy username (an attempt to sign in to an administrator account that doesn't exist)",
        _ => trap.ToString(),
    };

    public static string ShortName(this TrapKind trap) => trap switch
    {
        TrapKind.DecoyPage => "decoy page",
        TrapKind.DecoyApi => "decoy API",
        TrapKind.HiddenLink => "hidden link",
        TrapKind.HiddenField => "hidden form field",
        TrapKind.DecoyUserName => "decoy username",
        _ => trap.ToString(),
    };
}

/// <summary>
/// The traps: things a person using the app never touches, but that scanners, bots and intruders do. Paths are only
/// checked when no real page, API or file matched the request, so a trap can't get in the way of the app.
/// </summary>
public sealed class TrapRules(IOptions<HoneyTrapOptions> options)
{
    /// <summary>
    /// Only mentioned in robots.txt, which tells crawlers to keep out, and in an invisible link on the sign-in pages.
    /// </summary>
    public const string HiddenPath = "/private/backup";

    public const string RobotsTxt = "User-agent: *\nDisallow: /private/\n";

    // Decoys are matched against each part of the path, because scanners try them in every folder (/blog/wp-admin).
    // Plain "/admin" is left out on purpose: the owner might type it, wondering whether there's an admin page.
    private static readonly FrozenSet<string> Segments = new[]
    {
        // WordPress and database admin tools
        "wp-admin", "wp-content", "wp-includes", "wp-json", "wordpress", "phpmyadmin", "myadmin", "pma", "adminer",
        // Server software and frameworks
        "administrator", "cgi-bin", "server-status", "server-info", "actuator", "telescope", "_ignition", "_profiler",
        "solr", "hnap1", "boaform",
        // Files with secrets
        "web.config", "id_rsa", "id_ed25519", "credentials.json", "secrets.json", "docker-compose.yml",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] SegmentPrefixes = ["appsettings.", "syncednotes.db", "backup.", "database.", "dump."];

    private static readonly string[] SegmentSuffixes =
        [".php", ".phtml", ".asp", ".aspx", ".jsp", ".cgi", ".sql", ".bak", ".sqlite"];

    private static readonly PathString[] ApiPaths =
        ["/api/admin", "/api/v1/admin", "/api/users", "/api/v1/users", "/api/debug", "/api/config", "/api/internal"];

    private static readonly FrozenSet<string> DecoyUserNames =
        new[] { "admin", "administrator", "root", "sysadmin", "superuser", "webmaster" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly PathString[] _extraPaths =
        [.. HoneyTrapOptions.Split(options.Value.ExtraPaths).Select(p => new PathString("/" + p.Trim('/'))).Where(p => p != "/")];

    /// <summary>The trap at <paramref name="path"/>, for a request that no endpoint matched.</summary>
    public TrapKind? MatchPath(PathString path)
    {
        if (path.StartsWithSegments("/private")) return TrapKind.HiddenLink;
        if (ApiPaths.Any(p => path.StartsWithSegments(p))) return TrapKind.DecoyApi;
        if (_extraPaths.Any(p => path.StartsWithSegments(p))) return TrapKind.DecoyPage;

        foreach (var segment in (path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            // Dot files (.env, .git, .aws and so on). Browsers and apps do ask for /.well-known.
            if (segment[0] == '.' && !segment.Equals(".well-known", StringComparison.OrdinalIgnoreCase)) return TrapKind.DecoyPage;
            if (Segments.Contains(segment) ||
                SegmentPrefixes.Any(p => segment.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ||
                SegmentSuffixes.Any(s => segment.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            {
                return TrapKind.DecoyPage;
            }
        }
        return null;
    }

    public static bool IsDecoyUserName(string? userName) => userName is not null && DecoyUserNames.Contains(userName.Trim());

    /// <summary>
    /// False when a page led the visitor's browser to a trap, so that nobody can get someone else blocked. A link or an
    /// image on another site, or in a note, could point at a trap: <c>![](/wp-login.php)</c>. Browsers say where a
    /// request came from (Fetch Metadata), and scripts can't change that. Attack tools don't send these headers.
    /// </summary>
    public static bool IsDeliberate(HttpRequest request)
    {
        var headers = request.Headers;
        // Loaded ahead of time by the browser, not opened by anyone.
        if ($"{headers["Sec-Purpose"]} {headers["Purpose"]}".Contains("prefetch", StringComparison.OrdinalIgnoreCase)) return false;

        var site = headers["Sec-Fetch-Site"].ToString();
        if (site.Length == 0 || site.Equals("none", StringComparison.OrdinalIgnoreCase)) return true;
        if (!site.Equals("same-origin", StringComparison.OrdinalIgnoreCase)) return false;

        // From inside the app, two kinds of request can't come from what someone wrote in a note: script calls to the
        // API (notes can't run script, so it's the developer tools), and anything on the sign-in pages.
        var fromScript = headers["Sec-Fetch-Dest"].ToString().Equals("empty", StringComparison.OrdinalIgnoreCase);
        return (fromScript && request.Path.StartsWithSegments("/api")) ||
               (Uri.TryCreate(headers.Referer.ToString(), UriKind.Absolute, out var referer) &&
                new PathString(referer.AbsolutePath).StartsWithSegments(request.PathBase + "/Account"));
    }
}
