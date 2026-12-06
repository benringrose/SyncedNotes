using System.Globalization;
using System.Text.RegularExpressions;

namespace SyncedNotes.Services;

/// <summary>Which timestamp a date filter applies to.</summary>
public enum SearchDateField { Created, Updated }

/// <summary>
/// A <c>created:</c> or <c>updated:</c> filter: notes whose timestamp (Unix ms) is at least <see cref="From"/> and
/// before <see cref="To"/>. A null bound is open.
/// </summary>
public sealed record SearchDateRange(SearchDateField Field, long? From, long? To);

/// <summary>
/// The search query language, the same as the web app's search box (<c>wwwroot/js/app/search.js</c>):
/// <list type="bullet">
/// <item>words and <c>"quoted phrases"</c> must all appear in the title, content or tags;</item>
/// <item><c>#tag</c>: a tag that starts with "tag";</item>
/// <item><c>binder:Work</c>: in the binder with that name, or else binders whose name starts with it (quote names with spaces);</item>
/// <item><c>is:pinned</c> and <c>has:image</c>;</item>
/// <item><c>created:</c> and <c>updated:</c>: a date (<c>2026-05-31</c>, <c>2026-05</c>, <c>2026</c>, <c>today</c>,
/// <c>yesterday</c>), a time ago (<c>7d</c>: since then), a comparison (<c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c>,
/// <c>&lt;=</c>) or a range (<c>A..B</c>, <c>A..</c>, <c>..B</c>).</item>
/// </list>
/// Dates are days in the user's time zone. A filter that can't be read is reported in <see cref="Errors"/>,
/// and a query with errors matches nothing.
/// </summary>
public sealed partial class SearchQuery
{
    private static readonly HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase) { "binder", "is", "has", "created", "updated" };

    /// <summary>Words and phrases as typed. They are matched with SQLite's LIKE, which ignores the case of ASCII letters.</summary>
    public List<string> Terms { get; } = [];

    /// <summary>Tag prefixes as typed (without the #).</summary>
    public List<string> Tags { get; } = [];

    /// <summary>Binder names; <see cref="MatchBinders"/> finds the binders they refer to.</summary>
    public List<string> Binders { get; } = [];

    public bool Pinned { get; private set; }

    public bool HasImage { get; private set; }

    public List<SearchDateRange> Dates { get; } = [];

    public List<string> Errors { get; } = [];

    public static SearchQuery Parse(string? text, DateTimeOffset now, TimeZoneInfo timeZone)
    {
        var query = new SearchQuery();
        foreach (var token in Tokenize(text ?? ""))
        {
            if (token.Key is null)
            {
                if (!token.Quoted && token.Value.StartsWith('#'))
                {
                    if (token.Value.Length > 1) query.Tags.Add(token.Value[1..]);
                }
                else if (!string.IsNullOrWhiteSpace(token.Value))
                {
                    query.Terms.Add(token.Value);
                }
                continue;
            }

            var value = token.Value.Trim();
            if (value.Length == 0) continue; // still being typed, e.g. "binder:"

            switch (token.Key)
            {
                case "binder":
                    query.Binders.Add(value);
                    break;
                case "is" when value.Equals("pinned", StringComparison.OrdinalIgnoreCase):
                    query.Pinned = true;
                    break;
                case "has" when value.Equals("image", StringComparison.OrdinalIgnoreCase):
                    query.HasImage = true;
                    break;
                case "created" or "updated":
                    if (IncompleteRegex().IsMatch(value)) break; // e.g. "created:>" while typing
                    var field = token.Key == "created" ? SearchDateField.Created : SearchDateField.Updated;
                    if (ParseRange(value.ToLowerInvariant(), now, timeZone) is { } range)
                    {
                        query.Dates.Add(new SearchDateRange(field, range.From, range.To));
                    }
                    else
                    {
                        query.Errors.Add($"Can't read the date in \"{token.Raw}\".");
                    }
                    break;
                default:
                    query.Errors.Add($"\"{token.Raw}\" isn't a search filter.");
                    break;
            }
        }
        return query;
    }

    /// <summary>The binders called <paramref name="name"/> (ignoring case), or if there are none, those whose name starts with it.</summary>
    public static List<Guid> MatchBinders(string name, IReadOnlyCollection<(Guid Id, string Name)> binders)
    {
        var exact = binders.Where(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)).Select(b => b.Id).ToList();
        return exact.Count > 0
            ? exact
            : binders.Where(b => b.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)).Select(b => b.Id).ToList();
    }

    /// <summary>Whether Markdown contains an image: <c>![alt](url)</c> or an HTML <c>&lt;img&gt;</c>.</summary>
    public static bool ContainsImage(string? markdown) => markdown is not null && ImageRegex().IsMatch(markdown);

    /// <summary>
    /// The time zone with this IANA id (<c>Europe/London</c>) or Windows id (<c>GMT Standard Time</c>),
    /// or UTC when the id is missing, malformed or unknown.
    /// </summary>
    public static TimeZoneInfo FindTimeZone(string? id)
    {
        id = id?.Trim();
        return !string.IsNullOrEmpty(id) && TimeZoneIdRegex().IsMatch(id) && !id.Contains("..", StringComparison.Ordinal)
            && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)
                ? zone
                : TimeZoneInfo.Utc;
    }

    // ------------------------------------------------------------------------------------------- Tokens

    private readonly record struct Token(string? Key, string Value, bool Quoted, string Raw);

    /// <summary>Splits a query into tokens. Only the known operator names are split off ("https://…" stays a word).</summary>
    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            var start = i;
            string? key = null;
            var match = KeyRegex().Match(text, i);
            if (match.Success && Keys.Contains(match.Groups[1].Value))
            {
                key = match.Groups[1].Value.ToLowerInvariant();
                i += match.Length;
            }

            string value;
            var quoted = i < text.Length && text[i] == '"';
            if (quoted)
            {
                // An unclosed quote runs to the end, so a phrase matches while it's being typed.
                var end = text.IndexOf('"', i + 1);
                value = end < 0 ? text[(i + 1)..] : text[(i + 1)..end];
                i = end < 0 ? text.Length : end + 1;
            }
            else
            {
                var j = i;
                while (j < text.Length && !char.IsWhiteSpace(text[j])) j++;
                value = text[i..j];
                i = j;
            }

            tokens.Add(new Token(key, value, quoted, text[start..i]));
        }
        return tokens;
    }

    // ------------------------------------------------------------------------------------------- Dates

    /// <summary>The local time a date covers, as Unix ms with <see cref="End"/> exclusive. A time ago is an instant.</summary>
    private readonly record struct DateSpan(long Start, long End, bool Instant = false);

    /// <summary>
    /// A comparison (<c>&gt;DATE</c> after, <c>&gt;=DATE</c> on or after, <c>&lt;DATE</c> before, <c>&lt;=DATE</c> on or before),
    /// a range (<c>A..B</c> inclusive, with an open end left empty or written as <c>*</c>), or a single date: during that
    /// day, month or year, or for a time ago, since then.
    /// </summary>
    private static (long? From, long? To)? ParseRange(string value, DateTimeOffset now, TimeZoneInfo zone)
    {
        var comparison = ComparisonRegex().Match(value);
        if (comparison.Success)
        {
            if (ParseDate(comparison.Groups[2].Value, now, zone) is not { } date) return null;
            return comparison.Groups[1].Value switch
            {
                ">" => (date.End, null),
                ">=" => (date.Start, null),
                "<" => (null, date.Start),
                _ => (null, date.End),
            };
        }

        var dots = value.IndexOf("..", StringComparison.Ordinal);
        if (dots >= 0)
        {
            static bool IsOpen(string s) => s is "" or "*";
            var (a, b) = (value[..dots], value[(dots + 2)..]);
            var from = IsOpen(a) ? null : ParseDate(a, now, zone);
            var to = IsOpen(b) ? null : ParseDate(b, now, zone);
            if ((!IsOpen(a) && from is null) || (!IsOpen(b) && to is null)) return null;
            return (from?.Start, to?.End);
        }

        if (ParseDate(value, now, zone) is not { } single) return null;
        return single.Instant ? (single.Start, null) : (single.Start, single.End);
    }

    /// <summary>
    /// <c>YYYY-MM-DD</c>, <c>YYYY-MM</c>, <c>YYYY</c>, <c>today</c> or <c>yesterday</c> in the user's time zone,
    /// or a time ago: <c>Nh</c>, <c>Nd</c>, <c>Nw</c>, <c>Nm</c> (months) or <c>Ny</c>.
    /// </summary>
    private static DateSpan? ParseDate(string text, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        if (text == "today") return Span(local.Date, local.Date.AddDays(1), zone);
        if (text == "yesterday") return Span(local.Date.AddDays(-1), local.Date, zone);

        var relative = RelativeRegex().Match(text);
        if (relative.Success)
        {
            var k = int.Parse(relative.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
            var at = relative.Groups[2].Value switch
            {
                "h" => now.AddHours(-k).ToUnixTimeMilliseconds(),
                "d" => now.AddDays(-k).ToUnixTimeMilliseconds(),
                "w" => now.AddDays(-7 * k).ToUnixTimeMilliseconds(),
                "m" => ToUnixMs(local.AddMonths(-k), zone),
                _ => ToUnixMs(local.AddYears(-k), zone),
            };
            return new DateSpan(at, at, Instant: true);
        }

        var match = DateRegex().Match(text);
        if (!match.Success) return null;
        var year = int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
        int? month = match.Groups[2].Success ? int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture) : null;
        int? day = match.Groups[3].Success ? int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture) : null;
        if (year < 1000 || month is < 1 or > 12) return null;
        try
        {
            if (day is { } d)
            {
                if (d < 1 || d > DateTime.DaysInMonth(year, month!.Value)) return null;
                var date = new DateTime(year, month.Value, d);
                return Span(date, date.AddDays(1), zone);
            }
            if (month is { } m)
            {
                var first = new DateTime(year, m, 1);
                return Span(first, first.AddMonths(1), zone);
            }
            var january = new DateTime(year, 1, 1);
            return Span(january, january.AddYears(1), zone);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null; // past the end of year 9999
        }
    }

    private static DateSpan Span(DateTime start, DateTime end, TimeZoneInfo zone) => new(ToUnixMs(start, zone), ToUnixMs(end, zone));

    /// <summary>Converts a local time in <paramref name="zone"/> to Unix ms.</summary>
    private static long ToUnixMs(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        // A time a daylight-saving change skips (some zones skip midnight) means the first time after it, as in browsers.
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(15);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone)).ToUnixTimeMilliseconds();
    }

    [GeneratedRegex(@"\G([A-Za-z]+):")]
    private static partial Regex KeyRegex();

    [GeneratedRegex(@"^(?:[<>]=?|\.\.?|\*)$")]
    private static partial Regex IncompleteRegex();

    [GeneratedRegex(@"^([<>]=?)(.+)$")]
    private static partial Regex ComparisonRegex();

    [GeneratedRegex(@"^([0-9]{1,3})([hdwmy])$")]
    private static partial Regex RelativeRegex();

    [GeneratedRegex(@"^([0-9]{4})(?:-([0-9]{1,2})(?:-([0-9]{1,2}))?)?$")]
    private static partial Regex DateRegex();

    [GeneratedRegex(@"!\[[^\]]*\]\(\s*[^\s)]|<img\b", RegexOptions.IgnoreCase)]
    private static partial Regex ImageRegex();

    // Starts with a letter or digit, so it's never a rooted path; FindTimeZone also rejects "..".
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 _+./-]{0,63}$")]
    private static partial Regex TimeZoneIdRegex();
}
