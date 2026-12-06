using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SyncedNotes.Data;
using SyncedNotes.Tests.Infrastructure;
using SyncedNotes.WebPush;

namespace SyncedNotes.Tests;

/// <summary>/api/push: registering devices for notifications, removing them and sending a test notification.</summary>
public class PushApiTests : IClassFixture<PushFactory>
{
    private readonly PushFactory _factory;

    public PushApiTests(PushFactory factory)
    {
        _factory = factory;
        _factory.Push.Respond = _ => HttpStatusCode.Created;
    }

    private static object Subscription(string? endpoint, string? p256dh, string? auth) =>
        new { endpoint, keys = new { p256dh, auth }, name = "Browser" };

    [Fact]
    public async Task The_server_publishes_its_VAPID_key_and_keeps_it_across_restarts()
    {
        var client = _factory.CreateClientFor(await _factory.CreateUserAsync());
        var info = await client.GetJsonAsync("/api/push");
        Assert.True(info.GetProperty("enabled").GetBoolean());
        Assert.Empty(info.GetProperty("subscriptions").EnumerateArray());
        var publicKey = info.Str("publicKey");
        Assert.True(WebPushCrypto.TryDecode(publicKey, out var key));
        Assert.Equal(65, key.Length);

        // A new key store (as after a restart) reads the same key pair from the database.
        var reloaded = new VapidKeyStore(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            _factory.Services.GetRequiredService<IOptions<WebPushOptions>>());
        Assert.Equal(publicKey, (await reloaded.GetAsync()).PublicKeyBase64Url);
        Assert.Equal(2, await _factory.WithDbAsync(db => db.ServerSettings.CountAsync(s => s.Key.StartsWith("WebPush:"))));
    }

    [Fact]
    public async Task Registering_a_device_is_idempotent_and_never_returns_its_endpoint()
    {
        var user = await _factory.CreateUserAsync();
        var client = _factory.CreateClientFor(user);
        using var browser = new FakeBrowser();

        var first = await (await client.PostJsonAsync("/api/push/subscriptions", browser.Subscription("Chrome on Windows"))).ReadJsonAsync();
        var second = await (await client.PostJsonAsync("/api/push/subscriptions", browser.Subscription("Chrome on Windows 11"))).ReadJsonAsync();

        Assert.Equal(first.Str("id"), second.Str("id"));
        Assert.Equal("Chrome on Windows 11", second.Str("name"));
        Assert.Equal("fcm.googleapis.com", second.Str("host"));
        var list = await client.GetJsonAsync("/api/push");
        var device = Assert.Single(list.GetProperty("subscriptions").EnumerateArray());
        Assert.Equal(first.Str("id"), device.Str("id"));
        Assert.DoesNotContain(browser.Endpoint, list.ToString());
        Assert.False(device.TryGetProperty("endpoint", out _));
    }

    public static TheoryData<string?> RefusedEndpoints => new()
    {
        "http://fcm.googleapis.com/fcm/send/abc",
        "https://127.0.0.1/push",
        "https://internal.example.local/push",
        "https://fcm.googleapis.com:444/fcm/send/abc",
        "not a url",
        null,
    };

    [Theory]
    [MemberData(nameof(RefusedEndpoints))]
    public async Task Endpoints_outside_the_known_push_services_are_refused(string? endpoint)
    {
        var user = await _factory.CreateUserAsync();
        using var browser = new FakeBrowser();
        var response = await _factory.CreateClientFor(user).PostJsonAsync("/api/push/subscriptions",
            Subscription(endpoint, Convert.ToBase64String(browser.PublicKey), Convert.ToBase64String(browser.Auth)));

        var (title, _) = await response.ReadProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal("This push service isn't supported.", title);
        Assert.False(await _factory.WithDbAsync(db => db.PushSubscriptions.AnyAsync(s => s.UserId == user.Id)));
    }

