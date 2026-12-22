using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SyncedNotes.HoneyTraps;
using SyncedNotes.Reminders;
using SyncedNotes.Tests.Infrastructure;
using static SyncedNotes.Tests.Infrastructure.Api;

namespace SyncedNotes.Tests;

/// <summary>What counts as a trap, and which requests set one off.</summary>
public class TrapRulesTests
{
    private static TrapRules Rules(string extraPaths = "") => new(Options.Create(new HoneyTrapOptions { ExtraPaths = extraPaths }));

    [Theory]
    [InlineData("/wp-login.php")]
    [InlineData("/WP-Admin/setup-config.php")]
    [InlineData("/blog/wp-includes/wlwmanifest.xml")]
    [InlineData("//wp-content/plugins")]
    [InlineData("/.env")]
    [InlineData("/app/.env.production")]
    [InlineData("/.git/config")]
    [InlineData("/.aws/credentials")]
    [InlineData("/phpMyAdmin/")]
    [InlineData("/index.php/admin")]
    [InlineData("/appsettings.json")]
    [InlineData("/syncednotes.db-wal")]
    [InlineData("/backup.tar.gz")]
    [InlineData("/actuator/env")]
    public void Paths_that_scanners_look_for_are_decoy_pages(string path) => Assert.Equal(TrapKind.DecoyPage, Rules().MatchPath(path));

    [Theory]
    [InlineData("/api/admin", TrapKind.DecoyApi)]
    [InlineData("/api/users/1", TrapKind.DecoyApi)]
    [InlineData("/API/v1/Admin/users", TrapKind.DecoyApi)]
    [InlineData("/private/backup", TrapKind.HiddenLink)]
    [InlineData("/private/", TrapKind.HiddenLink)]
    public void Other_paths_belong_to_their_own_trap(string path, TrapKind trap) => Assert.Equal(trap, Rules().MatchPath(path));

    [Theory]
    [InlineData("/")]
    [InlineData("/admin")]
    [InlineData("/.well-known/change-password")]
    [InlineData("/.well-known/assetlinks.json")]
    [InlineData("/apple-touch-icon-precomposed.png")]
    [InlineData("/sitemap.xml")]
    [InlineData("/robots.txt")]
    [InlineData("/api/syncs")]
    [InlineData("/api/usersettings")]
    [InlineData("/js/app/main.js.map")]
    [InlineData("/privateer")]
    public void Paths_that_browsers_and_people_may_ask_for_are_not_traps(string path) => Assert.Null(Rules().MatchPath(path));

    [Fact]
    public void More_paths_can_be_configured()
    {
        var rules = Rules("/admin, old-site/");

        Assert.Equal(TrapKind.DecoyPage, rules.MatchPath("/Admin/users"));
        Assert.Equal(TrapKind.DecoyPage, rules.MatchPath("/old-site"));
        Assert.Null(rules.MatchPath("/administration"));
        Assert.Null(Rules(" , / ").MatchPath("/anything"));
    }

