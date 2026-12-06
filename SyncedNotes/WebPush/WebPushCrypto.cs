using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace SyncedNotes.WebPush;

/// <summary>
/// Message encryption for Web Push (RFC 8291) with the "aes128gcm" content coding (RFC 8188), using only the
/// cryptography built into .NET. Every message gets a new ephemeral key pair and salt, so the push service only ever
/// sees ciphertext that the subscribed browser alone can decrypt.
/// </summary>
public static class WebPushCrypto
{
    /// <summary>The record size written to the header. A push message is always a single record.</summary>
    public const int RecordSize = 4096;

    /// <summary>salt (16) + record size (4) + key id length (1) + key id (65 bytes, the sender's public key).</summary>
    public const int HeaderLength = 86;

    /// <summary>
    /// The largest plaintext that fits in one 4096-byte push message: 4096 minus the header, the 16-byte
    /// authentication tag and the 1-byte padding delimiter (RFC 8291, section 4).
    /// </summary>
    public const int MaxPlaintextLength = RecordSize - HeaderLength - 16 - 1;

    private static readonly byte[] KeyInfoPrefix = Encoding.ASCII.GetBytes("WebPush: info\0");
    private static readonly byte[] CekInfo = Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0");
    private static readonly byte[] NonceInfo = Encoding.ASCII.GetBytes("Content-Encoding: nonce\0");

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> for a browser and returns the request body to POST to its push endpoint.
    /// </summary>
    /// <param name="plaintext">The message, at most <see cref="MaxPlaintextLength"/> bytes.</param>
    /// <param name="userAgentPublicKey">The subscription's <c>p256dh</c> key: an uncompressed P-256 point (65 bytes).</param>
    /// <param name="authSecret">The subscription's 16-byte <c>auth</c> secret.</param>
    /// <param name="senderKey">The ephemeral key. Only tests pass one (to reproduce the RFC's example).</param>
    /// <param name="salt">16 random bytes. Only tests pass one.</param>
    public static byte[] Encrypt(
        ReadOnlySpan<byte> plaintext,
        byte[] userAgentPublicKey,
        byte[] authSecret,
        ECDiffieHellman? senderKey = null,
        byte[]? salt = null)
    {
        if (plaintext.Length > MaxPlaintextLength)
        {
            throw new ArgumentException($"A push message can hold at most {MaxPlaintextLength} bytes.", nameof(plaintext));
        }
        if (authSecret.Length != 16)
        {
            throw new ArgumentException("The authentication secret must be 16 bytes.", nameof(authSecret));
        }
        salt ??= RandomNumberGenerator.GetBytes(16);
        if (salt.Length != 16)
        {
            throw new ArgumentException("The salt must be 16 bytes.", nameof(salt));
        }

        using var receiver = ImportPublicKey(userAgentPublicKey);
        using var ephemeral = senderKey is null ? ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256) : null;
        var sender = senderKey ?? ephemeral!;
        var senderPublicKey = ExportPublicKey(sender);

        // ecdh_secret = ECDH(as_private, ua_public)
        var ecdhSecret = sender.DeriveRawSecretAgreement(receiver.PublicKey);

        // IKM = HKDF(salt = auth_secret, ikm = ecdh_secret, info = "WebPush: info" || 0x00 || ua_public || as_public, L = 32)
        var keyInfo = Concat(KeyInfoPrefix, userAgentPublicKey, senderPublicKey);
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ecdhSecret, 32, authSecret, keyInfo);

        // RFC 8188: the content encryption key and nonce come from the IKM and this message's salt.
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, CekInfo);
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, NonceInfo);

        // A single (and therefore last) record: the plaintext followed by the 0x02 delimiter, with no padding.
        var record = new byte[plaintext.Length + 1];
        plaintext.CopyTo(record);
        record[^1] = 0x02;

        var body = new byte[HeaderLength + record.Length + 16];
        salt.CopyTo(body, 0);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16, 4), RecordSize);
        body[20] = (byte)senderPublicKey.Length;
        senderPublicKey.CopyTo(body, 21);

        using var aes = new AesGcm(cek, 16);
        aes.Encrypt(nonce, record, body.AsSpan(HeaderLength, record.Length), body.AsSpan(HeaderLength + record.Length, 16));

        CryptographicOperations.ZeroMemory(ecdhSecret);
        CryptographicOperations.ZeroMemory(ikm);
        CryptographicOperations.ZeroMemory(cek);
        return body;
    }

    /// <summary>Imports an uncompressed P-256 public key (0x04 || X || Y). Throws if it isn't a point on the curve.</summary>
    public static ECDiffieHellman ImportPublicKey(byte[] uncompressedPoint)
    {
        if (uncompressedPoint.Length != 65 || uncompressedPoint[0] != 0x04)
        {
            throw new CryptographicException("The key must be an uncompressed P-256 point (65 bytes starting with 0x04).");
        }
        var parameters = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = uncompressedPoint[1..33], Y = uncompressedPoint[33..65] },
        };
        parameters.Validate();
        return ECDiffieHellman.Create(parameters);
    }

    /// <summary>Returns the public key as an uncompressed point (0x04 || X || Y).</summary>
    public static byte[] ExportPublicKey(ECAlgorithm key)
    {
        var q = key.ExportParameters(false).Q;
        return Concat([0x04], q.X!, q.Y!);
    }

    /// <summary>
    /// True when <paramref name="p256dh"/> and <paramref name="auth"/> are what a browser's PushSubscription.getKey()
    /// returns: a valid P-256 public key and a 16-byte secret, both base64url-encoded.
    /// </summary>
    public static bool AreValidSubscriptionKeys(string? p256dh, string? auth)
    {
        if (!TryDecode(auth, out var secret) || secret.Length != 16) return false;
        if (!TryDecode(p256dh, out var point)) return false;
        try
        {
            using var key = ImportPublicKey(point);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Decodes base64url, tolerating standard base64 characters and padding (some browsers produce them).</summary>
    public static bool TryDecode(string? value, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(value) || value.Length > 200) return false;
        var normalized = value.Trim().TrimEnd('=').Replace('+', '-').Replace('/', '_');
        try
        {
            bytes = Base64Url.DecodeFromChars(normalized);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }
        return result;
    }
}
