using System.Collections.Frozen;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncedNotes.Data;
using SyncedNotes.Infrastructure;

namespace SyncedNotes.HoneyTraps;

/// <summary>
/// The addresses and accounts that honey traps have blocked. They live in the database, and every request is checked
/// against a copy in memory, so turning a blocked scanner away costs next to nothing. The copy is reloaded after
/// <see cref="RefreshInterval"/>, which is how the server learns about the command line's <c>unblock</c>.
/// </summary>
public sealed class BlockList(
    IServiceScopeFactory scopes,
    AddressRules addresses,
    IOptions<HoneyTrapOptions> options,
    TimeProvider time,
    ILogger<BlockList> logger)
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(15);

    private sealed record Snapshot(long LoadedAt, FrozenDictionary<string, long?> Addresses, FrozenSet<string> UserIds);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Snapshot? _snapshot;

    public async ValueTask<bool> IsBlockedAsync(IPAddress? address)
    {
        if (!options.Value.Enabled || AddressRules.Normalize(address) is not { } ip) return false;
        var snapshot = await GetSnapshotAsync();
        return snapshot.Addresses.TryGetValue(AddressRules.ToBlock(ip), out var expiresAt) &&
               (expiresAt is null || expiresAt > time.NowMs()) &&
               !addresses.IsNeverBlocked(ip);
    }

    public async ValueTask<bool> IsUserBlockedAsync(string? userId) =>
        options.Value.Enabled && userId is not null && (await GetSnapshotAsync()).UserIds.Contains(userId);

    /// <summary>Blocks <paramref name="address"/> and returns when the block ends (null = never).</summary>
    public async Task<long?> BlockAddressAsync(IPAddress address, TrapKind trap)
    {
        var now = time.NowMs();
        long? expiresAt = options.Value.IpBlockDays > 0
            ? now + (long)TimeSpan.FromDays(options.Value.IpBlockDays).TotalMilliseconds
            : null;
        var value = AddressRules.ToBlock(address);
        var reason = trap.ShortName();

        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // The row may still be there from an earlier block, or from another request a moment ago.
            Task<int> RenewAsync() => db.BlockedAddresses.Where(b => b.Address == value).ExecuteUpdateAsync(s => s
                .SetProperty(b => b.Reason, reason)
                .SetProperty(b => b.BlockedAt, now)
                .SetProperty(b => b.ExpiresAt, expiresAt));
            if (await RenewAsync() == 0)
            {
                db.BlockedAddresses.Add(new BlockedAddress { Address = value, Reason = reason, BlockedAt = now, ExpiresAt = expiresAt });
                try
                {
                    await db.SaveChangesAsync();
                }
                catch (DbUpdateException) when (db.BlockedAddresses.AsNoTracking().Any(b => b.Address == value))
                {
                    await RenewAsync();
                }
            }
        }
        await ReloadAsync();
        return expiresAt;
    }

    /// <summary>
    /// Blocks the account until it's unblocked. The new security stamp also ends its sessions for good, so a stolen one
    /// doesn't come back afterwards (Identity compares the stamp when it re-validates a cookie, every 30 minutes).
    /// </summary>
    public async Task BlockUserAsync(string userId, TrapKind trap)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = time.NowMs();
            var reason = trap.ShortName();
            var stamp = Guid.NewGuid().ToString("N");
            await db.Users.Where(u => u.Id == userId && u.BlockedAt == null).ExecuteUpdateAsync(s => s
                .SetProperty(u => u.BlockedAt, now)
                .SetProperty(u => u.BlockedReason, reason)
                .SetProperty(u => u.SecurityStamp, stamp)
                // Identity saves every column of a user, so an update already under way could undo the block. Changing
                // the concurrency stamp makes that update fail instead.
                .SetProperty(u => u.ConcurrencyStamp, stamp));
        }
        await ReloadAsync();
    }

    /// <summary>
    /// Ends the block on the matching address and account, or every block when <paramref name="target"/> is null.
    /// Returns what was unblocked. The address's row goes once <see cref="CloudflareSync"/> has cleaned up.
    /// </summary>
    public async Task<IReadOnlyList<string>> UnblockAsync(string? target)
    {
        var unblocked = new List<string>();
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = time.NowMs();

            var blocked = db.BlockedAddresses.Where(b => b.ExpiresAt == null || b.ExpiresAt > now);
            if (target is not null)
            {
                // Takes the address of a visitor as well as the way it's listed (2001:db8::1 or 2001:db8::/64).
                var value = IPAddress.TryParse(target, out var ip) ? AddressRules.ToBlock(AddressRules.Normalize(ip)!) : target;
                blocked = blocked.Where(b => b.Address == value);
            }
            unblocked.AddRange(await blocked.Select(b => b.Address).ToListAsync());
            await blocked.ExecuteUpdateAsync(s => s.SetProperty(b => b.ExpiresAt, now));

            var users = db.Users.Where(u => u.BlockedAt != null);
            if (target is not null)
            {
                var name = target.ToUpperInvariant();
                users = users.Where(u => u.NormalizedUserName == name);
            }
            unblocked.AddRange(await users.Select(u => u.UserName!).ToListAsync());
            await users.ExecuteUpdateAsync(s => s
                .SetProperty(u => u.BlockedAt, (long?)null)
                .SetProperty(u => u.BlockedReason, (string?)null));
        }
        await ReloadAsync();
        return unblocked;
    }

    private async ValueTask<Snapshot> GetSnapshotAsync()
    {
        var current = _snapshot;
        if (current is not null && time.GetElapsedTime(current.LoadedAt) < RefreshInterval) return current;

        // One request reloads; the others carry on with the copy they have, if there is one.
        if (!await _gate.WaitAsync(current is null ? Timeout.Infinite : 0)) return current!;
        try
        {
            if (_snapshot is { } latest && latest != current) return latest;
            return _snapshot = await LoadAsync();
        }
        catch (Exception ex) when (current is not null)
        {
            logger.LogWarning(ex, "The block list couldn't be reloaded; using the previous one.");
            return current;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ReloadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _snapshot = await LoadAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Snapshot> LoadAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var loadedAt = time.GetTimestamp();
        var now = time.NowMs();
        var blocked = await db.BlockedAddresses.AsNoTracking()
            .Where(b => b.ExpiresAt == null || b.ExpiresAt > now)
            .ToDictionaryAsync(b => b.Address, b => b.ExpiresAt);
        var users = await db.Users.Where(u => u.BlockedAt != null).Select(u => u.Id).ToListAsync();
        return new Snapshot(loadedAt, blocked.ToFrozenDictionary(), users.ToFrozenSet());
    }
}