    [Theory]
    // Attack tools don't send Fetch Metadata; "none" is an address that was typed, or opened from another program.
    [InlineData(true, "/.env", null, null, null)]
    [InlineData(true, "/.env", "none", "document", null)]
    // Links and images on other sites, and in notes.
    [InlineData(false, "/.env", "cross-site", "image", null)]
    [InlineData(false, "/.env", "cross-site", "document", "https://evil.example/")]
    [InlineData(false, "/.env", "same-site", "document", null)]
    [InlineData(false, "/.env", "same-origin", "image", "https://localhost/s/token")]
    [InlineData(false, "/api/admin", "same-origin", "image", "https://localhost/")]
    // The service worker passes requests on with an empty destination.
    [InlineData(false, "/.env", "same-origin", "empty", "https://localhost/")]
    // The developer tools' console, and the hidden link on the sign-in page.
    [InlineData(true, "/api/admin", "same-origin", "empty", "https://localhost/")]
    [InlineData(true, "/private/backup", "same-origin", "document", "https://localhost/Account/Login?returnUrl=%2F")]
    [InlineData(false, "/private/backup", "same-origin", "document", "https://localhost/s/token")]
    public void Only_visitors_who_went_there_themselves_count(bool deliberate, string path, string? site, string? dest, string? referer)
    {
        var request = new DefaultHttpContext().Request;
        request.Path = path;
        if (site is not null) request.Headers["Sec-Fetch-Site"] = site;
        if (dest is not null) request.Headers["Sec-Fetch-Dest"] = dest;
        if (referer is not null) request.Headers.Referer = referer;

        Assert.Equal(deliberate, TrapRules.IsDeliberate(request));

        request.Headers["Sec-Purpose"] = "prefetch;prerender";
        Assert.False(TrapRules.IsDeliberate(request));
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7", true)]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7", true)]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64", true)]
    [InlineData("127.0.0.1", "127.0.0.1", false)]
    [InlineData("::1", "::/64", false)]
    [InlineData("172.18.0.3", "172.18.0.3", false)]
    [InlineData("172.32.0.3", "172.32.0.3", true)]
    [InlineData("100.100.1.1", "100.100.1.1", false)]
    [InlineData("fd00::1", "fd00::/64", false)]
    public void Addresses_are_blocked_one_by_one_or_by_64(string address, string blocked, bool isPublic)
    {
        var ip = AddressRules.Normalize(IPAddress.Parse(address))!;

        Assert.Equal(blocked, AddressRules.ToBlock(ip));
        Assert.Equal(isPublic, AddressRules.IsPublic(ip));
    }
}

/// <summary>Who is blocked when a trap is triggered, and who isn't.</summary>
public class HoneyTrapBlockingTests
{
    private const string Visitor = HoneyTrapHost.Visitor;

