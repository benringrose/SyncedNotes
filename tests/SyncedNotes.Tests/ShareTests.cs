using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using SyncedNotes.Data;
using SyncedNotes.Services;
using SyncedNotes.Sync;
using SyncedNotes.Tests.Infrastructure;
using static SyncedNotes.Tests.Infrastructure.Api;

namespace SyncedNotes.Tests;

/// <summary>Shared helpers for the public link tests.</summary>
internal static class Sharing
{
    public const string Unavailable = "This link isn't available";

    public static async Task<(TestUser User, HttpClient Client, NoteDto Note)> UserWithNoteAsync(
        this SyncedNotesFactory factory, string title = "Trip plan", string content = "# Day one\n\nVisit the **museum** at noon")
    {
        var user = await factory.CreateUserAsync();
        var client = factory.CreateClientFor(user);
        var change = NewNote(title, content);
        var note = (await client.PushNotesAsync(change)).Notes.Single(n => n.Id == change.Id);
        return (user, client, note);
    }

    public static async Task<HttpResponseMessage> CreateShareAsync(this HttpClient client, Guid noteId, int? hours = 24) =>
        await client.PostJsonAsync("/api/shares", new { noteId, expiresInHours = hours });

    public static async Task<JsonElement> ShareAsync(this HttpClient client, Guid noteId, int? hours = 24) =>
        await (await client.CreateShareAsync(noteId, hours)).ReadJsonAsync(HttpStatusCode.Created);

    public static string Path(JsonElement share) => new Uri(share.Str("url")).AbsolutePath;

    public static Guid Id(JsonElement share) => share.GetProperty("id").GetGuid();

    public static async Task<List<JsonElement>> ListSharesAsync(this HttpClient client, Guid? noteId = null) =>
        (await client.GetJsonAsync($"/api/shares{(noteId is null ? "" : $"?noteId={noteId}")}")).EnumerateArray().ToList();

    /// <summary>Opens a public link as an anonymous visitor.</summary>
    public static Task<HttpResponseMessage> VisitAsync(this SyncedNotesFactory factory, string path) =>
        factory.CreateAnonymousClient().GetAsync(path);

