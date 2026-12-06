using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncedNotes.Data;

namespace SyncedNotes.WebPush;

/// <summary>
/// The application server's VAPID key pair (RFC 8292). Browsers bind each push subscription to its public key, and
/// push services only accept messages signed with the matching private key.
/// </summary>
public sealed class VapidKeys
{
    private readonly ECParameters _parameters;

    public VapidKeys(ECParameters parameters)
    {
        parameters.Validate();
        if (parameters.D is null) throw new ArgumentException("The VAPID key needs its private part.", nameof(parameters));
        _parameters = parameters;
        PublicKey = [0x04, .. parameters.Q.X!, .. parameters.Q.Y!];
        PublicKeyBase64Url = Base64Url.EncodeToString(PublicKey);
    }

    /// <summary>The uncompressed public key (65 bytes): the browser's <c>applicationServerKey</c>.</summary>
    public byte[] PublicKey { get; }

    public string PublicKeyBase64Url { get; }

    public static VapidKeys Generate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new VapidKeys(key.ExportParameters(includePrivateParameters: true));
    }

    /// <summary>Loads base64url keys as written by <see cref="ExportPrivateKey"/> (the format web-push tools use).</summary>
    public static VapidKeys FromBase64Url(string publicKey, string privateKey)
    {
        if (!WebPushCrypto.TryDecode(publicKey, out var q) || q.Length != 65 || q[0] != 0x04)
        {
            throw new InvalidOperationException("The VAPID public key must be a base64url uncompressed P-256 point (65 bytes).");
        }
        if (!WebPushCrypto.TryDecode(privateKey, out var d) || d.Length != 32)
        {
            throw new InvalidOperationException("The VAPID private key must be 32 bytes, base64url-encoded.");
        }

        try
        {
            var keys = new VapidKeys(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = q[1..33], Y = q[33..65] },
                D = d,
            });
            // Importing checks the point is on the curve (and, on some platforms, that the halves match); signing and
            // verifying checks the two halves belong together everywhere.
            using var signer = keys.CreateSigner();
            var probe = signer.SignData("probe"u8, HashAlgorithmName.SHA256);
            if (signer.VerifyData("probe"u8, probe, HashAlgorithmName.SHA256)) return keys;
        }
        catch (CryptographicException)
        {
            // Reported below.
        }
        throw new InvalidOperationException("The VAPID public and private keys don't belong together.");
    }

    public string ExportPrivateKey() => Base64Url.EncodeToString(_parameters.D);

    /// <summary>
    /// The <c>Authorization</c> header value for a push request: <c>vapid t=&lt;JWT&gt;, k=&lt;public key&gt;</c>.
    /// </summary>
    /// <param name="audience">The push endpoint's origin, such as https://fcm.googleapis.com.</param>
    /// <param name="expiresAt">When the token expires; push services reject tokens more than 24 hours out.</param>
    /// <param name="subject">A mailto: or https: contact URI, or null to leave it out.</param>
    public string CreateAuthorization(string audience, DateTimeOffset expiresAt, string? subject)
    {
        var header = Base64Url.EncodeToString("""{"typ":"JWT","alg":"ES256"}"""u8);
        var claims = new Dictionary<string, object> { ["aud"] = audience, ["exp"] = expiresAt.ToUnixTimeSeconds() };
        if (!string.IsNullOrEmpty(subject)) claims["sub"] = subject;
        var body = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(claims));
        var signingInput = $"{header}.{body}";

        // ES256 signatures in a JWT are the raw r || s pair (IEEE P1363), which is .NET's default format.
        using var signer = CreateSigner();
        var signature = signer.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256);
        return $"vapid t={signingInput}.{Base64Url.EncodeToString(signature)}, k={PublicKeyBase64Url}";
    }

    // ECDsa instances aren't thread-safe, and signing is rare (once per push), so each signature gets its own.
    private ECDsa CreateSigner() => ECDsa.Create(_parameters);
}

/// <summary>
/// Provides the VAPID keys: from configuration (<c>WebPush:PublicKey</c> and <c>WebPush:PrivateKey</c>) or, by default,
/// a key pair generated on first start and kept in the database, so restarts and redeploys keep every subscription
/// working.
/// </summary>
public sealed class VapidKeyStore(IServiceScopeFactory scopes, IOptions<WebPushOptions> options)
{
    public const string PublicKeySetting = "WebPush:VapidPublicKey";
    public const string PrivateKeySetting = "WebPush:VapidPrivateKey";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private VapidKeys? _keys;

    public async Task<VapidKeys> GetAsync(CancellationToken ct = default)
    {
        if (_keys is { } cached) return cached;
        await _gate.WaitAsync(ct);
        try
        {
            return _keys ??= await LoadAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<VapidKeys> LoadAsync(CancellationToken ct)
    {
        var configured = options.Value;
        if (!string.IsNullOrWhiteSpace(configured.PublicKey) || !string.IsNullOrWhiteSpace(configured.PrivateKey))
        {
            if (string.IsNullOrWhiteSpace(configured.PublicKey) || string.IsNullOrWhiteSpace(configured.PrivateKey))
            {
                throw new InvalidOperationException("Set both WebPush:PublicKey and WebPush:PrivateKey, or neither.");
            }
            return VapidKeys.FromBase64Url(configured.PublicKey, configured.PrivateKey);
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await ReadAsync(db, ct) is { } stored) return stored;

        var generated = VapidKeys.Generate();
        db.ServerSettings.Add(new ServerSetting { Key = PublicKeySetting, Value = generated.PublicKeyBase64Url });
        db.ServerSettings.Add(new ServerSetting { Key = PrivateKeySetting, Value = generated.ExportPrivateKey() });
        try
        {
            await db.SaveChangesAsync(ct);
            return generated;
        }
        catch (DbUpdateException)
        {
            // Another instance sharing the database saved its key pair first: use that one.
            db.ChangeTracker.Clear();
            return await ReadAsync(db, ct) ?? throw new InvalidOperationException("The VAPID keys couldn't be saved.");
        }
    }

    private static async Task<VapidKeys?> ReadAsync(AppDbContext db, CancellationToken ct)
    {
        var values = await db.ServerSettings.AsNoTracking()
            .Where(s => s.Key == PublicKeySetting || s.Key == PrivateKeySetting)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        return values.TryGetValue(PublicKeySetting, out var pub) && values.TryGetValue(PrivateKeySetting, out var priv)
            ? VapidKeys.FromBase64Url(pub, priv)
            : null;
    }
}
