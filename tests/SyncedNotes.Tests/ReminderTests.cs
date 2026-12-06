using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SyncedNotes.Data;
using SyncedNotes.Sync;
using SyncedNotes.Tests.Infrastructure;
using static SyncedNotes.Tests.Infrastructure.Api;

namespace SyncedNotes.Tests;

/// <summary>Note reminders: syncing the due time, and the Web Push notifications the server sends when it comes.</summary>
public class ReminderTests : IClassFixture<PushFactory>
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private readonly PushFactory _factory;

    public ReminderTests(PushFactory factory)
    {
        _factory = factory;
        _factory.Push.Respond = _ => HttpStatusCode.Created;
    }

    private async Task<(TestUser User, HttpClient Client)> UserAsync()
    {
        var user = await _factory.CreateUserAsync();
        return (user, _factory.CreateClientFor(user));
    }

    private async Task<NoteDto> CreateNoteAsync(HttpClient client, string title, string content, long? remindAt)
    {
        var note = NewNote(title, content);
        note.RemindAt = remindAt;
        var response = await client.PushNotesAsync(note);
        return Assert.Single(response.Notes, n => n.Id == note.Id);
    }

    private async Task<NoteDto> SetReminderAsync(HttpClient client, NoteDto seen, long? remindAt)
    {
        var edit = EditOf(seen, SyncFields.RemindAt);
        edit.RemindAt = remindAt;
        var response = await client.PushNotesAsync(edit);
        Assert.Equal(ChangeStatus.Ok, response.Results!.Notes.For(seen.Id).Status);
        return Assert.Single(response.Notes, n => n.Id == seen.Id);
    }

    private Task<long?> SentAtAsync(Guid noteId) =>
        _factory.WithDbAsync(db => db.Notes.Where(n => n.Id == noteId).Select(n => n.ReminderSentAt).SingleAsync());

    private Task<long?> RunAsync() => _factory.Reminders.RunOnceAsync();

    // ------------------------------------------------------------------------------- Syncing the reminder

    [Fact]
    public async Task A_reminder_syncs_to_other_devices_and_merges_with_other_edits()
    {
        var (user, deviceA) = await UserAsync();
        var deviceB = _factory.CreateClientFor(user);
        var at = _factory.Now + (long)TimeSpan.FromDays(1).TotalMilliseconds;

        var note = await CreateNoteAsync(deviceA, "Dentist", "Bring the forms", at);
        Assert.Equal(at, note.RemindAt);
        var seenByB = Assert.Single((await deviceB.PullAsync()).Notes);
        Assert.Equal(at, seenByB.RemindAt);

        // Device A moves the reminder while device B, which hasn't seen that yet, edits the text.
        var later = at + (long)TimeSpan.FromHours(2).TotalMilliseconds;
        await SetReminderAsync(deviceA, note, later);
        var textEdit = EditOf(seenByB, SyncFields.Content);
        textEdit.Content = "Bring the forms and the card";
        await deviceB.PushNotesAsync(textEdit);

        var merged = (await deviceA.FindNoteAsync(note.Id))!;
        Assert.Equal(later, merged.RemindAt);
        Assert.Equal("Bring the forms and the card", merged.Content);

        // Clearing it is a change like any other.
        var cleared = await SetReminderAsync(deviceB, merged, null);
        Assert.Null(cleared.RemindAt);
        Assert.Null((await deviceA.FindNoteAsync(note.Id))!.RemindAt);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    [InlineData(253_402_300_800_000L)] // after the year 9999
    public async Task Out_of_range_reminder_times_are_dropped(long remindAt)
    {
        var (_, client) = await UserAsync();
        var note = await CreateNoteAsync(client, "Note", "", remindAt);
        Assert.Null(note.RemindAt);
    }

    [Fact]
    public async Task A_conflicted_copy_does_not_repeat_the_reminder()
    {
        var (user, deviceA) = await UserAsync();
        var deviceB = _factory.CreateClientFor(user);
        var original = await CreateNoteAsync(deviceA, "Call Sam", "about the lease", _factory.Now + 3_600_000);

        var editA = EditOf(original, SyncFields.Content);
        editA.Content = "about the lease renewal";
        var editB = EditOf(original, SyncFields.Content);
        editB.Content = "about the deposit";
        await deviceA.PushNotesAsync(editA);
        var response = await deviceB.PushNotesAsync(editB);

        var copyId = response.Results!.Notes.For(original.Id).CopyId!.Value;
        Assert.Null(response.Notes.Single(n => n.Id == copyId).RemindAt);
        Assert.Equal(original.RemindAt, response.Notes.Single(n => n.Id == original.Id).RemindAt);
    }

    [Fact]
    public async Task Deleting_a_note_removes_its_reminder()
    {
        var (_, client) = await UserAsync();
        var note = await CreateNoteAsync(client, "Gone soon", "", _factory.Now + 60_000);
        await client.PushNotesAsync(DeleteOf(note));

        await _factory.WithDbAsync(async db =>
        {
            var stored = await db.Notes.SingleAsync(n => n.Id == note.Id);
            Assert.True(stored.IsDeleted);
            Assert.Null(stored.RemindAt);
        });
    }

    [Fact]
    public async Task The_export_includes_the_reminder_in_the_front_matter()
    {
        var (_, client) = await UserAsync();
        var at = new DateTimeOffset(2027, 3, 14, 15, 9, 26, TimeSpan.Zero).ToUnixTimeMilliseconds();
        await CreateNoteAsync(client, "Pi day", "", at);

        var archive = await ExportTests.DownloadExportAsync(client);
        Assert.Contains("reminder: 2027-03-14T15:09:26.000Z\n", archive.Text(Assert.Single(archive.Paths, p => p.EndsWith(".md"))));
    }

    // ------------------------------------------------------------------------------- Notifications

    [Fact]
    public async Task Each_device_is_notified_once_when_the_reminder_is_due()
    {
        var (user, client) = await UserAsync();
        using var phone = new FakeBrowser();
        using var laptop = new FakeBrowser("https://updates.push.services.mozilla.com/wpush/v2/" + Guid.NewGuid().ToString("N"));
        await _factory.SubscribeAsync(user, phone, "Chrome on Android");
        await _factory.SubscribeAsync(user, laptop, "Firefox on Linux");
        var at = _factory.Now + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        var note = await CreateNoteAsync(client, "Dentist", "## Before\nBring the **insurance** forms", at);

        // Not due yet: nothing is sent, and the service knows when to look again.
        Assert.Equal(at, await RunAsync());
        Assert.Empty(_factory.Push.SentTo(phone));

        _factory.FakeClock.Advance(TimeSpan.FromMinutes(10));
        await RunAsync();

        foreach (var browser in new[] { phone, laptop })
        {
            var push = Assert.Single(_factory.Push.SentTo(browser));
            var payload = browser.DecryptJson(push.Body);
            Assert.Equal("reminder", payload.Str("type"));
            Assert.Equal(note.Id.ToString(), payload.Str("noteId"));
            Assert.Equal(user.Id, payload.Str("userId"));
            Assert.Equal(at, payload.GetProperty("remindAt").GetInt64());
            Assert.Equal("Dentist", payload.Str("title"));
            Assert.Equal("Before Bring the insurance forms", payload.Str("body"));
            Assert.False(payload.GetProperty("private").GetBoolean());

            Assert.Equal("aes128gcm", push.Header("Content-Encoding"));
            Assert.Equal("application/octet-stream", push.Header("Content-Type"));
            Assert.Equal("high", push.Header("Urgency"));
            Assert.Equal(note.Id.ToString("N"), push.Header("Topic"));
            Assert.Equal((long)TimeSpan.FromHours(24).TotalSeconds, long.Parse(push.Header("TTL")));
            var token = Vapid.Verify(push.Header("Authorization"));
            Assert.Equal(push.Endpoint.GetLeftPart(UriPartial.Authority), token.Audience);
            Assert.InRange(token.Expires - _factory.FakeClock.GetUtcNow().ToUnixTimeSeconds(), 1, (long)TimeSpan.FromHours(24).TotalSeconds);
        }
        Assert.Equal(_factory.Now, await SentAtAsync(note.Id));

        // Handled: it is never sent again, and its revision didn't change (other devices have nothing to pull).
        await RunAsync();
        Assert.Single(_factory.Push.SentTo(phone));
        Assert.Equal(note.Rev, (await client.FindNoteAsync(note.Id))!.Rev);
        await _factory.WithDbAsync(async db =>
            Assert.All(await db.PushSubscriptions.Where(s => s.UserId == user.Id).ToListAsync(), s => Assert.Equal(_factory.Now, s.LastSuccessAt)));
    }

    [Fact]
    public async Task Moving_a_reminder_arms_it_again_but_other_edits_do_not()
    {
        var (user, client) = await UserAsync();
        using var browser = new FakeBrowser();
        await _factory.SubscribeAsync(user, browser);
        var note = await CreateNoteAsync(client, "Water the plants", "", _factory.Now);
        await RunAsync();
        Assert.Single(_factory.Push.SentTo(browser));

        var renamed = EditOf(note, SyncFields.Title);
        renamed.Title = "Water the plants (balcony)";
        note = Assert.Single((await client.PushNotesAsync(renamed)).Notes, n => n.Id == note.Id);
        await RunAsync();
        Assert.Single(_factory.Push.SentTo(browser));

        var tomorrow = _factory.Now + (long)TimeSpan.FromDays(1).TotalMilliseconds;
        note = await SetReminderAsync(client, note, tomorrow);
        Assert.Null(await SentAtAsync(note.Id));
        _factory.FakeClock.Advance(TimeSpan.FromDays(1));
        await RunAsync();

        var pushes = _factory.Push.SentTo(browser);
        Assert.Equal(2, pushes.Count);
        Assert.Equal("Water the plants (balcony)", browser.DecryptJson(pushes[1].Body).Str("title"));
    }

    [Fact]
    public async Task A_reminder_that_is_cleared_before_it_is_due_is_never_sent()
    {
        var (user, client) = await UserAsync();
        using var browser = new FakeBrowser();
        await _factory.SubscribeAsync(user, browser);
        var note = await CreateNoteAsync(client, "Maybe", "", _factory.Now + 60_000);
        await SetReminderAsync(client, note, null);

        _factory.FakeClock.Advance(TimeSpan.FromMinutes(2));
        await RunAsync();
        Assert.Empty(_factory.Push.SentTo(browser));
    }

    [Fact]
    public async Task A_device_whose_subscription_expired_is_removed_and_the_others_still_get_the_reminder()
    {
        var (user, client) = await UserAsync();
        using var expired = new FakeBrowser();
        using var current = new FakeBrowser();
        var expiredId = await _factory.SubscribeAsync(user, expired);
        await _factory.SubscribeAsync(user, current);
        _factory.Push.Respond = request => request.RequestUri!.AbsoluteUri == expired.Endpoint ? HttpStatusCode.Gone : HttpStatusCode.Created;

        var note = await CreateNoteAsync(client, "Pay rent", "", _factory.Now);
        await RunAsync();

        Assert.Single(_factory.Push.SentTo(current));
        Assert.Single(_factory.Push.SentTo(expired));
        Assert.NotNull(await SentAtAsync(note.Id));
        Assert.False(await _factory.WithDbAsync(db => db.PushSubscriptions.AnyAsync(s => s.Id == expiredId)));
    }

    [Fact]
    public async Task When_a_push_service_is_unavailable_only_that_device_is_retried_later()
    {
        var (user, client) = await UserAsync();
        using var flaky = new FakeBrowser();
        using var healthy = new FakeBrowser();
        await _factory.SubscribeAsync(user, flaky);
        await _factory.SubscribeAsync(user, healthy);
        var down = true;
        _factory.Push.Respond = request =>
            down && request.RequestUri!.AbsoluteUri == flaky.Endpoint ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created;

        var note = await CreateNoteAsync(client, "Standup", "", _factory.Now);
        var next = await RunAsync();
        Assert.Single(_factory.Push.SentTo(flaky));
        Assert.Single(_factory.Push.SentTo(healthy));
        Assert.Null(await SentAtAsync(note.Id));
        Assert.Equal(_factory.Now + (long)Minute.TotalMilliseconds, next);

        // Not retried before its time...
        await RunAsync();
        Assert.Single(_factory.Push.SentTo(flaky));

        // ...then retried with growing delays, and only on the device that missed it.
        _factory.FakeClock.Advance(Minute);
        next = await RunAsync();
        Assert.Equal(2, _factory.Push.SentTo(flaky).Count);
        Assert.Equal(_factory.Now + (long)TimeSpan.FromMinutes(5).TotalMilliseconds, next);

        down = false;
        _factory.FakeClock.Advance(TimeSpan.FromMinutes(5));
        await RunAsync();
        Assert.Equal(3, _factory.Push.SentTo(flaky).Count);
        Assert.Single(_factory.Push.SentTo(healthy));
        Assert.NotNull(await SentAtAsync(note.Id));
        var flakyDevice = await _factory.WithDbAsync(db => db.PushSubscriptions.SingleAsync(s => s.Endpoint == flaky.Endpoint));
        Assert.Equal(0, flakyDevice.FailureCount);
    }

    [Fact]
    public async Task Reminders_more_than_a_day_late_are_dropped_instead_of_sent()
    {
        var (user, client) = await UserAsync();
        using var browser = new FakeBrowser();
        await _factory.SubscribeAsync(user, browser);
        var note = await CreateNoteAsync(client, "Old", "", _factory.Now - (long)TimeSpan.FromDays(2).TotalMilliseconds);

        await RunAsync();
        Assert.Empty(_factory.Push.SentTo(browser));
        Assert.NotNull(await SentAtAsync(note.Id));
    }

    [Fact]
    public async Task A_reminder_set_while_offline_is_sent_late_with_a_shorter_lifetime()
    {
        var (user, client) = await UserAsync();
        using var browser = new FakeBrowser();
        await _factory.SubscribeAsync(user, browser);
        await CreateNoteAsync(client, "Late", "", _factory.Now - (long)TimeSpan.FromHours(3).TotalMilliseconds);

        await RunAsync();
        var push = Assert.Single(_factory.Push.SentTo(browser));
        Assert.Equal((long)TimeSpan.FromHours(21).TotalSeconds, long.Parse(push.Header("TTL")));
    }

    [Fact]
    public async Task Reminders_on_notes_in_the_trash_are_not_sent()
    {
        var (user, client) = await UserAsync();
        using var browser = new FakeBrowser();
        await _factory.SubscribeAsync(user, browser);
        var note = NewNote("Trashed", "");
        note.RemindAt = _factory.Now;
        note.TrashedAt = _factory.Now;
        await client.PushNotesAsync(note);

        await RunAsync();
        Assert.Empty(_factory.Push.SentTo(browser));
        Assert.NotNull(await SentAtAsync(note.Id));
    }

    [Fact]
    public async Task With_the_app_lock_on_the_notification_does_not_reveal_the_note()
    {
        var (user, client) = await UserAsync();
        using var browser = new FakeBrowser();
        await _factory.SubscribeAsync(user, browser);
        await _factory.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.AppLockEnabled, true)));
        var note = await CreateNoteAsync(client, "Diagnosis", "Private medical details", _factory.Now);

        await RunAsync();
        var payload = browser.DecryptJson(Assert.Single(_factory.Push.SentTo(browser)).Body);
        Assert.True(payload.GetProperty("private").GetBoolean());
        Assert.Equal(note.Id.ToString(), payload.Str("noteId"));
        Assert.False(payload.TryGetProperty("title", out _));
        Assert.False(payload.TryGetProperty("body", out _));
        Assert.DoesNotContain("Diagnosis", JsonSerializer.Serialize(payload));
    }

    [Fact]
    public async Task Without_a_device_set_up_a_due_reminder_is_handled_quietly()
    {
        var (user, client) = await UserAsync();
        var note = await CreateNoteAsync(client, "Nobody listening", "", _factory.Now);
        await RunAsync();
        Assert.NotNull(await SentAtAsync(note.Id));

        // A device set up afterwards doesn't get reminders that were already due.
        using var browser = new FakeBrowser();
        await _factory.SubscribeAsync(user, browser);
        await RunAsync();
        Assert.Empty(_factory.Push.SentTo(browser));
    }

    [Fact]
    public async Task Each_account_is_only_notified_about_its_own_notes()
    {
        var (alice, aliceClient) = await UserAsync();
        var (bob, _) = await UserAsync();
        using var aliceBrowser = new FakeBrowser();
        using var bobBrowser = new FakeBrowser();
        await _factory.SubscribeAsync(alice, aliceBrowser);
        await _factory.SubscribeAsync(bob, bobBrowser);

        await CreateNoteAsync(aliceClient, "Alice's", "", _factory.Now);
        await RunAsync();
        Assert.Single(_factory.Push.SentTo(aliceBrowser));
        Assert.Empty(_factory.Push.SentTo(bobBrowser));
    }

    [Fact]
    public async Task The_background_service_sends_a_reminder_when_it_is_set_and_when_its_time_comes()
    {
        var (user, client) = await UserAsync();
        using var browser = new FakeBrowser();
        await _factory.SubscribeAsync(user, browser);
        using var stop = new CancellationTokenSource();
        await _factory.Reminders.StartAsync(stop.Token);
        try
        {
            // Saving a reminder that is already due wakes the service.
            await CreateNoteAsync(client, "Now", "", _factory.Now);
            await WaitForAsync(() => _factory.Push.SentTo(browser).Count == 1);

            // One that is due later is sent when the clock gets there.
            await CreateNoteAsync(client, "Soon", "", _factory.Now + (long)TimeSpan.FromMinutes(3).TotalMilliseconds);
            await WaitForAsync(() =>
            {
                _factory.FakeClock.Advance(TimeSpan.FromSeconds(20));
                return _factory.Push.SentTo(browser).Count == 2;
            });
            Assert.Equal("Soon", browser.DecryptJson(_factory.Push.SentTo(browser)[1].Body).Str("title"));
        }
        finally
        {
            await _factory.Reminders.StopAsync(CancellationToken.None);
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the reminder service.");
            await Task.Delay(25);
        }
    }
}
