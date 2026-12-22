using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace SyncedNotes.HoneyTraps;

/// <summary>Which visitor addresses can be blocked, and how they're written in the block list.</summary>
public sealed class AddressRules
{
    // Addresses that aren't one visitor on the internet. Behind a reverse proxy that the app doesn't know about, every
    // request seems to come from the proxy's own (usually private) address, and blocking that would shut everyone out.
    private static readonly IPNetwork[] NotPublic =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"), // carrier-grade NAT, also used by Tailscale
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("224.0.0.0/3"),
        IPNetwork.Parse("::/127"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("ff00::/8"),
    ];

    private readonly IPNetwork[] _neverBlock;

    public AddressRules(IOptions<HoneyTrapOptions> options)
    {
        // A typo here could lock out the very person it's meant to protect, so it stops the app from starting.
        _neverBlock = [.. HoneyTrapOptions.Split(options.Value.NeverBlock).Select(entry =>
            TryParseNetwork(entry, out var network)
                ? network
                : throw new InvalidOperationException(
                    $"HoneyTraps:NeverBlock has '{entry}', which isn't an IP address or a CIDR range such as 203.0.113.0/24."))];
    }

    public bool IsNeverBlocked(IPAddress address) => _neverBlock.Any(n => n.Contains(address));

    public static bool IsPublic(IPAddress address) => !NotPublic.Any(n => n.Contains(address));

    /// <summary>IPv4 addresses can arrive as IPv6 (::ffff:203.0.113.7) when the server listens on both.</summary>
    public static IPAddress? Normalize(IPAddress? address) =>
        address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;

    /// <summary>
    /// What gets blocked for a visitor's address: a single IPv4 address, or the /64 of an IPv6 address. A /64 is the
    /// smallest network a home or server gets, and its owner can switch between all of its addresses at will.
    /// </summary>
    public static string ToBlock(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return $"{new IPAddress(bytes)}/64";
    }

    /// <summary>Reads an address or a CIDR range; a single address becomes a /32 or /128.</summary>
    public static bool TryParseNetwork(string? text, out IPNetwork network)
    {
        if (IPNetwork.TryParse(text, out network)) return true;
        if (!IPAddress.TryParse(text, out var address)) return false;
        address = Normalize(address)!;
        network = new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32);
        return true;
    }
}