    public static async Task<string> VisitOkAsync(this SyncedNotesFactory factory, string path)
    {
        var response = await factory.VisitAsync(path);
        await response.AssertStatusAsync(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    public static async Task AssertUnavailableAsync(this SyncedNotesFactory factory, string path)
    {
        var response = await factory.VisitAsync(path);
        await response.AssertStatusAsync(HttpStatusCode.NotFound);
        Assert.Contains(Unavailable, await response.Content.ReadAsStringAsync());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
    }

    public static async Task<NoteDto> TrashAsync(this HttpClient client, NoteDto note, long? trashedAt)
    {
        var change = EditOf(note, SyncFields.TrashedAt);
        change.TrashedAt = trashedAt;
        return (await client.PushNotesAsync(change)).Notes.Single(n => n.Id == note.Id);
    }
}

/// <summary>Read-only public links: creating them, what visitors see, and when links stop working.</summary>
public class ShareTests(SyncedNotesFactory factory) : IClassFixture<SyncedNotesFactory>
{
    [Fact]
    public async Task A_shared_note_can_be_read_without_signing_in()
    {
        var (_, client, note) = await factory.UserWithNoteAsync();

        var before = NowMs();
        var response = await client.CreateShareAsync(note.Id, hours: 24);
        var share = await response.ReadJsonAsync(HttpStatusCode.Created);
        var url = share.Str("url");
        Assert.Matches("^http://localhost/s/[A-Za-z0-9_-]{32}$", url);
        Assert.Equal(url, response.Headers.Location!.ToString());
        Assert.Equal(note.Id, share.GetProperty("noteId").GetGuid());
        Assert.Equal("Trip plan", share.Str("noteTitle"));
        Assert.True(share.GetProperty("active").GetBoolean());
        Assert.False(share.GetProperty("expired").GetBoolean());
        Assert.False(share.GetProperty("noteInTrash").GetBoolean());
        Assert.Equal(0, share.GetProperty("viewCount").GetInt64());
        Assert.InRange(share.GetProperty("expiresAt").GetInt64(), before + 24 * 3_600_000L, NowMs() + 24 * 3_600_000L);

        var page = await factory.VisitAsync(Sharing.Path(share));
        await page.AssertStatusAsync(HttpStatusCode.OK);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        Assert.Equal("no-store", page.Headers.CacheControl!.ToString());
        Assert.Equal("noindex, nofollow, noarchive", Assert.Single(page.Headers.GetValues("X-Robots-Tag")));
        Assert.Contains("script-src 'self'", Assert.Single(page.Headers.GetValues("Content-Security-Policy")));
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("<title>Trip plan · SyncedNotes</title>", html);
        Assert.Contains("<meta name=\"robots\" content=\"noindex, nofollow, noarchive\" />", html);
        Assert.Contains("<meta property=\"og:description\" content=\"Day one Visit the museum at noon\" />", html);
        // The text is in the page (encoded, newlines as &#xA;), so it can be read even before the script renders it.
        Assert.Contains(">\n# Day one&#xA;&#xA;Visit the **museum** at noon</pre>", html);
        // Visitors aren't offered the app: no manifest, and so no install prompt or service worker.
        Assert.DoesNotContain("manifest", html);
    }

    [Fact]
    public async Task The_public_page_shows_only_the_note_not_its_tags_binder_or_owner()
    {
        var user = await factory.CreateUserAsync("sharing_owner_" + Guid.NewGuid().ToString("N")[..6]);
        var client = factory.CreateClientFor(user);
        var binder = NewBinder("Secret projects");
        var change = NewNote("Shopping list", "Milk", binderId: binder.Id, tags: ["private-tag"]);
        await client.PushAsync(notes: [change], binders: [binder]);

        var html = await factory.VisitOkAsync(Sharing.Path(await client.ShareAsync(change.Id)));

        Assert.Contains("Shopping list", html);
        Assert.DoesNotContain("Secret projects", html);
        Assert.DoesNotContain("private-tag", html);
        Assert.DoesNotContain(user.UserName, html);
        Assert.DoesNotContain(user.Id, html);
    }

    [Fact]
    public async Task Note_text_is_html_encoded_on_the_public_page()
    {
        var (_, client, note) = await factory.UserWithNoteAsync(
            title: "<script>alert(1)</script>",
            content: "</pre><script>alert(2)</script><img src=x onerror=alert(3)> \" onload=\"x");

        var html = await factory.VisitOkAsync(Sharing.Path(await client.ShareAsync(note.Id)));

        Assert.DoesNotContain("<script>alert", html);
        Assert.DoesNotContain("<img src=x", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; · SyncedNotes</title>", html);
        Assert.Contains("&lt;/pre&gt;&lt;script&gt;alert(2)&lt;/script&gt;&lt;img src=x onerror=alert(3)&gt;", html);
        // Every script on the page is a file from this site (the CSP blocks inline script anyway).
        foreach (Match script in Regex.Matches(html, "<script(?<attrs>[^>]*)>(?<body>.*?)</script>", RegexOptions.Singleline))
        {
            Assert.Matches("src=\"/(js|lib)/", script.Groups["attrs"].Value);
            Assert.True(string.IsNullOrWhiteSpace(script.Groups["body"].Value));
        }
    }

    [Fact]
    public async Task The_link_always_shows_the_latest_synced_text()
    {
        var (_, client, note) = await factory.UserWithNoteAsync(content: "First draft");
        var path = Sharing.Path(await client.ShareAsync(note.Id));
        Assert.Contains("First draft", await factory.VisitOkAsync(path));

        var edit = EditOf(note, SyncFields.Content);
        edit.Content = "Second draft";
        await client.PushNotesAsync(edit);

        var html = await factory.VisitOkAsync(path);
        Assert.Contains("Second draft", html);
        Assert.DoesNotContain("First draft", html);
    }

    [Fact]
    public async Task Visits_are_counted_for_the_owner()
    {
        var (user, client, note) = await factory.UserWithNoteAsync();
        var share = await client.ShareAsync(note.Id);

        var before = NowMs();
        await factory.VisitOkAsync(Sharing.Path(share));
        await factory.CreateClientFor(await factory.CreateUserAsync()).GetAsync(Sharing.Path(share)).AssertStatusAsync(HttpStatusCode.OK);
        // The owner opening their own link, signed in or locked, isn't counted.
        await client.GetAsync(Sharing.Path(share)).AssertStatusAsync(HttpStatusCode.OK);
        await factory.CreateClientFor(user, locked: true).GetAsync(Sharing.Path(share)).AssertStatusAsync(HttpStatusCode.OK);

        var listed = Assert.Single(await client.ListSharesAsync());
        Assert.Equal(2, listed.GetProperty("viewCount").GetInt64());
        Assert.InRange(listed.GetProperty("lastViewedAt").GetInt64(), before, NowMs());
    }

    [Fact]
    public async Task Turned_off_links_stop_working_at_once_and_for_good()
    {
        var (_, client, note) = await factory.UserWithNoteAsync();
        var share = await client.ShareAsync(note.Id);
        await factory.VisitOkAsync(Sharing.Path(share));

        await client.DeleteAsync($"/api/shares/{Sharing.Id(share)}").AssertStatusAsync(HttpStatusCode.NoContent);

        await factory.AssertUnavailableAsync(Sharing.Path(share));
        Assert.Empty(await client.ListSharesAsync());
        await (await client.DeleteAsync($"/api/shares/{Sharing.Id(share)}")).ReadProblemAsync(HttpStatusCode.NotFound);

        // Sharing the note again makes a new link; the old one stays dead.
        var again = await client.ShareAsync(note.Id);
        Assert.NotEqual(Sharing.Path(share), Sharing.Path(again));
        await factory.VisitOkAsync(Sharing.Path(again));
        await factory.AssertUnavailableAsync(Sharing.Path(share));
    }

    [Theory]
    [InlineData("/s/abc")]
    [InlineData("/s/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]             // well-formed but unknown
    [InlineData("/s/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAA.A")]             // not a token character
    [InlineData("/s/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Unknown_links_look_exactly_like_links_that_were_turned_off(string path)
    {
        var (_, client, note) = await factory.UserWithNoteAsync();
        var share = await client.ShareAsync(note.Id);
        await client.DeleteAsync($"/api/shares/{Sharing.Id(share)}").AssertStatusAsync(HttpStatusCode.NoContent);

        var revoked = await factory.VisitAsync(Sharing.Path(share));
        var unknown = await factory.VisitAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(await revoked.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Links_stop_working_while_the_note_is_in_the_trash()
    {
        var (_, client, note) = await factory.UserWithNoteAsync();
        var share = await client.ShareAsync(note.Id);

        var trashed = await client.TrashAsync(note, NowMs());
        await factory.AssertUnavailableAsync(Sharing.Path(share));
        var listed = Assert.Single(await client.ListSharesAsync());
        Assert.True(listed.GetProperty("noteInTrash").GetBoolean());
        Assert.False(listed.GetProperty("active").GetBoolean());

        // New links can't be made for a note in the trash.
        var (title, _) = await (await client.CreateShareAsync(note.Id)).ReadProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal("Notes in the trash can't be shared.", title);

        await client.TrashAsync(trashed, trashedAt: null);
        await factory.VisitOkAsync(Sharing.Path(share));
    }

    [Fact]
    public async Task Deleting_a_note_forever_deletes_its_links_even_if_another_device_brings_it_back()
    {
        var (_, client, note) = await factory.UserWithNoteAsync();
        var share = await client.ShareAsync(note.Id);
        await client.ShareAsync(note.Id);

        await client.PushNotesAsync(DeleteOf(note));

        await factory.AssertUnavailableAsync(Sharing.Path(share));
        Assert.Equal(0, await factory.WithDbAsync(db => db.NoteShares.CountAsync(s => s.NoteId == note.Id)));

        // A device that edited the note offline brings it back (no writing is ever lost)...
        var offlineEdit = EditOf(note, SyncFields.Content);
        offlineEdit.Content = "Edited offline";
        await client.PushNotesAsync(offlineEdit);
        Assert.Equal("Edited offline", (await client.FindNoteAsync(note.Id))!.Content);
        // ...but its old public link stays dead.
        await factory.AssertUnavailableAsync(Sharing.Path(share));
    }

    [Fact]
    public async Task Creating_a_link_needs_a_note_of_your_own_that_has_synced()
    {
        var (_, client, _) = await factory.UserWithNoteAsync();

        var (title, detail) = await (await client.CreateShareAsync(Guid.NewGuid())).ReadProblemAsync(HttpStatusCode.NotFound);
        Assert.Equal("Note not found.", title);
        Assert.Contains("sync", detail);
        await (await client.PostJsonAsync("/api/shares", new { })).ReadProblemAsync(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(ShareService.MaxExpiryHours + 1)]
    [InlineData(int.MaxValue)]
    public async Task Expiry_times_out_of_range_are_rejected(int hours)
    {
        var (_, client, note) = await factory.UserWithNoteAsync();
        var share = await client.ShareAsync(note.Id);

        var (title, _) = await (await client.CreateShareAsync(note.Id, hours)).ReadProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal("Choose when the link expires.", title);
        await (await client.PutJsonAsync($"/api/shares/{Sharing.Id(share)}", new { expiresInHours = hours }))
            .ReadProblemAsync(HttpStatusCode.BadRequest);
        Assert.Single(await client.ListSharesAsync());
    }

    [Fact]
    public async Task Links_can_last_up_to_a_year_or_never_expire()
    {
        var (_, client, note) = await factory.UserWithNoteAsync();

        var longest = await client.ShareAsync(note.Id, ShareService.MaxExpiryHours);
        Assert.InRange(longest.GetProperty("expiresAt").GetInt64() - NowMs(), 365L * 24 * 3_600_000, 366L * 24 * 3_600_000);

        var forever = await client.ShareAsync(note.Id, hours: null);
        Assert.Equal(JsonValueKind.Null, forever.GetProperty("expiresAt").ValueKind);
        await factory.VisitOkAsync(Sharing.Path(forever));
    }

    [Fact]
    public async Task Links_can_be_listed_per_note_and_turned_off_per_note_or_all_at_once()
    {
        var (_, client, first) = await factory.UserWithNoteAsync("First");
        var secondChange = NewNote("Second");
        await client.PushNotesAsync(secondChange);
        var a = await client.ShareAsync(first.Id);
        var b = await client.ShareAsync(first.Id, hours: null);
        var c = await client.ShareAsync(secondChange.Id);

        Assert.Equal(new[] { a, b, c }.Select(Sharing.Id).Order(), (await client.ListSharesAsync()).Select(Sharing.Id).Order());
        Assert.Equal(new[] { a, b }.Select(Sharing.Id).Order(), (await client.ListSharesAsync(first.Id)).Select(Sharing.Id).Order());

        var deleted = await client.DeleteAsync($"/api/shares?noteId={first.Id}");
        Assert.Equal(2, (await deleted.ReadJsonAsync()).GetProperty("deleted").GetInt32());
        await factory.AssertUnavailableAsync(Sharing.Path(a));
        await factory.AssertUnavailableAsync(Sharing.Path(b));
        await factory.VisitOkAsync(Sharing.Path(c));

        var all = await client.DeleteAsync("/api/shares");
        Assert.Equal(1, (await all.ReadJsonAsync()).GetProperty("deleted").GetInt32());
        await factory.AssertUnavailableAsync(Sharing.Path(c));
    }

    [Fact]
    public async Task Each_user_has_a_limit_on_links()
    {
        var (user, client, note) = await factory.UserWithNoteAsync();
        await factory.WithDbAsync(async db =>
        {
            for (var i = 0; i < ShareService.MaxSharesPerUser; i++)
            {
                db.NoteShares.Add(new NoteShare
                {
                    Id = Guid.NewGuid(), UserId = user.Id, NoteId = note.Id, Token = ShareService.NewToken(), CreatedAt = NowMs(),
                });
            }
            await db.SaveChangesAsync();
        });

        var (title, _) = await (await client.CreateShareAsync(note.Id)).ReadProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal("You have too many links.", title);
    }

    [Fact]
    public void Tokens_are_long_random_and_unique()
    {
        var tokens = Enumerable.Range(0, 1000).Select(_ => ShareService.NewToken()).ToList();

        Assert.All(tokens, t => Assert.Matches("^[A-Za-z0-9_-]{32}$", t));
        Assert.All(tokens, t => Assert.True(ShareService.IsWellFormedToken(t)));
        Assert.Equal(tokens.Count, tokens.Distinct().Count());
    }

    [Fact]
    public async Task Deleting_the_account_turns_off_its_links()
    {
        var (user, client, note) = await factory.UserWithNoteAsync();
        var share = await client.ShareAsync(note.Id);

        await client.PostJsonAsync("/api/account/delete", new { confirmUserName = user.UserName }).AssertStatusAsync(HttpStatusCode.OK);

        await factory.AssertUnavailableAsync(Sharing.Path(share));
        Assert.Equal(0, await factory.WithDbAsync(db => db.NoteShares.CountAsync(s => s.UserId == user.Id)));
    }
}

/// <summary>Link expiry, on a fake clock.</summary>
public sealed class ShareExpiryTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly SyncedNotesFactory _factory;

    public ShareExpiryTests() => _factory = new SyncedNotesFactory(new FactoryOptions { Clock = _clock });

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Links_stop_working_when_they_expire_and_can_be_extended()
    {
        var (_, client, note) = await _factory.UserWithNoteAsync();
        var share = await client.ShareAsync(note.Id, hours: 1);
        var path = Sharing.Path(share);
        Assert.Equal(_clock.GetUtcNow().ToUnixTimeMilliseconds() + 3_600_000, share.GetProperty("expiresAt").GetInt64());

        _clock.Advance(TimeSpan.FromMinutes(59));
        await _factory.VisitOkAsync(path);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _factory.AssertUnavailableAsync(path);
        var listed = Assert.Single(await client.ListSharesAsync());
        Assert.True(listed.GetProperty("expired").GetBoolean());
        Assert.False(listed.GetProperty("active").GetBoolean());

        // Extending counts from now, and brings the same link back.
        var extended = await (await client.PutJsonAsync($"/api/shares/{Sharing.Id(share)}", new { expiresInHours = 24 })).ReadJsonAsync();
        Assert.Equal(_clock.GetUtcNow().ToUnixTimeMilliseconds() + 24 * 3_600_000L, extended.GetProperty("expiresAt").GetInt64());
        Assert.True(extended.GetProperty("active").GetBoolean());
        Assert.Equal(share.Str("url"), extended.Str("url"));
        await _factory.VisitOkAsync(path);

        var forever = await (await client.PutJsonAsync($"/api/shares/{Sharing.Id(share)}", new { expiresInHours = (int?)null })).ReadJsonAsync();
        Assert.Equal(JsonValueKind.Null, forever.GetProperty("expiresAt").ValueKind);
        _clock.Advance(TimeSpan.FromDays(3650));
        await _factory.VisitOkAsync(path);
    }
}

/// <summary>Images in a shared note, served through /s/{token}/attachments/{id}.</summary>
public class SharedImageTests(SyncedNotesFactory factory) : IClassFixture<SyncedNotesFactory>
{
    private async Task<(HttpClient Client, NoteDto Note, string Path, Guid Image, byte[] Data)> SharedNoteWithImageAsync(
        Func<Guid, string>? reference = null)
    {
        var user = await factory.CreateUserAsync();
        var client = factory.CreateClientFor(user);
        var image = Guid.NewGuid();
        var data = Png(padding: 32);
        await client.UploadAsync(image, data).AssertStatusAsync(HttpStatusCode.OK);
        var change = NewNote("With a picture", $"Look:\n\n![diagram]({(reference ?? (id => $"/attachments/{id}"))(image)})");
        var note = (await client.PushNotesAsync(change)).Notes.Single(n => n.Id == change.Id);
        var path = Sharing.Path(await client.ShareAsync(note.Id));
        return (client, note, path, image, data);
    }

    [Fact]
    public async Task Images_the_note_uses_are_served_through_the_link()
    {
        var (_, _, path, image, data) = await SharedNoteWithImageAsync();

        var response = await factory.VisitAsync($"{path}/attachments/{image}");

        await response.AssertStatusAsync(HttpStatusCode.OK);
        Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(data, await response.Content.ReadAsByteArrayAsync());
        Assert.True(response.Headers.CacheControl!.Private);
        Assert.True(response.Headers.CacheControl.NoCache);
        Assert.Null(response.Headers.CacheControl.MaxAge);
        Assert.Contains("sandbox", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("noindex, nofollow, noarchive", Assert.Single(response.Headers.GetValues("X-Robots-Tag")));

        // Browsers revalidate each time; while the link works the answer is a cheap 304.
        var conditional = new HttpRequestMessage(HttpMethod.Get, $"{path}/attachments/{image}");
        conditional.Headers.IfNoneMatch.Add(response.Headers.ETag!);
        var revalidated = await factory.CreateAnonymousClient().SendAsync(conditional);
        Assert.Equal(HttpStatusCode.NotModified, revalidated.StatusCode);
    }

    [Fact]
    public async Task Files_the_note_links_to_are_offered_as_downloads_through_the_link()
    {
        var user = await factory.CreateUserAsync();
        var client = factory.CreateClientFor(user);
        var file = Guid.NewGuid();
        var pdf = Pdf();
        await client.UploadFileAsync(file, pdf, "Itinerary.pdf", "application/pdf").AssertStatusAsync(HttpStatusCode.OK);
        var change = NewNote("Trip", $"Tickets: [Itinerary.pdf](/attachments/{file} \"{pdf.Length} B\")");
        await client.PushNotesAsync(change);
        var path = Sharing.Path(await client.ShareAsync(change.Id));

        var response = await factory.VisitAsync($"{path}/attachments/{file}");

        await response.AssertStatusAsync(HttpStatusCode.OK);
        Assert.Equal(pdf, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("Itinerary.pdf", response.Content.Headers.ContentDisposition.FileNameStar);
        Assert.Contains("sandbox", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.True(response.Headers.CacheControl!.NoCache);
    }

    [Fact]
    public async Task References_are_matched_whatever_the_case_of_the_id()
    {
        var (_, _, path, image, _) = await SharedNoteWithImageAsync(id => $"/attachments/{id.ToString().ToUpperInvariant()}");

        await factory.VisitAsync($"{path}/attachments/{image}").AssertStatusAsync(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Images_the_note_does_not_use_are_never_served()
    {
        var (client, _, path, _, _) = await SharedNoteWithImageAsync();
        var other = Guid.NewGuid();
        await client.UploadAsync(other, Png()).AssertStatusAsync(HttpStatusCode.OK);

        await factory.VisitAsync($"{path}/attachments/{other}").AssertStatusAsync(HttpStatusCode.NotFound);
        await factory.VisitAsync($"{path}/attachments/{Guid.NewGuid()}").AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Another_users_image_is_not_served_even_if_the_note_refers_to_it()
    {
        var victim = factory.CreateClientFor(await factory.CreateUserAsync());
        var secret = Guid.NewGuid();
        await victim.UploadAsync(secret, Png()).AssertStatusAsync(HttpStatusCode.OK);

        var attacker = factory.CreateClientFor(await factory.CreateUserAsync());
        var change = NewNote("Bait", $"![x](/attachments/{secret})");
        await attacker.PushNotesAsync(change);
        var path = Sharing.Path(await attacker.ShareAsync(change.Id));

        await factory.VisitAsync($"{path}/attachments/{secret}").AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Images_stop_loading_when_the_link_stops_working()
    {
        var (client, note, path, image, _) = await SharedNoteWithImageAsync();
        var imagePath = $"{path}/attachments/{image}";

        var trashed = await client.TrashAsync(note, NowMs());
        await factory.VisitAsync(imagePath).AssertStatusAsync(HttpStatusCode.NotFound);
        await client.TrashAsync(trashed, trashedAt: null);
        await factory.VisitAsync(imagePath).AssertStatusAsync(HttpStatusCode.OK);

        // Removing the image from the note stops it being served.
        var current = (await client.FindNoteAsync(note.Id))!;
        var edit = EditOf(current, SyncFields.Content);
        edit.Content = "No picture any more";
        await client.PushNotesAsync(edit);
        await factory.VisitAsync(imagePath).AssertStatusAsync(HttpStatusCode.NotFound);

        await client.DeleteAsync("/api/shares").AssertStatusAsync(HttpStatusCode.OK);
        await factory.VisitAsync(imagePath).AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Loading_images_does_not_count_as_a_visit()
    {
        var (client, _, path, image, _) = await SharedNoteWithImageAsync();

        await factory.VisitOkAsync(path);
        await factory.VisitAsync($"{path}/attachments/{image}").AssertStatusAsync(HttpStatusCode.OK);
        await factory.VisitAsync($"{path}/attachments/{image}").AssertStatusAsync(HttpStatusCode.OK);

        Assert.Equal(1, Assert.Single(await client.ListSharesAsync()).GetProperty("viewCount").GetInt64());
    }
}

/// <summary>Who can manage links, and what the public endpoints let through.</summary>
public class ShareAccessTests(SyncedNotesFactory factory) : IClassFixture<SyncedNotesFactory>
{
    [Fact]
    public async Task Only_the_owner_can_share_list_change_or_turn_off_a_link()
    {
        var (_, owner, note) = await factory.UserWithNoteAsync();
        var share = await owner.ShareAsync(note.Id);
        var other = factory.CreateClientFor(await factory.CreateUserAsync());

        await (await other.CreateShareAsync(note.Id)).ReadProblemAsync(HttpStatusCode.NotFound);
        Assert.Empty(await other.ListSharesAsync());
        Assert.Empty(await other.ListSharesAsync(note.Id));
        await (await other.PutJsonAsync($"/api/shares/{Sharing.Id(share)}", new { expiresInHours = 1 })).ReadProblemAsync(HttpStatusCode.NotFound);
        await (await other.DeleteAsync($"/api/shares/{Sharing.Id(share)}")).ReadProblemAsync(HttpStatusCode.NotFound);
        Assert.Equal(0, (await (await other.DeleteAsync("/api/shares")).ReadJsonAsync()).GetProperty("deleted").GetInt32());
        Assert.Equal(0, (await (await other.DeleteAsync($"/api/shares?noteId={note.Id}")).ReadJsonAsync()).GetProperty("deleted").GetInt32());

        // Nothing changed for the owner.
        var listed = Assert.Single(await owner.ListSharesAsync());
        Assert.Equal(share.GetProperty("expiresAt").GetInt64(), listed.GetProperty("expiresAt").GetInt64());
        await factory.VisitOkAsync(Sharing.Path(share));
    }

    [Fact]
    public async Task Managing_links_needs_a_signed_in_session_not_an_integration_token()
    {
        var (_, owner, note) = await factory.UserWithNoteAsync();
        var token = (await (await owner.PostJsonAsync("/api/account/tokens", new { name = "cli" })).ReadJsonAsync()).Str("token");
        var api = factory.CreateAnonymousClient();
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        await api.GetAsync("/api/shares").AssertStatusAsync(HttpStatusCode.Unauthorized);
        await api.CreateShareAsync(note.Id).AssertStatusAsync(HttpStatusCode.Unauthorized);
        await factory.CreateAnonymousClient().CreateShareAsync(note.Id).AssertStatusAsync(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Public_links_work_whatever_the_visitor_is_signed_in_as()
    {
        var (user, owner, note) = await factory.UserWithNoteAsync();
        var path = Sharing.Path(await owner.ShareAsync(note.Id));

        // Signed in as someone else, or the owner's own session while the app is locked.
        await factory.CreateClientFor(await factory.CreateUserAsync()).GetAsync(path).AssertStatusAsync(HttpStatusCode.OK);
        await factory.CreateClientFor(user, locked: true).GetAsync(path).AssertStatusAsync(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Public_links_are_rate_limited_per_address()
    {
        var ip = SyncedNotesFactory.RandomIp();
        var visitor = factory.CreateAnonymousClient(remoteIp: ip);
        const string path = "/s/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

        for (var i = 0; i < 300; i++)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(i % 2 == 0 ? path : $"{path}/attachments/{Guid.NewGuid()}")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await visitor.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await visitor.GetAsync($"{path}/attachments/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.CreateAnonymousClient().GetAsync(path)).StatusCode);
    }
}

/// <summary>The cleanup job's handling of public links.</summary>
public class ShareCleanupTests(SyncedNotesFactory factory) : IClassFixture<SyncedNotesFactory>
{
    [Fact]
    public async Task Cleanup_removes_links_of_deleted_notes_and_links_that_expired_over_30_days_ago()
    {
        var (user, client, note) = await factory.UserWithNoteAsync();
        var gone = NewNote("Gone");
        await client.PushNotesAsync(gone);
        var now = DateTimeOffset.UtcNow;
        long Ago(int days) => now.AddDays(-days).ToUnixTimeMilliseconds();

        NoteShare Link(Guid noteId, long? expiresAt) => new()
        {
            Id = Guid.NewGuid(), UserId = user.Id, NoteId = noteId, Token = ShareService.NewToken(), CreatedAt = Ago(60), ExpiresAt = expiresAt,
        };
        var forever = Link(note.Id, null);
        var recentlyExpired = Link(note.Id, Ago(29));
        var longExpired = Link(note.Id, Ago(31));
        var ofDeletedNote = Link(gone.Id, null);
        await factory.WithDbAsync(async db =>
        {
            db.NoteShares.AddRange(forever, recentlyExpired, longExpired, ofDeletedNote);
            await db.SaveChangesAsync();
            // A tombstone that still has a link (e.g. left over from before links were removed on delete).
            await db.Notes.Where(n => n.Id == gone.Id).ExecuteUpdateAsync(s => s.SetProperty(n => n.IsDeleted, true));
        });

        await new CleanupService(factory.Services.GetRequiredService<IServiceScopeFactory>(), new FakeTimeProvider(now), NullLogger<CleanupService>.Instance)
            .RunOnceAsync(CancellationToken.None);

        var left = await factory.WithDbAsync(db => db.NoteShares.Where(s => s.UserId == user.Id).Select(s => s.Id).ToListAsync());
        Assert.Equal(new[] { forever.Id, recentlyExpired.Id }.Order(), left.Order());
    }
}