    [Fact]
    public async Task A_visitor_who_opens_a_decoy_page_is_blocked_from_everything()
    {
        await using var host = HoneyTrapHost.Create();
        var scanner = host.Anonymous();
        await scanner.GetAsync("/Account/Login").AssertStatusAsync(HttpStatusCode.Redirect);

        // The trap looks like any other missing page.
        var missing = await host.Anonymous("203.0.113.8").GetAsync("/no-such-page").AssertStatusAsync(HttpStatusCode.NotFound);
        var trap = await scanner.GetAsync("/wp-login.php").AssertStatusAsync(HttpStatusCode.NotFound);
        Assert.Equal(await missing.Content.ReadAsStringAsync(), await trap.Content.ReadAsStringAsync());

        foreach (var url in new[] { "/", "/Account/Login", "/api/auth/status", "/healthz", "/css/app.css", "/robots.txt", "/s/token" })
        {
            var response = await scanner.GetAsync(url).AssertStatusAsync(HttpStatusCode.Forbidden);
            Assert.Equal("Access denied.", await response.Content.ReadAsStringAsync());
            Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType); // browsers won't show it without
            Assert.True(response.Headers.CacheControl!.NoStore);
        }
        await host.Anonymous("203.0.113.8").GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_signed_in_visitor_loses_their_address_and_their_account_on_every_device()
    {
        await using var host = HoneyTrapHost.Create();
        var user = await host.Factory.CreateUserAsync();
        var bystander = await host.Factory.CreateUserAsync();
        var otherDevice = await host.SignInAsync(user, "198.51.100.1");
        var token = (await (await otherDevice.PostJsonAsync("/api/account/tokens", new { name = "cli" })).ReadJsonAsync()).Str("token");
        var api = host.Anonymous("198.51.100.2");
        api.DefaultRequestHeaders.Authorization = new("Bearer", token);
        await api.GetAsync("/api/v1/quick/binders").AssertStatusAsync(HttpStatusCode.OK);
        var browser = await host.SignInAsync(user);

        await browser.GetAsync("/api/admin/users").AssertStatusAsync(HttpStatusCode.NotFound);

        await browser.GetAsync("/api/session").AssertStatusAsync(HttpStatusCode.Forbidden);
        await otherDevice.GetAsync("/api/session").AssertStatusAsync(HttpStatusCode.Unauthorized);
        await api.GetAsync("/api/v1/quick/binders").AssertStatusAsync(HttpStatusCode.Unauthorized);
        var home = await otherDevice.GetAsync("/").AssertStatusAsync(HttpStatusCode.Redirect);
        Assert.Contains("/Account/Login", home.Headers.Location!.ToString());

        // A recovery code doesn't get them back in, and isn't used up.
        var codes = await host.Factory.WithScopeAsync(sp => sp.GetRequiredService<SyncedNotes.Auth.RecoveryCodeService>().GenerateAsync(user.Id));
        var recover = new { userName = user.UserName, code = codes[0] };
        await host.Anonymous("198.51.100.3").PostJsonAsync("/api/auth/recover", recover).AssertStatusAsync(HttpStatusCode.Unauthorized);

        // Other accounts carry on.
        await (await host.SignInAsync(bystander, "198.51.100.4")).GetAsync("/api/session").AssertStatusAsync(HttpStatusCode.OK);

        // Unblocking lets them sign in again. The sessions from before the block don't come back to life.
        Assert.Contains(user.UserName, await host.CommandAsync("unblock", user.UserName));
        await host.Anonymous("198.51.100.3").PostJsonAsync("/api/auth/recover", recover).AssertStatusAsync(HttpStatusCode.OK);
        await otherDevice.GetAsync("/api/session").AssertStatusAsync(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_api_token_identifies_the_account_too()
    {
        await using var host = HoneyTrapHost.Create(("Block", "User"));
        var user = await host.Factory.CreateUserAsync();
        var created = await (await host.Factory.CreateClientFor(user).PostJsonAsync("/api/account/tokens", new { name = "cli" })).ReadJsonAsync();
        var api = host.Anonymous();
        api.DefaultRequestHeaders.Authorization = new("Bearer", created.Str("token"));

        await api.GetAsync("/api/v1/admin").AssertStatusAsync(HttpStatusCode.NotFound);

        await api.GetAsync("/api/v1/quick/binders").AssertStatusAsync(HttpStatusCode.Unauthorized);
        await host.RunWorkerAsync();
        Assert.Contains("signed in with the API token \"cli\"", Assert.Single(host.Smtp.Messages).TextBody);
    }

    [Theory]
    [InlineData("Both", true, true, true)]
    [InlineData("Both", false, true, false)]
    [InlineData("UserOrIpAddress", true, false, true)]
    [InlineData("UserOrIpAddress", false, true, false)]
    [InlineData("IpAddress", true, true, false)]
    [InlineData("User", true, false, true)]
    [InlineData("User", false, false, false)]
    public async Task What_is_blocked_is_configurable(string block, bool signedIn, bool addressBlocked, bool userBlocked)
    {
        await using var host = HoneyTrapHost.Create(("Block", block));
        var user = await host.Factory.CreateUserAsync();
        var client = signedIn ? await host.SignInAsync(user) : host.Anonymous();

        await client.GetAsync("/.env").AssertStatusAsync(HttpStatusCode.NotFound);

        await host.Anonymous().GetAsync("/healthz").AssertStatusAsync(addressBlocked ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
        Assert.Equal(userBlocked, await host.Factory.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == user.Id && u.BlockedAt != null)));
        await host.RunWorkerAsync();
        Assert.Single(host.Smtp.Messages);
        Assert.Equal(addressBlocked ? 1 : 0, host.Cloudflare.Items.Count);
    }

    [Fact]
    public async Task Links_and_images_cannot_get_someone_else_blocked()
    {
        await using var host = HoneyTrapHost.Create();
        var browser = await host.SignInAsync(await host.Factory.CreateUserAsync());
        foreach (var (site, dest) in new[] { ("cross-site", "image"), ("cross-site", "document"), ("same-origin", "image"), ("same-origin", "document") })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/wp-login.php");
            request.Headers.Add("Sec-Fetch-Site", site);
            request.Headers.Add("Sec-Fetch-Dest", dest);
            await browser.SendAsync(request).AssertStatusAsync(HttpStatusCode.NotFound);
        }

        await browser.GetAsync("/api/session").AssertStatusAsync(HttpStatusCode.OK);
        await host.RunWorkerAsync();
        Assert.Empty(host.Smtp.Messages);
    }

