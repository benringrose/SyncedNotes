namespace SyncedNotes.HoneyTraps;

/// <summary>What a honey trap blocks when it's triggered.</summary>
public enum BlockTarget
{
    /// <summary>The IP address, and the account too when the visitor is signed in.</summary>
    Both,
    /// <summary>The account when the visitor is signed in, otherwise the IP address.</summary>
    UserOrIpAddress,
    /// <summary>Only the IP address.</summary>
    IpAddress,
    /// <summary>Only the account. Visitors who aren't signed in are reported but not blocked.</summary>
    User,
}

/// <summary>Settings in the <c>HoneyTraps</c> configuration section.</summary>
public sealed class HoneyTrapOptions
{
    public const string Section = "HoneyTraps";

    /// <summary>Turns the whole feature on or off: the traps, and the blocks they made on this server.</summary>
    public bool Enabled { get; set; } = true;

    public BlockTarget Block { get; set; } = BlockTarget.Both;

    /// <summary>
    /// Days until a blocked IP address is unblocked (0 = never). Addresses change hands, and a Cloudflare list holds
    /// 1,000 entries on most plans, so blocks expire by default. Blocked accounts stay blocked until unblocked.
    /// </summary>
    public int IpBlockDays { get; set; } = 30;

    /// <summary>IP addresses and CIDR ranges that are never blocked, separated by commas.</summary>
    public string NeverBlock { get; set; } = "";

    /// <summary>Extra decoy paths (each also covers everything below it), separated by commas.</summary>
    public string ExtraPaths { get; set; } = "";

    public HoneyTrapEmailOptions Email { get; set; } = new();

    public HoneyTrapCloudflareOptions Cloudflare { get; set; } = new();

    public static string[] Split(string? list) =>
        (list ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public enum SmtpSecurity
{
    /// <summary>TLS from the start on port 465, and STARTTLS (required) on any other port.</summary>
    Auto,
    StartTls,
    Tls,
    /// <summary>No encryption, for a mail relay on the same machine or network.</summary>
    None,
}

/// <summary>Where alerts are sent, and the SMTP server that sends them.</summary>
public sealed class HoneyTrapEmailOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Who gets the alerts. Separate several addresses with commas.</summary>
    public string To { get; set; } = "";

    /// <summary>The sender. Defaults to the SMTP user name when that's an email address, otherwise to the recipient.</summary>
    public string From { get; set; } = "";

    /// <summary>The text that the subject line and the signature start with.</summary>
    public string Prefix { get; set; } = "[ALERT]";

    public string Host { get; set; } = "";

    public int Port { get; set; } = 587;

    public SmtpSecurity Security { get; set; } = SmtpSecurity.Auto;

    public string UserName { get; set; } = "";

    public string Password { get; set; } = "";

    /// <summary>The settings that still have to be filled in before alerts can be sent.</summary>
    public IEnumerable<string> Missing()
    {
        if (string.IsNullOrWhiteSpace(To)) yield return nameof(To);
        if (string.IsNullOrWhiteSpace(Host)) yield return nameof(Host);
    }

    public bool IsActive => Enabled && !Missing().Any();
}

/// <summary>The Zero Trust list that blocked addresses are added to.</summary>
public sealed class HoneyTrapCloudflareOptions
{
    public bool Enabled { get; set; } = true;

    public string AccountId { get; set; } = "";

    /// <summary>The ID of a Zero Trust list of type IP, used by an Access policy.</summary>
    public string ListId { get; set; } = "";

    /// <summary>An API token with the <c>Zero Trust Write</c> permission.</summary>
    public string ApiToken { get; set; } = "";

    /// <summary>The settings that still have to be filled in before addresses can be sent to Cloudflare.</summary>
    public IEnumerable<string> Missing()
    {
        if (string.IsNullOrWhiteSpace(AccountId)) yield return nameof(AccountId);
        if (string.IsNullOrWhiteSpace(ListId)) yield return nameof(ListId);
        if (string.IsNullOrWhiteSpace(ApiToken)) yield return nameof(ApiToken);
    }

    public bool IsActive => Enabled && !Missing().Any();
}
