using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SyncedNotes.Auth;
using SyncedNotes.Data;
using SyncedNotes.Sync;
using SyncedNotes.Tests.Infrastructure;
using static SyncedNotes.Tests.Infrastructure.Api;

namespace SyncedNotes.Tests;

/// <summary>Personal access tokens and the integration API (/api/v1/quick/*) they unlock.</summary>
public class ApiTokenTests(SyncedNotesFactory factory) : IClassFixture<SyncedNotesFactory>
{
    private HttpClient TokenClient(string? authorization)
    {
        var client = factory.CreateAnonymousClient(csrfHeader: false);
        if (authorization is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authorization);
        }
        return client;
    }

    private async Task<(TestUser User, HttpClient Session, HttpClient Api)> NewUserWithTokenAsync()
    {
        var user = await factory.CreateUserAsync();
        var session = factory.CreateClientFor(user);
        var created = await (await session.PostJsonAsync("/api/account/tokens", new { name = "PowerToys" })).ReadJsonAsync();
        return (user, session, TokenClient($"Bearer {created.Str("token")}"));
    }

    private static Task<HttpResponseMessage> QuickAddAsync(HttpClient api, object body) => api.PostJsonAsync("/api/v1/quick/notes", body);

    private static async Task<List<JsonElement>> SearchAsync(HttpClient api, string query = "") =>
        (await api.GetJsonAsync($"/api/v1/quick/notes{query}")).EnumerateArray().ToList();

    /// <summary>Asserts which notes a search finds, in any order.</summary>
    private static async Task AssertFoundAsync(HttpClient api, string q, params Guid[] expected) =>
        await AssertFoundAsync(api, q, "", expected);

    private static async Task AssertFoundAsync(HttpClient api, string q, string extraQuery, params Guid[] expected)
    {
        var found = (await SearchAsync(api, $"?q={Uri.EscapeDataString(q)}{extraQuery}")).Select(r => r.GetProperty("id").GetGuid());
        Assert.True(expected.Order().SequenceEqual(found.Order()), $"Search \"{q}\"{extraQuery} found {found.Count()} notes, expected {expected.Length}.");
    }

    private static long Ms(int year, int month, int day, int hour = 0) =>
        new DateTimeOffset(year, month, day, hour, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    // ------------------------------------------------------------------------------- Token management

    [Fact]
    public async Task Tokens_can_be_created_listed_used_and_revoked()
    {
        var user = await factory.CreateUserAsync();
        var session = factory.CreateClientFor(user);

        var before = NowMs();
        var created = await (await session.PostJsonAsync("/api/account/tokens", new { name = "  PowerToys  " })).ReadJsonAsync();
        var token = created.Str("token");
        var id = created.GetProperty("id").GetGuid();
        Assert.StartsWith(ApiTokenDefaults.TokenPrefix, token);
        Assert.InRange(token.Length, 40, 100);
        Assert.Equal(token[..10], created.Str("prefix"));
        Assert.Equal("PowerToys", created.Str("name"));
        Assert.InRange(created.GetProperty("createdAt").GetInt64(), before, NowMs());

        // Only a hash is stored.
        var row = await factory.WithDbAsync(db => db.ApiTokens.AsNoTracking().SingleAsync(t => t.Id == id));
        Assert.Equal(ApiTokenService.Hash(token), row.TokenHash);
        Assert.NotEqual(token, row.TokenHash);

        var listed = Assert.Single((await session.GetJsonAsync("/api/account/tokens")).EnumerateArray());
        Assert.Equal(id, listed.GetProperty("id").GetGuid());
        Assert.Equal(created.Str("prefix"), listed.Str("prefix"));
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("lastUsedAt").ValueKind);
        Assert.False(listed.TryGetProperty("token", out _));
        Assert.False(listed.TryGetProperty("tokenHash", out _));

        var api = TokenClient($"Bearer {token}");
        await api.GetAsync("/api/v1/quick/notes").AssertStatusAsync(HttpStatusCode.OK);
        var used = Assert.Single((await session.GetJsonAsync("/api/account/tokens")).EnumerateArray());
        Assert.InRange(used.GetProperty("lastUsedAt").GetInt64(), before, NowMs());
        // "bearer" is case-insensitive and surrounding whitespace is ignored.
        await TokenClient($"bearer   {token}  ").GetAsync("/api/v1/quick/binders").AssertStatusAsync(HttpStatusCode.OK);

        await session.DeleteAsync($"/api/account/tokens/{id}").AssertStatusAsync(HttpStatusCode.NoContent);
        await (await session.DeleteAsync($"/api/account/tokens/{id}")).ReadProblemAsync(HttpStatusCode.NotFound);
        await api.GetAsync("/api/v1/quick/notes").AssertStatusAsync(HttpStatusCode.Unauthorized);
        Assert.Empty((await session.GetJsonAsync("/api/account/tokens")).EnumerateArray());
    }

    [Theory]
    [InlineData(null, "Integration")]
    [InlineData("", "Integration")]
    [InlineData("   ", "Integration")]
    [InlineData("Raycast", "Raycast")]
    public async Task Token_names_default_to_integration(string? name, string expected)
    {
        var session = factory.CreateClientFor(await factory.CreateUserAsync());

        var created = await (await session.PostJsonAsync("/api/account/tokens", new { name })).ReadJsonAsync();

        Assert.Equal(expected, created.Str("name"));
    }

    [Fact]
    public async Task Token_names_are_capped_at_100_characters_and_each_user_may_have_25_tokens()
    {
        var user = await factory.CreateUserAsync();
        var session = factory.CreateClientFor(user);
        var first = await (await session.PostJsonAsync("/api/account/tokens", new { name = new string('n', 150) })).ReadJsonAsync();
        Assert.Equal(new string('n', 100), first.Str("name"));

        await factory.WithScopeAsync(async sp =>
        {
            var tokens = sp.GetRequiredService<ApiTokenService>();
            for (var i = 1; i < ApiTokenService.MaxTokensPerUser; i++) await tokens.CreateAsync(user.Id, $"t{i}");
        });

        var (title, _) = await (await session.PostJsonAsync("/api/account/tokens", new { name = "one too many" }))
            .ReadProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal("You have too many tokens. Revoke one first.", title);
        Assert.Equal(ApiTokenService.MaxTokensPerUser, (await session.GetJsonAsync("/api/account/tokens")).GetArrayLength());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer")]
    [InlineData("Bearer ")]
    [InlineData("Bearer not-a-token")]
    [InlineData("Bearer snp_")]
    [InlineData("Bearer snp_doesnotexist0000000000000000000000000000")]
    [InlineData("Bearer SNP_doesnotexist0000000000000000000000000000")]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("snp_missing-scheme")]
    public async Task Missing_malformed_or_unknown_tokens_are_unauthorized(string? authorization)
    {
        var api = TokenClient(authorization);

        var response = await api.GetAsync("/api/v1/quick/notes");

        await response.AssertStatusAsync(HttpStatusCode.Unauthorized);
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
        await QuickAddAsync(api, new { title = "nope" }).AssertStatusAsync(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Overlong_tokens_are_rejected_before_any_lookup()
    {
        var api = TokenClient("Bearer snp_" + new string('a', 200));

        await api.GetAsync("/api/v1/quick/binders").AssertStatusAsync(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Token_management_requires_a_browser_session()
    {
        var anonymous = factory.CreateAnonymousClient();

        await anonymous.GetAsync("/api/account/tokens").AssertStatusAsync(HttpStatusCode.Unauthorized);
        await anonymous.PostJsonAsync("/api/account/tokens", new { name = "x" }).AssertStatusAsync(HttpStatusCode.Unauthorized);
    }

    // ------------------------------------------------------------------------------- Quick add

    [Fact]
    public async Task Quick_add_creates_a_note_that_syncs_to_the_users_devices()
    {
        var (_, session, api) = await NewUserWithTokenAsync();
        var work = NewBinder("Work");
        var existing = NewNote("Existing");
        existing.SortOrder = -10;
        var seeded = await session.PushAsync(binders: [work, NewBinder("Home")], notes: [existing]);

        var response = await QuickAddAsync(api, new
        {
            content = "# Groceries\r\n- milk\r\n- eggs",
            binder = "  work ",
            tags = new[] { "#errands", "errands", " shopping " },
            pinned = true,
        });

        var body = await response.ReadJsonAsync(HttpStatusCode.Created);
        var id = body.GetProperty("id").GetGuid();
        var url = body.Str("url");
        Assert.Equal("Groceries", body.Str("title"));
        Assert.Equal($"http://localhost/#/note/{id}", url);
        Assert.EndsWith($"/#/note/{id}", url);
        Assert.Equal(url, response.Headers.Location!.ToString());

        var pull = await session.PullAsync(since: seeded.Cursor);
        var note = Assert.Single(pull.Notes);
        Assert.Equal(id, note.Id);
        Assert.Equal("Groceries", note.Title);
        Assert.Equal("# Groceries\n- milk\n- eggs", note.Content);
        Assert.Equal(work.Id, note.BinderId);
        Assert.Equal(new[] { "errands", "shopping" }, note.Tags);
        Assert.True(note.Pinned);
        Assert.True(note.SortOrder < existing.SortOrder, "quick notes go to the top of the list");
        Assert.True(note.Rev > seeded.Cursor);
        Assert.Equal(note.Rev, pull.Cursor);
    }

    [Fact]
    public async Task Quick_add_derives_a_title_from_the_first_meaningful_line()
    {
        var (_, session, api) = await NewUserWithTokenAsync();

        async Task<string> TitleOf(object request) =>
            (await (await QuickAddAsync(api, request)).ReadJsonAsync(HttpStatusCode.Created)).Str("title");

        Assert.Equal("Explicit title", await TitleOf(new { title = "  Explicit title  ", content = "# Ignored heading" }));
        Assert.Equal("Call Bob about the report", await TitleOf(new { content = "\n   \n> - [ ] 1. Call Bob about the report\nmore" }));
        Assert.Equal(new string('x', 80) + "…", await TitleOf(new { content = new string('x', 100) }));
        Assert.Equal("Quick note", await TitleOf(new { content = "```\n```" }));
        Assert.Equal("Only a title", await TitleOf(new { title = "Only a title" }));
        Assert.Equal(5, (await session.PullAsync()).Notes.Count);
    }

    [Fact]
    public async Task Quick_add_validates_its_input()
    {
        var (_, session, api) = await NewUserWithTokenAsync();

        var (emptyTitle, _) = await (await QuickAddAsync(api, new { })).ReadProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal("A note needs a title or some content.", emptyTitle);
        await (await QuickAddAsync(api, new { title = "   ", content = " \n\t " })).ReadProblemAsync(HttpStatusCode.BadRequest);
        var (largeTitle, _) = await (await QuickAddAsync(api, new { title = "big", content = new string('a', NoteLimits.MaxContentLength + 1) }))
            .ReadProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal("The note is too large.", largeTitle);
        Assert.Empty((await session.PullAsync()).Notes);

        // An unknown binder name just leaves the note unfiled.
        var created = await (await QuickAddAsync(api, new { title = "Somewhere", binder = "Nonexistent" })).ReadJsonAsync(HttpStatusCode.Created);
        Assert.Null((await session.FindNoteAsync(created.GetProperty("id").GetGuid()))!.BinderId);
    }

    // ------------------------------------------------------------------------------- Search and binders

    [Fact]
    public async Task Search_matches_title_content_or_tag_and_skips_archived_trashed_and_deleted_notes()
    {
        var (_, session, api) = await NewUserWithTokenAsync();
        var projects = NewBinder("Projects");
        var title = NewNote("Quarterly report", "numbers", binderId: projects.Id);
        var content = NewNote("Ideas", "Write the REPORT intro");
        var tag = NewNote("Misc", "nothing here", tags: ["report-2026"]);
        var pinned = NewNote("Pinned report");
        pinned.Pinned = true;
        var archived = NewNote("Archived report");
        archived.Archived = true;
        var trashed = NewNote("Trashed report");
        trashed.TrashedAt = NowMs();
        var deleted = NewNote("Deleted report");
        var unrelated = NewNote("Unrelated", "nothing");
        var created = await session.PushAsync(binders: [projects], notes: [title, content, tag, pinned, archived, trashed, deleted, unrelated]);
        await session.PushNotesAsync(DeleteOf(created.Notes.Single(n => n.Id == deleted.Id)));

        var results = await SearchAsync(api, "?q=report");

        var ids = results.Select(r => r.GetProperty("id").GetGuid()).ToList();
        Assert.Equal(new HashSet<Guid> { title.Id, content.Id, tag.Id, pinned.Id }, ids.ToHashSet());
        Assert.Equal(pinned.Id, ids[0]); // pinned notes first
        var report = results.Single(r => r.GetProperty("id").GetGuid() == title.Id);
        Assert.Equal("Quarterly report", report.Str("title"));
        Assert.Equal("numbers", report.Str("snippet"));
        Assert.Equal("Projects", report.Str("binder"));
        Assert.Equal($"http://localhost/#/note/{title.Id}", report.Str("url"));
        Assert.False(report.GetProperty("pinned").GetBoolean());
        Assert.Equal(title.UpdatedAt, report.GetProperty("updatedAt").GetInt64());
        Assert.Equal(new[] { "report-2026" }, results.Single(r => r.GetProperty("id").GetGuid() == tag.Id)
            .GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(JsonValueKind.Null, results.Single(r => r.GetProperty("id").GetGuid() == content.Id).GetProperty("binder").ValueKind);

        // Without a query: every live note (up to the limit).
        var all = await SearchAsync(api);
        Assert.Equal(5, all.Count);
        Assert.Equal(2, (await SearchAsync(api, "?limit=2")).Count);
        Assert.Single(await SearchAsync(api, "?limit=0"));
        Assert.Empty(await SearchAsync(api, "?q=zzz-no-match"));
    }

    [Fact]
    public async Task Search_treats_like_wildcards_literally_and_caps_the_page_size()
    {
        var (_, session, api) = await NewUserWithTokenAsync();
        var percent = NewNote("100% done");
        var underscore = NewNote("snake_case");
        var others = Enumerable.Range(0, 60).Select(i => NewNote($"filler {i}")).ToList();
        await session.PushAsync(notes: [percent, underscore, .. others]);

        Assert.Equal(new[] { percent.Id }, (await SearchAsync(api, "?q=%25")).Select(r => r.GetProperty("id").GetGuid()));
        Assert.Equal(new[] { underscore.Id }, (await SearchAsync(api, "?q=_")).Select(r => r.GetProperty("id").GetGuid()));
        Assert.Equal(50, (await SearchAsync(api, "?limit=500")).Count);
        Assert.Equal(20, (await SearchAsync(api)).Count); // default page size
    }

    [Fact]
    public async Task Search_snippets_are_short_plain_text()
    {
        var (_, session, api) = await NewUserWithTokenAsync();
        var markdown = NewNote("Formatted", "## Heading\n**bold** and [a link](https://example.com) ![img](/attachments/x) `code`");
        var longNote = NewNote("Long", string.Join(' ', Enumerable.Repeat("lorem ipsum", 100)));
        await session.PushNotesAsync(markdown, longNote);

        var results = (await SearchAsync(api)).ToDictionary(r => r.GetProperty("id").GetGuid(), r => r.Str("snippet"));

        Assert.Equal("Heading bold and a link code", results[markdown.Id]);
        Assert.EndsWith("…", results[longNote.Id]);
        Assert.InRange(results[longNote.Id].Length, 100, 161);
    }

    [Fact]
    public async Task Search_needs_every_word_and_matches_quoted_phrases_as_written()
    {
        var (_, session, api) = await NewUserWithTokenAsync();
        var phrase = NewNote("Gym", "Leg day on Monday");
        var scattered = NewNote("Week", "A day off, then leg stretches");
        var oneWord = NewNote("Other", "just a day");
        await session.PushNotesAsync(phrase, scattered, oneWord);

        await AssertFoundAsync(api, "leg day", phrase.Id, scattered.Id);
        await AssertFoundAsync(api, "\"leg day\"", phrase.Id);
        await AssertFoundAsync(api, "\"LEG DAY\" monday", phrase.Id);
        await AssertFoundAsync(api, "\"leg day", phrase.Id); // unclosed while typing
        await AssertFoundAsync(api, "\"day leg\"");
    }

    [Fact]
    public async Task Search_filters_by_tag_binder_and_pinned()
    {
        var (_, session, api) = await NewUserWithTokenAsync();
        var work = NewBinder("Work");
        var workshop = NewBinder("Workshop");
        var side = NewBinder("Side projects");
        var plan = NewNote("Plan", "x", binderId: work.Id, tags: ["Health"]);
        plan.Pinned = true;
        var bench = NewNote("Bench", "x", binderId: workshop.Id, tags: ["healthy-eating"]);
        var idea = NewNote("App idea", "x", binderId: side.Id);
        var loose = NewNote("Loose", "x", tags: ["other"]);
        await session.PushAsync(binders: [work, workshop, side], notes: [plan, bench, idea, loose]);

        await AssertFoundAsync(api, "#health", plan.Id, bench.Id);
        await AssertFoundAsync(api, "#healthy", bench.Id);
        await AssertFoundAsync(api, "binder:work", plan.Id); // an exact name wins…
        await AssertFoundAsync(api, "binder:WO", plan.Id, bench.Id); // …otherwise names that start with it
        await AssertFoundAsync(api, "binder:\"side projects\"", idea.Id);
        await AssertFoundAsync(api, "is:pinned", plan.Id);
        await AssertFoundAsync(api, "binder:wo #healthy bench", bench.Id);
        await AssertFoundAsync(api, "binder:", plan.Id, bench.Id, idea.Id, loose.Id); // still being typed
        await AssertFoundAsync(api, "binder:garden");
        await AssertFoundAsync(api, "binder:work binder:workshop");
        await AssertFoundAsync(api, "is:archived"); // not a filter: matches nothing
    }

    [Fact]
    public async Task Search_finds_notes_with_images_and_still_fills_the_page()
    {
        var (_, session, api) = await NewUserWithTokenAsync();
        var now = NowMs();
        NoteChange Note(string title, string content, int minutesAgo)
        {
            var note = NewNote(title, content);
            note.UpdatedAt = now - minutesAgo * 60_000L;
            return note;
        }
        var markdown = Note("Diagram", "See ![chart](/attachments/1b9e4f7a-0000-0000-0000-000000000000) here", 30);
        var html = Note("Html", "<img src=\"https://example.com/a.png\">", 40);
        var older = Note("Older", "![photo](https://example.com/b.jpg)", 50);
        // These look like images to SQL's LIKE but aren't, and they're newer than every note that has one.
        var lookalikes = Enumerable.Range(0, 3).Select(i => Note($"Lookalike {i}", "Wow![not an image] and a [link](https://example.com)", i)).ToList();
        var plain = Note("Plain", "no pictures", 1);
        await session.PushNotesAsync([markdown, html, older, plain, .. lookalikes]);

        await AssertFoundAsync(api, "has:image", markdown.Id, html.Id, older.Id);
        await AssertFoundAsync(api, "has:image chart", markdown.Id);
        var page = (await SearchAsync(api, "?q=has:image&limit=2")).Select(r => r.GetProperty("id").GetGuid());
        Assert.Equal(new[] { markdown.Id, html.Id }, page); // the newest two
    }

    [Fact]
    public async Task Search_filters_by_created_and_updated_dates_in_the_users_time_zone()
    {
        var (_, session, api) = await NewUserWithTokenAsync();
        var day = 24 * 3600_000L;
        // 20:00 UTC on 9 March 2025 is already 10 March in Tokyo.
        var evening = NewNote("Evening");
        evening.CreatedAt = Ms(2025, 3, 9, 20);
        evening.UpdatedAt = NowMs() - 3 * day;
        var nextDay = NewNote("Next day");
        nextDay.CreatedAt = Ms(2025, 3, 10, 12);
        nextDay.UpdatedAt = NowMs() - 10 * day;
        var old = NewNote("Old");
        old.CreatedAt = old.UpdatedAt = Ms(2024, 1, 1, 9);
        await session.PushNotesAsync(evening, nextDay, old);

        await AssertFoundAsync(api, "created:2025-03-10", nextDay.Id); // UTC by default
        await AssertFoundAsync(api, "created:2025-03-10", "&tz=Asia%2FTokyo", evening.Id, nextDay.Id);
        await AssertFoundAsync(api, "created:2025-03-10", "&tz=Tokyo%20Standard%20Time", evening.Id, nextDay.Id);
        await AssertFoundAsync(api, "created:2025-03-10", "&tz=Not%2FA_Zone", nextDay.Id); // unknown zones fall back to UTC
        await AssertFoundAsync(api, "created:2025-03", evening.Id, nextDay.Id);
        await AssertFoundAsync(api, "created:2025-01-01..2025-03-09", evening.Id);
        await AssertFoundAsync(api, "created:<2025", old.Id);
        await AssertFoundAsync(api, "created:>=2025 updated:7d", evening.Id);
        await AssertFoundAsync(api, "updated:..2024-12-31", old.Id);
        await AssertFoundAsync(api, "updated:>2024", evening.Id, nextDay.Id);
        await AssertFoundAsync(api, "created:2025-02-30"); // can't be read: matches nothing
    }

    [Fact]
    public async Task Binders_endpoint_lists_live_binders_in_sort_order()
    {
        var (_, session, api) = await NewUserWithTokenAsync();
        var b = NewBinder("Beta");
        b.SortOrder = 2;
        var a = NewBinder("Alpha");
        a.SortOrder = 1;
        var gone = NewBinder("Gone");
        await session.PushAsync(binders: [b, a, gone]);
        var delete = NewBinder("Gone", id: gone.Id);
        delete.Deleted = true;
        await session.PushAsync(binders: [delete]);

        var binders = (await api.GetJsonAsync("/api/v1/quick/binders")).EnumerateArray().ToList();

        Assert.Equal(new[] { "Alpha", "Beta" }, binders.Select(x => x.Str("name")));
        Assert.Equal(new[] { a.Id, b.Id }, binders.Select(x => x.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task The_integration_api_is_rate_limited_per_token()
    {
        var (_, session, api) = await NewUserWithTokenAsync();
        var second = await (await session.PostJsonAsync("/api/account/tokens", new { name = "second" })).ReadJsonAsync();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 121; i++) statuses.Add((await api.GetAsync("/api/v1/quick/binders")).StatusCode);

        Assert.All(statuses.Take(120), s => Assert.Equal(HttpStatusCode.OK, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[120]);
        await TokenClient($"Bearer {second.Str("token")}").GetAsync("/api/v1/quick/binders").AssertStatusAsync(HttpStatusCode.OK);
    }
}
