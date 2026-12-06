using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using SyncedNotes.Tests.Infrastructure;
using SyncedNotes.WebPush;

namespace SyncedNotes.Tests;

/// <summary>Web Push message encryption (RFC 8291), VAPID (RFC 8292) and the push endpoint allowlist.</summary>
public class WebPushTests
{
    private static byte[] B64(string value) => Base64Url.DecodeFromChars(value);

    private static ECDiffieHellman KeyPair(string privateKey, string publicKey)
    {
        var q = B64(publicKey);
        return ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = B64(privateKey),
            Q = new ECPoint { X = q[1..33], Y = q[33..65] },
        });
    }

    [Fact]
    public void Encryption_reproduces_the_example_in_RFC_8291()
    {
        // RFC 8291, section 5 and appendix A.
        var plaintext = "When I grow up, I want to be a watermelon"u8.ToArray();
        var authSecret = B64("BTBZMqHH6r4Tts7J_aSIgg");
        var receiverPublic = B64("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4");
        using var sender = KeyPair(
            "yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw",
            "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        var salt = B64("DGv6ra1nlYgDCS1FRnbzlw");

        var body = WebPushCrypto.Encrypt(plaintext, receiverPublic, authSecret, sender, salt);

        Assert.Equal(
            "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN",
            Base64Url.EncodeToString(body));
    }

    [Fact]
    public void Every_message_uses_a_new_key_and_salt_and_only_the_browser_can_read_it()
    {
        using var browser = new FakeBrowser();
        var message = Encoding.UTF8.GetBytes("""{"title":"Dentist","body":"Bring the forms ✓"}""");

        var first = WebPushCrypto.Encrypt(message, browser.PublicKey, browser.Auth);
        var second = WebPushCrypto.Encrypt(message, browser.PublicKey, browser.Auth);

        Assert.NotEqual(first[..16], second[..16]); // salt
        Assert.NotEqual(first[21..86], second[21..86]); // ephemeral public key
        Assert.Equal(WebPushCrypto.HeaderLength + message.Length + 1 + 16, first.Length);
        Assert.Equal(message, browser.Decrypt(first));
        Assert.Equal(message, browser.Decrypt(second));

        using var stranger = new FakeBrowser();
        Assert.ThrowsAny<CryptographicException>(() => stranger.Decrypt(first));
    }

    [Fact]
    public void A_message_must_fit_in_one_4096_byte_record()
    {
        using var browser = new FakeBrowser();
        var largest = new byte[WebPushCrypto.MaxPlaintextLength];
        Assert.Equal(4096, WebPushCrypto.Encrypt(largest, browser.PublicKey, browser.Auth).Length);
        Assert.Throws<ArgumentException>(() => WebPushCrypto.Encrypt(new byte[largest.Length + 1], browser.PublicKey, browser.Auth));
    }

    [Fact]
    public void Subscription_keys_must_be_a_P256_point_and_a_16_byte_secret()
    {
        using var browser = new FakeBrowser();
        var p256dh = Base64Url.EncodeToString(browser.PublicKey);
        var auth = Base64Url.EncodeToString(browser.Auth);
        Assert.True(WebPushCrypto.AreValidSubscriptionKeys(p256dh, auth));
        // Some browsers have produced standard base64 with padding.
        Assert.True(WebPushCrypto.AreValidSubscriptionKeys(Convert.ToBase64String(browser.PublicKey), Convert.ToBase64String(browser.Auth)));

        var offCurve = browser.PublicKey.ToArray();
        offCurve[40] ^= 0x01;
        Assert.False(WebPushCrypto.AreValidSubscriptionKeys(Base64Url.EncodeToString(offCurve), auth));
        Assert.False(WebPushCrypto.AreValidSubscriptionKeys(Base64Url.EncodeToString(browser.PublicKey[1..]), auth));
        Assert.False(WebPushCrypto.AreValidSubscriptionKeys(p256dh, Base64Url.EncodeToString(new byte[15])));
        Assert.False(WebPushCrypto.AreValidSubscriptionKeys(p256dh, null));
        Assert.False(WebPushCrypto.AreValidSubscriptionKeys("not base64!", auth));
        Assert.False(WebPushCrypto.AreValidSubscriptionKeys(new string('A', 500), auth));
    }

    [Fact]
    public void A_VAPID_token_is_an_ES256_JWT_that_push_services_can_verify()
    {
        var keys = VapidKeys.Generate();
        var expires = DateTimeOffset.UtcNow.AddHours(12);

        var token = Vapid.Verify(keys.CreateAuthorization("https://fcm.googleapis.com", expires, "mailto:admin@example.com"));

        Assert.Equal("https://fcm.googleapis.com", token.Audience);
        Assert.Equal(expires.ToUnixTimeSeconds(), token.Expires);
        Assert.Equal("mailto:admin@example.com", token.Subject);
        Assert.Equal(keys.PublicKeyBase64Url, token.PublicKey);
        Assert.Null(Vapid.Verify(keys.CreateAuthorization("https://push.example", expires, null)).Subject);
    }

    [Fact]
    public void VAPID_keys_round_trip_and_a_mismatched_pair_is_refused()
    {
        var keys = VapidKeys.Generate();
        var loaded = VapidKeys.FromBase64Url(keys.PublicKeyBase64Url, keys.ExportPrivateKey());
        Assert.Equal(keys.PublicKey, loaded.PublicKey);
        Assert.Equal(65, loaded.PublicKey.Length);

        var other = VapidKeys.Generate();
        var mismatch = Assert.Throws<InvalidOperationException>(() => VapidKeys.FromBase64Url(keys.PublicKeyBase64Url, other.ExportPrivateKey()));
        Assert.Contains("don't belong together", mismatch.Message);
        Assert.Throws<InvalidOperationException>(() => VapidKeys.FromBase64Url("short", keys.ExportPrivateKey()));
        Assert.Throws<InvalidOperationException>(() => VapidKeys.FromBase64Url(keys.PublicKeyBase64Url, "c2hvcnQ"));
    }

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc123")]
    [InlineData("https://android.googleapis.com/gcm/send/abc")]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/gAAAAA")]
    [InlineData("https://wns2-par02p.notify.windows.com/w/?token=BQYAAAB")]
    [InlineData("https://web.push.apple.com/QGuQyavXutnMH")]
    [InlineData("https://FCM.googleapis.com./fcm/send/abc")]
    public void Endpoints_of_browser_push_services_are_allowed(string endpoint)
    {
        Assert.True(PushEndpointRules.IsAllowed(endpoint, null, out var error), error);
    }

    [Theory]
    [InlineData("http://fcm.googleapis.com/fcm/send/abc")] // not HTTPS
    [InlineData("https://fcm.googleapis.com:8443/fcm/send/abc")] // not the default port
    [InlineData("https://user:pass@fcm.googleapis.com/fcm/send/abc")]
    [InlineData("https://fcm.googleapis.com.evil.example/send")]
    [InlineData("https://evilfcm.googleapis.com.example/send")]
    [InlineData("https://notfcm.googleapis.co/send")]
    [InlineData("https://localhost/send")]
    [InlineData("https://127.0.0.1/send")]
    [InlineData("https://[::1]/send")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/relative/path")]
    [InlineData("")]
    [InlineData(null)]
    public void Other_endpoints_are_refused_so_the_server_cannot_be_aimed_at_internal_hosts(string? endpoint)
    {
        Assert.False(PushEndpointRules.IsAllowed(endpoint, null, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void Extra_push_services_can_be_allowed_by_configuration()
    {
        Assert.False(PushEndpointRules.IsAllowed("https://push.example.org/sub/1", null, out _));
        Assert.True(PushEndpointRules.IsAllowed("https://push.example.org/sub/1", ["example.org"], out _));
        Assert.True(PushEndpointRules.IsAllowed("https://push.example.org/sub/1", ["push.example.org"], out _));
        Assert.False(PushEndpointRules.IsAllowed("https://push.example.org.attacker.net/sub/1", ["example.org"], out _));
        Assert.False(PushEndpointRules.IsAllowed("https://10.0.0.5/sub/1", ["10.0.0.5"], out _));
        Assert.False(PushEndpointRules.IsAllowed($"https://fcm.googleapis.com/{new string('a', 2100)}", null, out _));
    }
}
