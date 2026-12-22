using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncedNotes.Auth;
using SyncedNotes.Data;

namespace SyncedNotes.HoneyTraps;

/// <summary>
/// Reacts to a triggered trap: blocks the account, the IP address or both on this server straight away, and leaves the
/// slower work (Cloudflare and the email) to <see cref="HoneyTrapWorker"/>.
/// </summary>
public sealed class HoneyTrapService(
    BlockList blocks,
    AddressRules addresses,
    TrapAlertQueue alerts,
    AppDbContext db,
    IOptions<HoneyTrapOptions> options,
    IOptions<IdentityPasskeyOptions> passkeys,
    TimeProvider time,
    ILogger<HoneyTrapService> logger)
{
    /// <param name="input">What the visitor typed, for traps in a form.</param>
    public async Task TriggerAsync(HttpContext context, TrapKind trap, string? input = null)
    {
        // Nothing here is cancelled when the visitor disconnects: hanging up must not be a way out of being blocked.
        var request = context.Request;
        var (user, signedInWith) = await IdentifyAsync(context);
        var ip = AddressRules.Normalize(context.Connection.RemoteIpAddress);

        var target = options.Value.Block;
        var blockUser = user is not null && target != BlockTarget.IpAddress;
        var notBlockedReason = target switch
        {
            BlockTarget.User => "HoneyTraps:Block is set to User.",
            BlockTarget.UserOrIpAddress when user is not null => "The account was blocked instead (HoneyTraps:Block is set to UserOrIpAddress).",
            _ => ReasonNotToBlock(request, ip),
        };

        if (blockUser) await blocks.BlockUserAsync(user!.Id, trap);
        long? blockedUntil = null;
        if (notBlockedReason is null) blockedUntil = await blocks.BlockAddressAsync(ip!, trap);

        var alert = new TrapAlert
        {
            Trap = trap,
            At = time.GetUtcNow(),
            Site = passkeys.Value.ServerDomain ?? TrapAlert.Clean(request.Host.Value, 100) ?? "SyncedNotes",
            Request = TrapAlert.Clean($"{request.Method} {request.PathBase}{request.Path}{request.QueryString}")!,
            Input = TrapAlert.Clean(input, 100),
            UserId = user?.Id,
            UserName = user?.UserName,
            DisplayName = TrapAlert.Clean(user?.DisplayName, 100),
            SignedInWith = signedInWith,
            IpAddress = ip?.ToString(),
            Country = TrapAlert.Clean(request.Headers["CF-IPCountry"], 10),
            UserAgent = TrapAlert.Clean(request.Headers.UserAgent),
            Referer = TrapAlert.Clean(request.Headers.Referer),
            CloudflareRay = TrapAlert.Clean(request.Headers["CF-Ray"], 40),
            UserBlocked = blockUser,
            BlockedAddress = notBlockedReason is null ? AddressRules.ToBlock(ip!) : null,
            BlockedUntil = blockedUntil,
            NotBlockedReason = notBlockedReason,
        };
        logger.LogWarning(
            "Honey trap triggered ({Trap}): {Request} from {IpAddress}, account {UserName}. Address blocked: {AddressBlocked}. Account blocked: {UserBlocked}.",
            trap.ShortName(), alert.Request, alert.IpAddress ?? "unknown", alert.UserName ?? "none", alert.BlockedAddress ?? "no", blockUser);
        alerts.Add(alert);
    }

    /// <summary>Null when the address can be blocked, otherwise why that would be a bad idea.</summary>
    private string? ReasonNotToBlock(HttpRequest request, IPAddress? ip)
    {
        const string proxyAdvice = "set ASPNETCORE_FORWARDEDHEADERS_ENABLED=true so that it sees visitors' own addresses.";
        if (ip is null) return "The server doesn't know the visitor's address.";
        if (addresses.IsNeverBlocked(ip)) return "The address is listed in HoneyTraps:NeverBlock.";
        if (!AddressRules.IsPublic(ip))
        {
            return "It's a private address, which every visitor may share. If the app is behind a reverse proxy, " + proxyAdvice;
        }
        // ASP.NET Core adds X-Original-For when it uses X-Forwarded-For. Without it, the address belongs to a proxy that
        // the app hasn't been told about, and blocking that would block everyone.
        if (request.Headers.ContainsKey("X-Forwarded-For") && !request.Headers.ContainsKey("X-Original-For"))
        {
            return "The request came through a proxy, so this may be the proxy's address. If the app is behind a reverse proxy, " + proxyAdvice;
        }
        return null;
    }

    private async Task<(AppUser? User, string? SignedInWith)> IdentifyAsync(HttpContext context)
    {
        var principal = context.User;
        if (principal.Identity?.IsAuthenticated != true && context.Request.Headers.ContainsKey("Authorization"))
        {
            // API tokens are normally only read by the integration API.
            principal = (await context.AuthenticateAsync(ApiTokenDefaults.Scheme)).Principal ?? principal;
        }
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { } userId) return (null, null);

        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null) return (null, null);
        if (!Guid.TryParse(principal.FindFirstValue(ApiTokenDefaults.TokenIdClaim), out var tokenId)) return (user, "a browser session");
        var token = await db.ApiTokens.Where(t => t.Id == tokenId).Select(t => t.Name).FirstOrDefaultAsync();
        return (user, $"the API token \"{TrapAlert.Clean(token, 100)}\"");
    }
}
