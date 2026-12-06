namespace SyncedNotes.WebPush;

/// <summary>Settings in the <c>WebPush</c> configuration section.</summary>
public sealed class WebPushOptions
{
    public const string Section = "WebPush";

    /// <summary>Send reminder notifications. When false, reminders still show in the app but nothing is pushed.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The VAPID contact (<c>sub</c>) sent to push services: a <c>mailto:</c> or <c>https:</c> URI. Defaults to the
    /// app's own address when it is served over HTTPS.
    /// </summary>
    public string? Subject { get; set; }

    /// <summary>
    /// The VAPID key pair (base64url: a 65-byte uncompressed public key and a 32-byte private key). When not set,
    /// a key pair is generated once and kept in the database. Changing it invalidates every device's subscription.
    /// </summary>
    public string? PublicKey { get; set; }

    /// <inheritdoc cref="PublicKey"/>
    public string? PrivateKey { get; set; }

    /// <summary>
    /// Extra push service host names (each also allows its subdomains) on top of the built-in list of the push
    /// services that browsers use. The server only ever sends push messages to these hosts.
    /// </summary>
    public string[] AllowedHosts { get; set; } = [];
}
