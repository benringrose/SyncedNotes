using SyncedNotes.Services;

namespace SyncedNotes.Tests;

/// <summary>The search query language (the server's copy of wwwroot/js/app/search.js).</summary>
public class SearchQueryTests
{
    // Saturday 5 December 2026, 15:30 UTC.
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 15, 30, 0, TimeSpan.Zero);

    private static SearchQuery Parse(string? text, string zone = "UTC", DateTimeOffset? now = null) =>
        SearchQuery.Parse(text, now ?? Now, TimeZoneInfo.FindSystemTimeZoneById(zone));

    private static long Ms(int year, int month, int day, int hour = 0, int minute = 0, double offsetHours = 0) =>
        new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.FromHours(offsetHours)).ToUnixTimeMilliseconds();

    private static SearchDateRange SingleDate(string text, string zone = "UTC")
    {
        var query = Parse(text, zone);
        Assert.Empty(query.Errors);
        return Assert.Single(query.Dates);
    }

    // ------------------------------------------------------------------------------- Words, phrases and tags

    [Fact]
    public void Words_and_quoted_phrases_become_terms()
    {
        var query = Parse("  \"leg day\"   gym  \"\" ");

        Assert.Equal(new[] { "leg day", "gym" }, query.Terms);
        Assert.Empty(query.Errors);
    }

    [Fact]
    public void An_unclosed_quote_runs_to_the_end_so_phrases_match_while_typing() =>
        Assert.Equal(new[] { "half typed phrase" }, Parse("\"half typed phrase").Terms);

    [Fact]
    public void Hash_words_are_tag_prefixes_but_quoted_ones_are_text()
    {
        var query = Parse("#health #Work \"#literal\" #");

        Assert.Equal(new[] { "health", "Work" }, query.Tags);
        Assert.Equal(new[] { "#literal" }, query.Terms); // a lone "#" is a tag still being typed
    }

    [Theory]
    [InlineData("https://example.com/a?b=c")]
    [InlineData("todo:")]
    [InlineData("C#")]
    [InlineData("ratio:3")]
    public void Unknown_prefixes_are_ordinary_words(string word)
    {
        var query = Parse(word);

        Assert.Equal(new[] { word }, query.Terms);
        Assert.Empty(query.Errors);
    }

    // ------------------------------------------------------------------------------- binder:, is:, has:

    [Theory]
    [InlineData("binder:Work", "Work")]
    [InlineData("BINDER:wo", "wo")]
    [InlineData("binder:\"Side projects\"", "Side projects")]
    [InlineData("binder:\"  Padded  \"", "Padded")]
    public void Binder_names_are_collected(string text, string expected) =>
        Assert.Equal(new[] { expected }, Parse(text).Binders);

    [Theory]
    [InlineData("binder:")]
    [InlineData("binder: work")] // the space ends the operator; "work" is a word
    [InlineData("is:")]
    [InlineData("created:")]
    [InlineData("created:>")]
    [InlineData("updated:<=")]
    [InlineData("created:..")]
    [InlineData("created:*")]
    public void Operators_still_being_typed_are_ignored(string text)
    {
        var query = Parse(text);

        Assert.Empty(query.Binders);
        Assert.Empty(query.Dates);
        Assert.False(query.Pinned);
        Assert.Empty(query.Errors);
    }

    [Fact]
    public void Is_pinned_and_has_image_ignore_case()
    {
        var query = Parse("IS:Pinned has:IMAGE");

        Assert.True(query.Pinned);
        Assert.True(query.HasImage);
        Assert.Empty(query.Errors);
    }

    [Theory]
    [InlineData("is:archived")]
    [InlineData("has:link")]
    [InlineData("created:yesterweek")]
    [InlineData("updated:2026-02-30")]
    [InlineData("updated:2026-13")]
    [InlineData("updated:2026-00")]
    [InlineData("updated:0999")]
    [InlineData("updated:2026-")]
    [InlineData("updated:20260105")]
    [InlineData("updated:>soon")]
    [InlineData("updated:2026..later")]
    [InlineData("updated:1000d")]
    [InlineData("updated:٢٠٢٦")] // Arabic-Indic digits
    public void Filters_that_cannot_be_read_are_errors(string text) =>
        Assert.Single(Parse($"words {text}").Errors);

    [Fact]
    public void Binders_match_exactly_or_else_by_prefix()
    {
        var work = Guid.NewGuid();
        var workshop = Guid.NewGuid();
        var home = Guid.NewGuid();
        (Guid, string)[] binders = [(work, "Work"), (workshop, "Workshop"), (home, "Home")];

        Assert.Equal(new[] { work }, SearchQuery.MatchBinders("work", binders));
        Assert.Equal(new[] { work, workshop }, SearchQuery.MatchBinders("WO", binders));
        Assert.Equal(new[] { workshop }, SearchQuery.MatchBinders("workshop", binders));
        Assert.Empty(SearchQuery.MatchBinders("garden", binders));
    }

    [Theory]
    [InlineData("![diagram](/attachments/1b9e4f7a-0000-0000-0000-000000000000)", true)]
    [InlineData("text ![](https://example.com/a.png) text", true)]
    [InlineData("![alt]( spaced.png )", true)]
    [InlineData("<IMG src=\"x.png\">", true)]
    [InlineData("![empty]()", false)]
    [InlineData("a [link](https://example.com) and ! [not] (an image)", false)]
    [InlineData("<imgur>", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Images_are_markdown_or_html_images(string? markdown, bool expected) =>
        Assert.Equal(expected, SearchQuery.ContainsImage(markdown));

    // ------------------------------------------------------------------------------- created: and updated:

    [Theory]
    [InlineData("created:2026-11-05", 2026, 11, 5, 2026, 11, 6)]
    [InlineData("created:2026-1-5", 2026, 1, 5, 2026, 1, 6)]
    [InlineData("created:2026-11", 2026, 11, 1, 2026, 12, 1)]
    [InlineData("created:2026-12", 2026, 12, 1, 2027, 1, 1)]
    [InlineData("created:2026", 2026, 1, 1, 2027, 1, 1)]
    [InlineData("created:2028-02-29", 2028, 2, 29, 2028, 3, 1)]
    [InlineData("updated:today", 2026, 12, 5, 2026, 12, 6)]
    [InlineData("updated:TODAY", 2026, 12, 5, 2026, 12, 6)]
    [InlineData("updated:yesterday", 2026, 12, 4, 2026, 12, 5)]
    [InlineData("created:2026-01-01..2026-03-31", 2026, 1, 1, 2026, 4, 1)]
    [InlineData("created:2026-01..2026-02", 2026, 1, 1, 2026, 3, 1)]
    public void A_date_covers_its_whole_day_month_or_year(string text, int fy, int fm, int fd, int ty, int tm, int td)
    {
        var range = SingleDate(text);

        Assert.Equal(Ms(fy, fm, fd), range.From);
        Assert.Equal(Ms(ty, tm, td), range.To);
    }

    [Fact]
    public void Field_names_choose_the_timestamp()
    {
        Assert.Equal(SearchDateField.Created, SingleDate("created:2026").Field);
        Assert.Equal(SearchDateField.Updated, SingleDate("Updated:2026").Field);
    }

    [Fact]
    public void Comparisons_use_the_start_or_end_of_the_day()
    {
        const SearchDateField created = SearchDateField.Created;
        Assert.Equal(new SearchDateRange(created, Ms(2026, 11, 6), null), SingleDate("created:>2026-11-05"));  // after
        Assert.Equal(new SearchDateRange(created, Ms(2026, 11, 5), null), SingleDate("created:>=2026-11-05")); // on or after
        Assert.Equal(new SearchDateRange(created, null, Ms(2026, 11, 5)), SingleDate("created:<2026-11-05"));  // before
        Assert.Equal(new SearchDateRange(created, null, Ms(2026, 11, 6)), SingleDate("created:<=2026-11-05")); // on or before
        Assert.Equal(new SearchDateRange(created, null, Ms(2027, 1, 1)), SingleDate("created:<=2026"));
    }

    [Theory]
    [InlineData("2026-11..")]
    [InlineData("2026-11..*")]
    public void Ranges_can_be_open_at_the_end(string value)
    {
        var range = SingleDate($"created:{value}");

        Assert.Equal(Ms(2026, 11, 1), range.From);
        Assert.Null(range.To);
    }

    [Theory]
    [InlineData("..2026-02")]
    [InlineData("*..2026-02")]
    public void Ranges_can_be_open_at_the_start(string value)
    {
        var range = SingleDate($"created:{value}");

        Assert.Null(range.From);
        Assert.Equal(Ms(2026, 3, 1), range.To);
    }

    [Theory]
    [InlineData("2h", 2026, 12, 5, 13, 30)]
    [InlineData("7d", 2026, 11, 28, 15, 30)]
    [InlineData("2w", 2026, 11, 21, 15, 30)]
    [InlineData("1m", 2026, 11, 5, 15, 30)]
    [InlineData("1y", 2025, 12, 5, 15, 30)]
    public void A_time_ago_means_since_then(string value, int y, int m, int d, int h, int min)
    {
        var range = SingleDate($"updated:{value}");

        Assert.Equal(Ms(y, m, d, h, min), range.From);
        Assert.Null(range.To);
    }

    [Fact]
    public void Comparing_with_a_time_ago_means_before_or_after_then()
    {
        var older = SingleDate("created:<1y");
        Assert.Null(older.From);
        Assert.Equal(Ms(2025, 12, 5, 15, 30), older.To);

        var between = SingleDate("updated:30d..7d");
        Assert.Equal(Ms(2026, 11, 5, 15, 30), between.From);
        Assert.Equal(Ms(2026, 11, 28, 15, 30), between.To);
    }

    [Fact]
    public void Months_ago_keep_the_day_where_the_month_has_it()
    {
        var march31 = new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero);

        var range = Assert.Single(Parse("updated:1m", now: march31).Dates);

        Assert.Equal(Ms(2026, 2, 28, 12), range.From);
    }

    [Fact]
    public void Several_filters_are_all_kept()
    {
        var query = Parse("created:2026 updated:7d is:pinned binder:Work #todo \"due soon\" report");

        Assert.Equal(2, query.Dates.Count);
        Assert.True(query.Pinned);
        Assert.Equal(new[] { "Work" }, query.Binders);
        Assert.Equal(new[] { "todo" }, query.Tags);
        Assert.Equal(new[] { "due soon", "report" }, query.Terms);
        Assert.Empty(query.Errors);
    }

    // ------------------------------------------------------------------------------- Time zones

    [Fact]
    public void Dates_are_days_in_the_users_time_zone()
    {
        // Summer time in London: local midnight is 23:00 UTC the day before.
        var july = SingleDate("created:2026-07-01", "Europe/London");
        Assert.Equal(Ms(2026, 6, 30, 23), july.From);
        Assert.Equal(Ms(2026, 7, 1, 23), july.To);

        // A month that spans the clocks going back: starts at BST midnight, ends at GMT midnight.
        var october = SingleDate("created:2026-10", "Europe/London");
        Assert.Equal(Ms(2026, 9, 30, 23), october.From);
        Assert.Equal(Ms(2026, 11, 1), october.To);
    }

    [Fact]
    public void Today_is_the_users_today()
    {
        // 15:30 UTC is already 00:30 on Sunday 6 December in Tokyo.
        var today = SingleDate("updated:today", "Asia/Tokyo");

        Assert.Equal(Ms(2026, 12, 6, offsetHours: 9), today.From);
        Assert.Equal(Ms(2026, 12, 7, offsetHours: 9), today.To);
    }

    [Fact]
    public void A_midnight_skipped_by_daylight_saving_starts_the_day_at_the_first_valid_time()
    {
        // São Paulo moved its clocks from 00:00 to 01:00 on 4 November 2018.
        var range = SingleDate("created:2018-11-04", "America/Sao_Paulo");

        Assert.Equal(Ms(2018, 11, 4, 1, offsetHours: -2), range.From);
        Assert.Equal(Ms(2018, 11, 5, offsetHours: -2), range.To);
    }

    [Theory]
    [InlineData("Europe/London", "Europe/London")]
    [InlineData(" Asia/Tokyo ", "Asia/Tokyo")]
    [InlineData("Etc/GMT+5", "Etc/GMT+5")]
    [InlineData(null, "UTC")]
    [InlineData("", "UTC")]
    [InlineData("Nowhere/Imaginary", "UTC")]
    [InlineData("../../etc/passwd", "UTC")]
    [InlineData("/etc/localtime", "UTC")]
    [InlineData("Europe/London\0", "UTC")]
    public void Time_zones_are_found_by_id_or_default_to_utc(string? id, string expected)
    {
        var zone = SearchQuery.FindTimeZone(id);

        if (expected == "UTC") Assert.Equal(TimeZoneInfo.Utc, zone);
        else Assert.Equal(TimeZoneInfo.FindSystemTimeZoneById(expected).BaseUtcOffset, zone.BaseUtcOffset);
    }

    [Fact]
    public void Windows_time_zone_ids_are_understood()
    {
        // The PowerToys extension may send a Windows id.
        var zone = SearchQuery.FindTimeZone("Tokyo Standard Time");

        Assert.Equal(TimeSpan.FromHours(9), zone.BaseUtcOffset);
    }
}