    [Fact]
    public async Task Invalid_keys_are_refused()
    {
        var client = _factory.CreateClientFor(await _factory.CreateUserAsync());
        using var browser = new FakeBrowser();
        var p256dh = Convert.ToBase64String(browser.PublicKey);
        var auth = Convert.ToBase64String(browser.Auth);

        foreach (var body in new[]
                 {
                     Subscription(browser.Endpoint, null, auth),
                     Subscription(browser.Endpoint, p256dh, null),
                     Subscription(browser.Endpoint, auth, auth),
                     Subscription(browser.Endpoint, p256dh, p256dh),
                     new { endpoint = browser.Endpoint, keys = (object?)null, name = "x" },
                 })
        {
            var (title, _) = await (await client.PostJsonAsync("/api/push/subscriptions", body)).ReadProblemAsync(HttpStatusCode.BadRequest);
            Assert.Equal("The subscription's keys are missing or invalid.", title);
        }
    }

    [Fact]
    public async Task A_browser_that_signs_in_to_another_account_moves_its_notifications_there()
    {
        var alice = await _factory.CreateUserAsync();
        var bob = await _factory.CreateUserAsync();
        using var browser = new FakeBrowser();
        var id = await _factory.SubscribeAsync(alice, browser);

        Assert.Equal(id, await _factory.SubscribeAsync(bob, browser));

        Assert.Empty((await _factory.CreateClientFor(alice).GetJsonAsync("/api/push")).GetProperty("subscriptions").EnumerateArray());
        Assert.Single((await _factory.CreateClientFor(bob).GetJsonAsync("/api/push")).GetProperty("subscriptions").EnumerateArray());
    }

    [Fact]
    public async Task People_can_only_see_and_remove_their_own_devices()
    {
        var alice = await _factory.CreateUserAsync();
        var mallory = await _factory.CreateUserAsync();
        using var browser = new FakeBrowser();
        var id = await _factory.SubscribeAsync(alice, browser);
        var malloryClient = _factory.CreateClientFor(mallory);

        Assert.Empty((await malloryClient.GetJsonAsync("/api/push")).GetProperty("subscriptions").EnumerateArray());
        await malloryClient.DeleteAsync($"/api/push/subscriptions/{id}").AssertStatusAsync(HttpStatusCode.NotFound);
        var (_, _) = await (await malloryClient.PostJsonAsync("/api/push/test", new { subscriptionId = id })).ReadProblemAsync(HttpStatusCode.NotFound);
        Assert.Empty(_factory.Push.SentTo(browser));

        var aliceClient = _factory.CreateClientFor(alice);
        await aliceClient.DeleteAsync($"/api/push/subscriptions/{id}").AssertStatusAsync(HttpStatusCode.NoContent);
        Assert.Empty((await aliceClient.GetJsonAsync("/api/push")).GetProperty("subscriptions").EnumerateArray());
        await aliceClient.DeleteAsync($"/api/push/subscriptions/{id}").AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Registering_more_devices_than_allowed_removes_the_least_used_one()
    {
        var user = await _factory.CreateUserAsync();
        var now = _factory.Now;
        // The first device registered is the oldest but was notified recently; the second has gone longest without one.
        var devices = Enumerable.Range(0, PushLimits.MaxSubscriptionsPerUser).Select(i => new PushSubscription
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Endpoint = $"https://fcm.googleapis.com/fcm/send/device-{Guid.NewGuid():N}",
            P256dh = "unused",
            Auth = "unused",
            Name = $"Device {i}",
            CreatedAt = now - 100_000 + i,
            LastSuccessAt = i == 0 ? now - 10 : null,
        }).ToList();
        await _factory.WithDbAsync(db => { db.PushSubscriptions.AddRange(devices); return db.SaveChangesAsync(); });

        using var browser = new FakeBrowser();
        var added = await _factory.SubscribeAsync(user, browser);

        var remaining = await _factory.WithDbAsync(db => db.PushSubscriptions.Where(s => s.UserId == user.Id).Select(s => s.Id).ToListAsync());
        Assert.Equal(PushLimits.MaxSubscriptionsPerUser, remaining.Count);
        Assert.DoesNotContain(devices[1].Id, remaining);
        Assert.Contains(devices[0].Id, remaining);
        Assert.Contains(added, remaining);
    }