    [Theory]
    [InlineData("172.18.0.3", null, "private address")]        // a reverse proxy the app doesn't know about
    [InlineData(Visitor, "198.51.100.1", "came through a proxy")]
    [InlineData("192.0.2.50", null, "HoneyTraps:NeverBlock")]
    [InlineData("2001:db8:5::1", null, "HoneyTraps:NeverBlock")]
    public async Task Addresses_that_everyone_may_share_and_trusted_ones_are_reported_but_not_blocked(string ip, string? forwardedFor, string reason)
    {
        await using var host = HoneyTrapHost.Create(("NeverBlock", "192.0.2.0/24, 2001:db8:5::/48"));
        var client = host.Anonymous(ip);
        if (forwardedFor is not null) client.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);

        await client.GetAsync("/.git/config").AssertStatusAsync(HttpStatusCode.NotFound);

        await client.GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.OK);
        await host.RunWorkerAsync();
        Assert.Empty(host.Cloudflare.Requests);
        var body = Assert.Single(host.Smtp.Messages).TextBody;
        Assert.Contains("IP address not blocked.", body);
        Assert.Contains(reason, body);
    }

    [Fact]
    public async Task An_ipv6_visitor_cannot_switch_to_a_neighbouring_address()
    {
        await using var host = HoneyTrapHost.Create();

        await host.Anonymous("2001:db8:1:2::a").GetAsync("/xmlrpc.php").AssertStatusAsync(HttpStatusCode.NotFound);

        await host.Anonymous("2001:db8:1:2:ffff::b").GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.Forbidden);
        await host.Anonymous("2001:db8:1:3::a").GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.OK);
        Assert.Contains("2001:db8:1:2::/64", await host.CommandAsync("blocks"));
        Assert.Contains("Unblocked: 2001:db8:1:2::/64", await host.CommandAsync("unblock", "2001:db8:1:2::a"));
        await host.Anonymous("2001:db8:1:2::a").GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Parallel_requests_from_one_scanner_make_one_block_and_one_email()
    {
        await using var host = HoneyTrapHost.Create();
        var scanner = host.Anonymous();

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => scanner.GetAsync($"/{i}.php")));

        Assert.Equal(1, await host.Factory.WithDbAsync(db => db.BlockedAddresses.CountAsync()));
        await host.RunWorkerAsync();
        Assert.Single(host.Smtp.Messages);
    }

    [Fact]
    public async Task Blocked_addresses_expire_and_leave_the_cloudflare_list()
    {
        await using var host = HoneyTrapHost.Create(("IpBlockDays", "7"));
        await host.Anonymous().GetAsync("/.env").AssertStatusAsync(HttpStatusCode.NotFound);
        await host.RunWorkerAsync();
        Assert.Equal("203.0.113.7/32", Assert.Single(host.Cloudflare.Items).Key);

        host.Clock.Advance(TimeSpan.FromDays(6.9));
        await host.RunWorkerAsync();
        await host.Anonymous().GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.Forbidden);
        Assert.Single(host.Cloudflare.Items);

        host.Clock.Advance(TimeSpan.FromDays(0.2));
        await host.Anonymous().GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.OK);
        await host.RunWorkerAsync();
        Assert.Empty(host.Cloudflare.Items);
        Assert.Equal(0, await host.Factory.WithDbAsync(db => db.BlockedAddresses.CountAsync()));
    }

    [Fact]
    public async Task Nothing_happens_when_honey_traps_are_off()
    {
        await using var host = HoneyTrapHost.Create(("Enabled", "false"));
        var user = await host.Factory.CreateUserAsync();
        // Blocks from before it was turned off no longer count.
        await host.Factory.WithScopeAsync(async sp =>
        {
            await sp.GetRequiredService<BlockList>().BlockUserAsync(user.Id, TrapKind.DecoyPage);
            await sp.GetRequiredService<BlockList>().BlockAddressAsync(IPAddress.Parse(Visitor), TrapKind.DecoyPage);
        });
        var browser = await host.SignInAsync(user);

        await browser.GetAsync("/wp-login.php").AssertStatusAsync(HttpStatusCode.NotFound);
        await browser.GetAsync("/robots.txt").AssertStatusAsync(HttpStatusCode.NotFound);
        await host.Anonymous().PostJsonAsync("/api/auth/login/options", new { userName = "root", referral = "x" }).AssertStatusAsync(HttpStatusCode.OK);

        await browser.GetAsync("/api/session").AssertStatusAsync(HttpStatusCode.OK);
        Assert.DoesNotContain("referral", await host.Anonymous().GetStringAsync("/Account/Login"));
        await host.RunWorkerAsync();
        Assert.Empty(host.Smtp.Messages);
    }

    [Theory]
    [InlineData("NeverBlock", "203.0.113.0/33", "HoneyTraps:NeverBlock")]
    [InlineData("Email:To", "not an address", "HoneyTraps:Email:To")]
    public async Task Settings_that_are_wrong_stop_the_app_from_starting(string key, string value, string message)
    {
        await using var host = HoneyTrapHost.Create((key, value));

        var error = Assert.Throws<InvalidOperationException>(() => host.Anonymous());
        Assert.Contains(message, error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reminders_of_a_blocked_account_wait_until_it_is_unblocked(bool enabled)
    {
        await using var host = HoneyTrapHost.Create(("Enabled", enabled.ToString()));
        var user = await host.Factory.CreateUserAsync();
        var id = Guid.NewGuid();
        var due = host.Clock.GetUtcNow().AddMinutes(10).ToUnixTimeMilliseconds();
        await host.Factory.WithDbAsync(async db =>
        {
            db.Notes.Add(new SyncedNotes.Data.Note { Id = id, UserId = user.Id, Title = "Secret", RemindAt = due });
            await db.SaveChangesAsync();
        });
        var reminders = host.Factory.Services.GetRequiredService<ReminderService>();
        var blocks = host.Factory.Services.GetRequiredService<BlockList>();
        Task<bool> HandledAsync() => host.Factory.WithDbAsync(db => db.Notes.AnyAsync(n => n.Id == id && n.ReminderSentAt != null));

        await blocks.BlockUserAsync(user.Id, TrapKind.DecoyApi);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(await reminders.RunOnceAsync()); // not "due in the past", which would make the service spin
        Assert.Equal(!enabled, await HandledAsync()); // turning honey traps off lifts the block

        await blocks.UnblockAsync(user.UserName);
        await reminders.RunOnceAsync();
        Assert.True(await HandledAsync());
    }
}

/// <summary>The traps on the sign-in pages.</summary>
public class HoneyTrapFormTests
{
    private const string Visitor = HoneyTrapHost.Visitor;

    [Theory]
    [InlineData("/Account/Login")]
    [InlineData("/Account/Recover")]
    [InlineData("/Account/Register")]
    public async Task Sign_in_pages_have_a_field_and_a_link_that_people_do_not_see(string page)
    {
        await using var host = HoneyTrapHost.Create();
        await host.Factory.CreateUserAsync();

        var html = await host.Anonymous().GetStringAsync(page);

        Assert.Matches("""<div class="auth-extra" aria-hidden="true">\s*<label for="referral">Leave this field empty</label>\s*<input type="text" id="referral"[^>]*tabindex="-1"[^>]*autocomplete="off" """.TrimEnd(), html);
        Assert.Matches("""<a href="/private/backup"[^>]*hidden>""", html);
        Assert.Equal("User-agent: *\nDisallow: /private/\n", await host.Anonymous().GetStringAsync("/robots.txt"));
    }

    [Theory]
    [InlineData("/api/auth/login/options")]
    [InlineData("/api/auth/recover")]
    [InlineData("/api/auth/register/options")]
    public async Task Filling_in_the_hidden_field_is_a_trap(string url)
    {
        await using var host = HoneyTrapHost.Create();
        var bot = host.Anonymous();
        await bot.PostJsonAsync(url, new { userName = "alex", code = "AAAAA-BBBBB", referral = "" });
        await bot.GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.OK);

        await bot.PostJsonAsync(url, new { userName = "alex", code = "AAAAA-BBBBB", referral = "https://spam.example" }).AssertStatusAsync(HttpStatusCode.Forbidden);

        await bot.GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.Forbidden);
        await host.RunWorkerAsync();
        var body = Assert.Single(host.Smtp.Messages).TextBody;
        Assert.Contains("Hidden form field", body);
        Assert.Contains("https://spam.example", body);
    }

    [Theory]
    [InlineData("/api/auth/login/options")]
    [InlineData("/api/auth/recover")]
    public async Task Signing_in_as_an_administrator_that_does_not_exist_is_a_trap(string url)
    {
        await using var host = HoneyTrapHost.Create();
        var intruder = host.Anonymous();

        await intruder.PostJsonAsync(url, new { userName = " Admin ", code = "AAAAA-BBBBB" }).AssertStatusAsync(HttpStatusCode.Forbidden);

        await intruder.GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Someone_who_is_really_called_admin_can_register_and_sign_in()
    {
        await using var host = HoneyTrapHost.Create();
        var visitor = host.Anonymous();

        await visitor.PostJsonAsync("/api/auth/register/options", new { userName = "admin" }).AssertStatusAsync(HttpStatusCode.OK);
        var user = await host.Factory.CreateUserAsync("admin");

        await visitor.PostJsonAsync("/api/auth/login/options", new { userName = "admin" }).AssertStatusAsync(HttpStatusCode.OK);
        await (await host.SignInAsync(user)).GetAsync("/api/session").AssertStatusAsync(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Following_the_hidden_link_is_a_trap()
    {
        await using var host = HoneyTrapHost.Create();
        await host.Anonymous().GetAsync(TrapRules.HiddenPath).AssertStatusAsync(HttpStatusCode.NotFound);
        await host.Anonymous().GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.Forbidden);
    }
}

/// <summary>The Cloudflare list, the emails and the commands.</summary>
public class HoneyTrapReportingTests
{
    private const string Visitor = HoneyTrapHost.Visitor;

    [Fact]
    public async Task The_email_says_what_happened_who_did_it_and_what_was_done()
    {
        await using var host = HoneyTrapHost.Create(("Email:Prefix", "[SECURITY]"), ("Email:UserName", "mailer"), ("Email:Password", "secret"),
            ("Email:To", "owner@example.com, second@example.com"));
        var user = await host.Factory.CreateUserAsync("alex");
        var browser = await host.SignInAsync(user);
        browser.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "EvilBrowser/1.0");
        browser.DefaultRequestHeaders.Add("CF-IPCountry", "GB");
        browser.DefaultRequestHeaders.Add("CF-Ray", "8f1a2b3c4d5e6f70-LHR");

        await browser.GetAsync("/api/admin/users?id=1").AssertStatusAsync(HttpStatusCode.NotFound);
        await host.RunWorkerAsync();

        var message = Assert.Single(host.Smtp.Messages);
        Assert.Equal("[SECURITY] Honey trap triggered on localhost by alex from 203.0.113.7", message.Subject);
        Assert.Equal(["owner@example.com", "second@example.com"], message.To.Mailboxes.Select(m => m.Address));
        Assert.Equal("notes@example.com", message.From.Mailboxes.Single().Address);
        var body = message.TextBody!.ReplaceLineEndings("\n");
        foreach (var expected in new[]
        {
            "Decoy API", "GET /api/admin/users?id=1", "2026-12-22 09:00:00 UTC", "alex, signed in with a browser session",
            "203.0.113.7", "GB", "EvilBrowser/1.0", "8f1a2b3c4d5e6f70-LHR",
            "Blocked until you unblock it.", "Blocked 203.0.113.7 until 2027-01-21 09:00:00 UTC.", "Added to the Zero Trust list.",
            "dotnet SyncedNotes.dll unblock 203.0.113.7\n", "dotnet SyncedNotes.dll unblock alex\n",
        })
        {
            Assert.Contains(expected, body);
        }
        // The signature starts with the prefix too.
        Assert.EndsWith("\n-- \n[SECURITY] SyncedNotes honey traps on localhost", body.TrimEnd('\n'));
        Assert.Contains(host.Smtp.Commands, c => c.StartsWith("AUTH PLAIN"));
    }

    [Fact]
    public async Task The_prefix_is_ALERT_unless_configured()
    {
        await using var host = HoneyTrapHost.Create();
        await host.Anonymous().GetAsync("/.env");
        await host.RunWorkerAsync();
        Assert.StartsWith("[ALERT] ", Assert.Single(host.Smtp.Messages).Subject);
    }

    [Fact]
    public async Task Text_from_the_visitor_cannot_forge_lines_in_the_email()
    {
        await using var host = HoneyTrapHost.Create();
        await host.Anonymous().GetAsync("/.env%0D%0AWHAT%20WAS%20DONE%0D%0A%20%20Nothing%E2%80%AE");
        await host.Anonymous("198.51.100.9").PostJsonAsync("/api/auth/recover", new { userName = "x", code = "x", referral = "a\r\nBcc: b@example.com\r\n" + new string('x', 5000) });
        await host.RunWorkerAsync();

        Assert.Equal(2, host.Smtp.Messages.Count);
        Assert.All(host.Smtp.Messages, m =>
        {
            Assert.Empty(m.Bcc);
            Assert.Single(m.TextBody!.Split('\n'), line => line.StartsWith("WHAT WAS DONE"));
            Assert.DoesNotContain("\nBcc:", m.TextBody);
            Assert.DoesNotContain('\u202E', m.TextBody);
            Assert.True(m.TextBody.Length < 3000);
        });
    }

    [Fact]
    public async Task Emails_are_retried_when_the_mail_server_is_down()
    {
        await using var host = HoneyTrapHost.Create();
        host.Smtp.Refuse = true;
        await host.Anonymous().GetAsync("/.env");
        Assert.Equal(TimeSpan.FromMinutes(1), await host.RunWorkerAsync());

        host.Smtp.Refuse = false;
        await host.RunWorkerAsync(); // too soon
        Assert.Empty(host.Smtp.Messages);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await host.RunWorkerAsync();
        await host.RunWorkerAsync();
        Assert.Single(host.Smtp.Messages);
    }

    [Fact]
    public async Task Nothing_is_sent_unencrypted_unless_configured()
    {
        await using var host = HoneyTrapHost.Create(("Email:Security", "Auto"), ("Email:UserName", "mailer"), ("Email:Password", "secret"));
        await host.Anonymous().GetAsync("/.env");
        await host.RunWorkerAsync(); // the test server doesn't offer STARTTLS

        Assert.Empty(host.Smtp.Messages);
        Assert.DoesNotContain(host.Smtp.Commands, c => c.StartsWith("AUTH") || c.StartsWith("MAIL"));
    }

    [Fact]
    public async Task Email_can_be_turned_off_on_its_own()
    {
        await using var host = HoneyTrapHost.Create(("Email:Enabled", "false"));
        await host.Anonymous().GetAsync("/.env");
        await host.RunWorkerAsync();

        Assert.Empty(host.Smtp.Commands);
        Assert.Single(host.Cloudflare.Items);
        await host.Anonymous().GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_flood_does_not_fill_the_inbox()
    {
        await using var host = HoneyTrapHost.Create(("Block", "User")); // so that nobody is stopped
        for (var i = 1; i <= HoneyTrapWorker.MaxEmailsPerHour + 5; i++)
        {
            await host.Anonymous($"198.51.100.{i}").GetAsync("/.env");
            await host.Anonymous($"198.51.100.{i}").GetAsync("/.git/HEAD");
        }
        await host.RunWorkerAsync();
        Assert.Equal(HoneyTrapWorker.MaxEmailsPerHour, host.Smtp.Messages.Count);
        Assert.Single(host.Smtp.Messages, m => m.TextBody!.Contains("5 other alerts weren't emailed"));

        host.Clock.Advance(TimeSpan.FromHours(1));
        await host.Anonymous("198.51.100.1").GetAsync("/.env");
        await host.RunWorkerAsync();
        Assert.Equal(HoneyTrapWorker.MaxEmailsPerHour + 1, host.Smtp.Messages.Count);
    }

    [Fact]
    public async Task Cloudflare_failures_are_reported_and_retried()
    {
        await using var host = HoneyTrapHost.Create();
        host.Cloudflare.Failure = (HttpStatusCode.Forbidden, "Authentication error");
        await host.Anonymous().GetAsync("/.env");
        await host.RunWorkerAsync();

        await host.Anonymous().GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.Forbidden); // blocked here all the same
        Assert.Contains("Not added yet. The server keeps trying. Cloudflare answered 403: Authentication error",
            Assert.Single(host.Smtp.Messages).TextBody);

        host.Cloudflare.Failure = null;
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await host.RunWorkerAsync();
        Assert.Equal("203.0.113.7/32", Assert.Single(host.Cloudflare.Items).Key);
        Assert.Contains("in the Cloudflare list", await host.CommandAsync("blocks"));
    }

    [Fact]
    public async Task Entries_that_someone_else_added_to_the_list_are_left_alone()
    {
        await using var host = HoneyTrapHost.Create();
        host.Cloudflare.Items["203.0.113.7"] = "Added by hand"; // the same address, written differently
        host.Cloudflare.Items["192.0.2.0/24"] = null;

        await host.Anonymous().GetAsync("/.env");
        await host.Anonymous("198.51.100.1").GetAsync("/.env");
        await host.RunWorkerAsync();
        Assert.Equal(["192.0.2.0/24", "198.51.100.1/32", "203.0.113.7"], host.Cloudflare.Items.Keys.Order());
        Assert.StartsWith(CloudflareSync.Marker, host.Cloudflare.Items["198.51.100.1/32"]);

        await host.CommandAsync("unblock", "--all");
        Assert.Equal(["192.0.2.0/24", "203.0.113.7"], host.Cloudflare.Items.Keys.Order());
    }

    [Fact]
    public async Task Cloudflare_is_optional()
    {
        await using var host = HoneyTrapHost.Create(("Cloudflare:ApiToken", ""));
        await host.Anonymous().GetAsync("/.env");
        await host.RunWorkerAsync();

        Assert.Empty(host.Cloudflare.Requests);
        Assert.Contains("Not set up. Missing: HoneyTraps:Cloudflare:ApiToken.", Assert.Single(host.Smtp.Messages).TextBody);
        await host.Anonymous().GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_command_line_lists_and_ends_blocks()
    {
        await using var host = HoneyTrapHost.Create();
        Assert.Equal("Nothing is blocked.", (await host.CommandAsync("blocks")).Trim());
        var user = await host.Factory.CreateUserAsync("alex");
        await (await host.SignInAsync(user)).GetAsync("/.env");
        await host.RunWorkerAsync();

        var list = await host.CommandAsync("blocks");
        Assert.Contains("Account  alex  blocked 2026-12-22 09:00 UTC (decoy page)", list);
        Assert.Contains("Address  203.0.113.7  blocked 2026-12-22 09:00 UTC (decoy page), ends 2027-01-21 09:00 UTC, in the Cloudflare list", list);

        Assert.Contains("'198.51.100.1' isn't blocked.", await host.CommandAsync("unblock", "198.51.100.1"));
        Assert.Contains("Unblocked: 203.0.113.7", await host.CommandAsync("unblock", Visitor));
        Assert.Empty(host.Cloudflare.Items);
        await host.Anonymous().GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.OK);
        Assert.Contains("Unblocked: alex", await host.CommandAsync("unblock", "ALEX"));
        Assert.Equal("Nothing is blocked.", (await host.CommandAsync("blocks")).Trim());
        Assert.False(await host.Factory.Services.RunHoneyTrapCommandAsync(["--urls", "http://localhost"], TextWriter.Null));
    }

    [Fact]
    public async Task A_running_server_notices_blocks_that_another_process_changed()
    {
        await using var host = HoneyTrapHost.Create();
        await host.Anonymous().GetAsync("/.env");
        await host.Anonymous().GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.Forbidden);

        await host.Factory.WithDbAsync(db => db.BlockedAddresses.ExecuteDeleteAsync());
        await host.Anonymous().GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.Forbidden);
        host.Clock.Advance(BlockList.RefreshInterval);
        await host.Anonymous().GetAsync("/healthz").AssertStatusAsync(HttpStatusCode.OK);
    }
}
