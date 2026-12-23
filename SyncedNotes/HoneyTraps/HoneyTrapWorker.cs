using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncedNotes.Data;
using SyncedNotes.Infrastructure;

namespace SyncedNotes.HoneyTraps;

/// <summary>
/// The part of a honey trap that talks to other servers: updates the Cloudflare list, then emails the alert, which says
/// whether that worked. Also takes expired blocks out of the list. Both are retried with increasing delays.
/// </summary>
public sealed class HoneyTrapWorker(
    IServiceScopeFactory scopes,
    TrapAlertQueue alerts,
    CloudflareSync cloudflare,
    TrapAlertMailer mailer,
    IOptions<HoneyTrapOptions> options,
    TimeProvider time,
    ILogger<HoneyTrapWorker> logger) : BackgroundService
{
    /// <summary>One visitor who keeps triggering traps (because they aren't blocked) gets one email in this time.</summary>
    public static readonly TimeSpan RepeatInterval = TimeSpan.FromHours(1);

    /// <summary>The most emails sent in an hour, so a flood of scanners can't flood the inbox.</summary>
    public const int MaxEmailsPerHour = 20;

    private static readonly TimeSpan MaxIdle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(24);
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<TrapAlert> _outbox = [];
    private readonly Dictionary<(string? Address, string? UserId), long> _lastAlert = [];
    private readonly Queue<long> _emailTimes = [];
    private int _skipped;
    private Retry _cloudflare = Retry.None;
    private Retry _email = Retry.None;
    private string? _cloudflareError;

    /// <summary>When to try again after <paramref name="Failures"/> failures in a row.</summary>
    private sealed record Retry(int Failures, long NotBefore)
    {
        public static readonly Retry None = new(0, 0);

        public Retry Next(long now) =>
            new(Failures + 1, now + (long)RetryDelays[Math.Min(Failures, RetryDelays.Length - 1)].TotalMilliseconds);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TimeSpan wait;
                try
                {
                    wait = await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Handling honey trap alerts failed.");
                    wait = TimeSpan.FromMinutes(1);
                }

                using var sleep = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                await Task.WhenAny(alerts.WaitAsync(sleep.Token), Task.Delay(wait, time, sleep.Token));
                await sleep.CancelAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>Handles everything that's waiting and returns how long to sleep if no new alert comes in.</summary>
    public async Task<TimeSpan> RunOnceAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            while (alerts.TryTake(out var alert)) Accept(alert!);

            var now = time.NowMs();
            if (_cloudflare.NotBefore <= now)
            {
                _cloudflareError = await cloudflare.RunAsync(ct);
                _cloudflare = _cloudflareError is null ? Retry.None : _cloudflare.Next(now);
            }
            if (_email.NotBefore <= now) await SendEmailsAsync(ct);

            var next = new[] { _cloudflare, _email }.Where(r => r.Failures > 0).Select(r => r.NotBefore).DefaultIfEmpty(long.MaxValue).Min();
            return TimeSpan.FromMilliseconds(Math.Clamp(next - time.NowMs(), 1000, (long)MaxIdle.TotalMilliseconds));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Queues an email for <paramref name="alert"/>, unless there have been too many.</summary>
    private void Accept(TrapAlert alert)
    {
        if (!options.Value.Email.IsActive) return;

        var now = alert.At.ToUnixTimeMilliseconds();
        var repeatCutoff = now - (long)RepeatInterval.TotalMilliseconds;
        foreach (var old in _lastAlert.Where(e => e.Value <= repeatCutoff).Select(e => e.Key).ToList()) _lastAlert.Remove(old);
        while (_emailTimes.TryPeek(out var sent) && sent <= now - TimeSpan.FromHours(1).TotalMilliseconds) _emailTimes.Dequeue();

        if (!_lastAlert.TryAdd((alert.IpAddress, alert.UserId), now)) return;
        if (_emailTimes.Count >= MaxEmailsPerHour)
        {
            _skipped++;
            return;
        }
        _emailTimes.Enqueue(now);
        _outbox.Enqueue(alert);
    }

    private async Task SendEmailsAsync(CancellationToken ct)
    {
        while (_outbox.TryPeek(out var alert))
        {
            if (time.GetUtcNow() - alert.At > GiveUpAfter)
            {
                logger.LogError("Gave up emailing the honey trap alert from {At}: {Request}", alert.At, alert.Request);
                _outbox.Dequeue();
                continue;
            }

            try
            {
                await mailer.SendAsync(alert, await CloudflareStatusAsync(alert, ct), _skipped, ct);
            }
            // Whatever the reason (network, TLS, sign-in, a refused recipient), the alert is worth another try.
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _email = _email.Next(time.NowMs());
                logger.LogError("The honey trap alert couldn't be emailed; trying again later: {Error}", ex.Message);
                return;
            }
            _outbox.Dequeue();
            _skipped = 0;
            _email = Retry.None;
        }
    }

    private async Task<string> CloudflareStatusAsync(TrapAlert alert, CancellationToken ct)
    {
        var settings = options.Value.Cloudflare;
        if (!settings.Enabled) return "Not used (HoneyTraps:Cloudflare:Enabled is false).";
        if (!settings.IsActive) return $"Not set up. Missing: {string.Join(", ", settings.Missing().Select(m => $"HoneyTraps:Cloudflare:{m}"))}.";

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.BlockedAddresses.AnyAsync(b => b.Address == alert.BlockedAddress && b.CloudflareAddedAt != null, ct)
            ? "Added to the Zero Trust list."
            : $"Not added yet. The server keeps trying. {_cloudflareError}".TrimEnd();
    }
}