    [Fact]
    public async Task A_test_notification_reaches_the_device_encrypted_and_signed()
    {
        var user = await _factory.CreateUserAsync();
        var client = _factory.CreateClientFor(user);
        using var browser = new FakeBrowser();
        using var other = new FakeBrowser();
        var id = await _factory.SubscribeAsync(user, browser);
        await _factory.SubscribeAsync(user, other);
        var publicKey = (await client.GetJsonAsync("/api/push")).Str("publicKey");

        var result = await (await client.PostJsonAsync("/api/push/test", new { subscriptionId = id })).ReadJsonAsync();

        var outcome = Assert.Single(result.GetProperty("results").EnumerateArray());
        Assert.Equal("delivered", outcome.Str("outcome"));
        Assert.Empty(_factory.Push.SentTo(other));
        var push = Assert.Single(_factory.Push.SentTo(browser));
        var payload = browser.DecryptJson(push.Body);
        Assert.Equal("test", payload.Str("type"));
        Assert.Equal(user.Id, payload.Str("userId"));
        Assert.Equal("Notifications are on", payload.Str("title"));
        var token = Vapid.Verify(push.Header("Authorization"));
        Assert.Equal(publicKey, token.PublicKey);
        Assert.Equal("https://fcm.googleapis.com", token.Audience);
        // The app's own address is the contact when no WebPush:Subject is configured (only https: is accepted).
        Assert.Null(token.Subject);

        // Without an id, every device gets one.
        await client.PostJsonAsync("/api/push/test", new { }).AssertStatusAsync(HttpStatusCode.OK);
        Assert.Single(_factory.Push.SentTo(other));
        Assert.Equal(2, _factory.Push.SentTo(browser).Count);
    }

    [Fact]
    public async Task A_device_refused_again_and_again_is_removed()
    {
        var user = await _factory.CreateUserAsync();
        var client = _factory.CreateClientFor(user);
        using var browser = new FakeBrowser();
        var id = await _factory.SubscribeAsync(user, browser);
        _factory.Push.Respond = _ => HttpStatusCode.Forbidden; // e.g. subscribed with a different VAPID key

        for (var i = 1; i < PushSubscriptionRecorder.MaxFailures; i++)
        {
            var result = await (await client.PostJsonAsync("/api/push/test", new { subscriptionId = id })).ReadJsonAsync();
            Assert.Equal("rejected", Assert.Single(result.GetProperty("results").EnumerateArray()).Str("outcome"));
        }
        var device = Assert.Single((await client.GetJsonAsync("/api/push")).GetProperty("subscriptions").EnumerateArray());
        Assert.Equal(PushSubscriptionRecorder.MaxFailures - 1, device.GetProperty("failureCount").GetInt32());

        await client.PostJsonAsync("/api/push/test", new { subscriptionId = id }).AssertStatusAsync(HttpStatusCode.OK);
        Assert.Empty((await client.GetJsonAsync("/api/push")).GetProperty("subscriptions").EnumerateArray());
    }

    [Fact]
    public async Task Registering_again_resets_the_failure_count()
    {
        var user = await _factory.CreateUserAsync();
        var client = _factory.CreateClientFor(user);
        using var browser = new FakeBrowser();
        var id = await _factory.SubscribeAsync(user, browser);
        _factory.Push.Respond = _ => HttpStatusCode.InternalServerError;
        var result = await (await client.PostJsonAsync("/api/push/test", new { subscriptionId = id })).ReadJsonAsync();
        Assert.Equal("failed", Assert.Single(result.GetProperty("results").EnumerateArray()).Str("outcome"));

        await _factory.SubscribeAsync(user, browser);
        var device = Assert.Single((await client.GetJsonAsync("/api/push")).GetProperty("subscriptions").EnumerateArray());
        Assert.Equal(0, device.GetProperty("failureCount").GetInt32());
    }

