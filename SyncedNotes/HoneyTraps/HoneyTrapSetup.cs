using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncedNotes.Data;
using SyncedNotes.Infrastructure;
using SyncedNotes.Services;

namespace SyncedNotes.HoneyTraps;

/// <summary>Registers the honey traps, and their commands for the server's command line.</summary>
public static class HoneyTrapSetup
{
    public static void AddHoneyTraps(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<HoneyTrapOptions>(config.GetSection(HoneyTrapOptions.Section));
        services.AddSingleton<AddressRules>();
        services.AddSingleton<TrapRules>();
        services.AddSingleton<BlockList>();
        services.AddSingleton<TrapAlertQueue>();
        services.AddSingleton<CloudflareSync>();
        services.AddSingleton<TrapAlertMailer>();
        services.AddSingleton<HoneyTrapWorker>();
        services.AddScoped<HoneyTrapService>();
        services.AddHttpClient(CloudflareSync.HttpClientName, client =>
            {
                client.BaseAddress = new Uri("https://api.cloudflare.com/client/v4/");
                client.Timeout = TimeSpan.FromSeconds(15);
                client.DefaultRequestHeaders.UserAgent.ParseAdd($"SyncedNotes/{AppInfo.Version}");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        if (config.GetSection(HoneyTrapOptions.Section).Get<HoneyTrapOptions>()?.Enabled != false &&
            !config.GetValue<bool>("DisableBackgroundHoneyTraps"))
        {
            services.AddHostedService(sp => sp.GetRequiredService<HoneyTrapWorker>());
        }
    }

    /// <summary>
    /// Checks the settings when the app starts and logs what's on. Settings that are wrong stop the app; ones that are
    /// only missing turn off the part that needs them.
    /// </summary>
    public static void CheckHoneyTraps(this IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<HoneyTrapOptions>>().Value;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("SyncedNotes.HoneyTraps");
        if (!options.Enabled)
        {
            logger.LogInformation("Honey traps are off (HoneyTraps:Enabled).");
            return;
        }

        services.GetRequiredService<AddressRules>();
        if (options.Email.IsActive)
        {
            try
            {
                TrapAlertMailer.Addresses(options.Email);
            }
            catch (MimeKit.ParseException ex)
            {
                throw new InvalidOperationException($"HoneyTraps:Email:To or HoneyTraps:Email:From isn't a valid email address: {ex.Message}");
            }
        }
        logger.LogInformation("Honey traps are on, blocking: {Block}. Email alerts: {Email}. Cloudflare: {Cloudflare}.",
            options.Block,
            Status(options.Email.Enabled, options.Email.Missing()),
            Status(options.Cloudflare.Enabled, options.Cloudflare.Missing()));

        static string Status(bool enabled, IEnumerable<string> missing) =>
            !enabled ? "off" : missing.ToList() is { Count: > 0 } names ? $"not set up (missing {string.Join(", ", names)})" : "on";
    }

    /// <summary>
    /// Runs <c>blocks</c> (lists what's blocked) or <c>unblock &lt;IP address or username | --all&gt;</c>. Returns false when
    /// <paramref name="args"/> is something else.
    /// </summary>
    public static async Task<bool> RunHoneyTrapCommandAsync(this IServiceProvider services, string[] args, TextWriter output)
    {
        switch (args)
        {
            case ["blocks", ..]:
                await ListAsync(services, output);
                return true;

            case ["unblock", var target, ..]:
                var unblocked = await services.GetRequiredService<BlockList>().UnblockAsync(target == "--all" ? null : target);
                if (unblocked.Count == 0)
                {
                    await output.WriteLineAsync(target == "--all" ? "Nothing is blocked." : $"'{target}' isn't blocked.");
                    // A block that ended earlier may still have to be taken out of the Cloudflare list, so carry on.
                }
                else
                {
                    await output.WriteLineAsync($"Unblocked: {string.Join(", ", unblocked)}");
                    await output.WriteLineAsync($"The running server picks this up within {BlockList.RefreshInterval.TotalSeconds:0} seconds.");
                }
                if (await services.GetRequiredService<CloudflareSync>().RunAsync() is { } error)
                {
                    await output.WriteLineAsync($"The Cloudflare list couldn't be updated: {error}");
                    await output.WriteLineAsync("The running server keeps trying. You can also remove the entry in the Zero Trust dashboard.");
                }
                return true;

            case ["unblock"]:
                await output.WriteLineAsync("Usage: unblock <IP address or username>, or unblock --all");
                Environment.ExitCode = 1;
                return true;

            default:
                return false;
        }
    }

    private static async Task ListAsync(IServiceProvider services, TextWriter output)
    {
        static string At(long ms) => $"{DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime:yyyy-MM-dd HH:mm} UTC";

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().NowMs();
        var users = await db.Users.AsNoTracking().Where(u => u.BlockedAt != null).OrderBy(u => u.BlockedAt).ToListAsync();
        var blocked = await db.BlockedAddresses.AsNoTracking()
            .Where(b => b.ExpiresAt == null || b.ExpiresAt > now).OrderBy(b => b.BlockedAt).ToListAsync();

        foreach (var user in users)
        {
            await output.WriteLineAsync($"Account  {user.UserName}  blocked {At(user.BlockedAt!.Value)} ({user.BlockedReason})");
        }
        foreach (var b in blocked)
        {
            await output.WriteLineAsync(
                $"Address  {b.Address}  blocked {At(b.BlockedAt)} ({b.Reason}), {(b.ExpiresAt is { } end ? $"ends {At(end)}" : "no end date")}" +
                (b.CloudflareAddedAt is null ? "" : ", in the Cloudflare list"));
        }
        if (users.Count + blocked.Count == 0) await output.WriteLineAsync("Nothing is blocked.");
    }
}
