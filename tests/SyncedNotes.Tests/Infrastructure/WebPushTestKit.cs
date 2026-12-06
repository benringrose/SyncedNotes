using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using SyncedNotes.WebPush;

namespace SyncedNotes.Tests.Infrastructure;

/// <summary>
/// A browser's side of a push subscription: its own P-256 key pair and auth secret, so tests can decrypt what the
/// server sends exactly as a browser would (RFC 8291), independently of the server's encryption code.
/// </summary>
public sealed class FakeBrowser : IDisposable
{
    private readonly ECDiffieHellman _key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    public FakeBrowser(string? endpoint = null)
    {
        Endpoint = endpoint ?? $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}";
        Auth = RandomNumberGenerator.GetBytes(16);
    }

    public string Endpoint { get; }

    public byte[] Auth { get; }

    public byte[] PublicKey => WebPushCrypto.ExportPublicKey(_key);

    /// <summary>The body of POST /api/push/subscriptions, shaped like PushSubscription.toJSON().</summary>
    public object Subscription(string name = "Test browser") => new
    {
        endpoint = Endpoint,
        expirationTime = (long?)null,
        keys = new { p256dh = Base64Url.EncodeToString(PublicKey), auth = Base64Url.EncodeToString(Auth) },
        name,
    };

    /// <summary>Decrypts an aes128gcm push message body (RFC 8188 and 8291).</summary>
    public byte[] Decrypt(byte[] body)
    {
        var salt = body[..16];
        var recordSize = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16, 4));
        Assert.Equal(4096u, recordSize);
        var keyIdLength = body[20];
        Assert.Equal(65, keyIdLength);
        var senderPublicKey = body[21..(21 + keyIdLength)];
        var ciphertext = body[(21 + keyIdLength)..];

        using var sender = WebPushCrypto.ImportPublicKey(senderPublicKey);
        var ecdhSecret = _key.DeriveRawSecretAgreement(sender.PublicKey);
        byte[] keyInfo = [.. "WebPush: info\0"u8, .. PublicKey, .. senderPublicKey];
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ecdhSecret, 32, Auth, keyInfo);
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());

        var record = new byte[ciphertext.Length - 16];
        using var aes = new AesGcm(cek, 16);
        aes.Decrypt(nonce, ciphertext.AsSpan(0, record.Length), ciphertext.AsSpan(record.Length), record);

        // The last record ends with the 0x02 delimiter followed by optional zero padding.
        var end = Array.FindLastIndex(record, b => b != 0);
        Assert.Equal(0x02, record[end]);
        return record[..end];
    }

    public JsonElement DecryptJson(byte[] body) => JsonDocument.Parse(Decrypt(body)).RootElement.Clone();

    public void Dispose() => _key.Dispose();
}

/// <summary>A request the server sent to the fake push service.</summary>
public sealed record SentPush(Uri Endpoint, Dictionary<string, string> Headers, byte[] Body, DateTimeOffset At)
{
    public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : "";
}

/// <summary>
/// Stands in for the browsers' push services: records every request the app makes through the WebPush HTTP client
/// and answers with <see cref="Respond"/> (201 Created by default).
/// </summary>
public sealed class FakePushService
{
    private readonly ConcurrentQueue<SentPush> _sent = new();

    public Func<HttpRequestMessage, HttpStatusCode> Respond { get; set; } = _ => HttpStatusCode.Created;

    public TimeProvider Time { get; set; } = TimeProvider.System;

    public IReadOnlyList<SentPush> Sent => [.. _sent];

    public IReadOnlyList<SentPush> SentTo(FakeBrowser browser) => [.. _sent.Where(p => p.Endpoint.AbsoluteUri == browser.Endpoint)];

    public void Clear() => _sent.Clear();

    /// <summary>Factory options that route the app's push requests here.</summary>
    public FactoryOptions Options(FakeTimeProvider? clock = null, Dictionary<string, string>? settings = null)
    {
        if (clock is not null) Time = clock;
        return new FactoryOptions
        {
            Clock = clock,
            Settings = settings ?? [],
            ConfigureServices = services => services.AddHttpClient(WebPushClient.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new Handler(this)),
        };
    }

    private sealed class Handler(FakePushService service) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            service._sent.Enqueue(new SentPush(request.RequestUri!, headers, body, service.Time.GetUtcNow()));
            return new HttpResponseMessage(service.Respond(request)) { RequestMessage = request };
        }
    }
}

/// <summary>Checks a VAPID Authorization header (RFC 8292) the way a push service does.</summary>
public static class Vapid
{
    public sealed record Token(string Audience, long Expires, string? Subject, string PublicKey);

    public static Token Verify(string authorization)
    {
        Assert.StartsWith("vapid ", authorization);
        var parameters = authorization["vapid ".Length..].Split(',', StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => p[1]);
        var jwt = parameters["t"];
        var publicKey = Base64Url.DecodeFromChars(parameters["k"]);

        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
        Assert.Equal("ES256", header.RootElement.GetProperty("alg").GetString());
        Assert.Equal("JWT", header.RootElement.GetProperty("typ").GetString());

        using var verifier = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = publicKey[1..33], Y = publicKey[33..65] },
        });
        var signature = Base64Url.DecodeFromChars(parts[2]);
        Assert.Equal(64, signature.Length);
        Assert.True(verifier.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), signature, HashAlgorithmName.SHA256),
            "The VAPID signature doesn't verify with the public key it carries.");

        using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
        var root = claims.RootElement;
        return new Token(
            root.GetProperty("aud").GetString()!,
            root.GetProperty("exp").GetInt64(),
            root.TryGetProperty("sub", out var sub) ? sub.GetString() : null,
            parameters["k"]);
    }
}