    [Fact]
    public async Task Testing_without_any_device_set_up_is_a_404()
    {
        var client = _factory.CreateClientFor(await _factory.CreateUserAsync());
        var (title, _) = await (await client.PostJsonAsync("/api/push/test", new { })).ReadProblemAsync(HttpStatusCode.NotFound);
        Assert.Equal("No device is set up for notifications.", title);
    }

    [Fact]
    public async Task Registering_requires_the_CSRF_header()
    {
        var user = await _factory.CreateUserAsync();
        using var browser = new FakeBrowser();
        var client = _factory.CreateClientFor(user, csrfHeader: false);
        await client.PostJsonAsync("/api/push/subscriptions", browser.Subscription()).AssertStatusAsync(HttpStatusCode.BadRequest);
        Assert.False(await _factory.WithDbAsync(db => db.PushSubscriptions.AnyAsync(s => s.UserId == user.Id)));
    }
}

/// <summary>Servers that turn notifications off, or bring their own VAPID keys and contact address.</summary>
public class PushConfigurationTests
{
    [Fact]
    public async Task With_notifications_turned_off_no_key_is_published_and_devices_cannot_register()
    {
        var push = new FakePushService();
        await using var factory = new SyncedNotesFactory(push.Options(settings: new() { ["WebPush:Enabled"] = "false" }));
        var user = await factory.CreateUserAsync();
        var client = factory.CreateClientFor(user);
        using var browser = new FakeBrowser();

        var info = await client.GetJsonAsync("/api/push");
        Assert.False(info.GetProperty("enabled").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, info.GetProperty("publicKey").ValueKind);
        var (title, _) = await (await client.PostJsonAsync("/api/push/subscriptions", browser.Subscription())).ReadProblemAsync(HttpStatusCode.Conflict);
        Assert.Equal("Notifications are turned off on this server.", title);
        await client.PostJsonAsync("/api/push/test", new { }).AssertStatusAsync(HttpStatusCode.Conflict);
        Assert.False(await factory.WithDbAsync(db => db.ServerSettings.AnyAsync()));
    }

    [Fact]
    public async Task Configured_keys_and_contact_are_used_instead_of_generated_ones()
    {
        var keys = VapidKeys.Generate();
        var push = new FakePushService();
        await using var factory = new SyncedNotesFactory(push.Options(settings: new()
        {
            ["WebPush:PublicKey"] = keys.PublicKeyBase64Url,
            ["WebPush:PrivateKey"] = keys.ExportPrivateKey(),
            ["WebPush:Subject"] = "mailto:admin@example.com",
            ["WebPush:AllowedHosts:0"] = "push.example.org",
        }));
        var user = await factory.CreateUserAsync();
        var client = factory.CreateClientFor(user);
        using var browser = new FakeBrowser("https://push.example.org/subscriptions/42");

        Assert.Equal(keys.PublicKeyBase64Url, (await client.GetJsonAsync("/api/push")).Str("publicKey"));
        await client.PostJsonAsync("/api/push/subscriptions", browser.Subscription()).AssertStatusAsync(HttpStatusCode.OK);
        await client.PostJsonAsync("/api/push/test", new { }).AssertStatusAsync(HttpStatusCode.OK);

        var token = Vapid.Verify(Assert.Single(push.SentTo(browser)).Header("Authorization"));
        Assert.Equal(keys.PublicKeyBase64Url, token.PublicKey);
        Assert.Equal("mailto:admin@example.com", token.Subject);
        Assert.Equal("https://push.example.org", token.Audience);
        Assert.False(await factory.WithDbAsync(db => db.ServerSettings.AnyAsync()));
    }

    [Fact]
    public async Task Half_a_configured_key_pair_stops_the_server_from_starting()
    {
        await using var factory = new SyncedNotesFactory(new FactoryOptions
        {
            Settings = new() { ["WebPush:PublicKey"] = VapidKeys.Generate().PublicKeyBase64Url },
        });
        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("WebPush:PrivateKey", error.Message);
    }
}
