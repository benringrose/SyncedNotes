using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncedNotes.Data;
using SyncedNotes.Endpoints;
using SyncedNotes.HoneyTraps;
using SyncedNotes.Infrastructure;
using SyncedNotes.Sync;
using SyncedNotes.WebPush;

namespace SyncedNotes.Reminders;

/// <summary>The JSON a reminder notification carries to the service worker.</summary>
public sealed record PushPayload
{
    public string Type { get; init; } = "reminder";
    public string? UserId { get; init; }
    public Guid? NoteId { get; init; }
    public long? RemindAt { get; init; }
    public string? Title { get; init; }
    public string? Body { get; init; }
    /// <summary>True when the account uses the app lock: the notification must not show the note.</summary>
    public bool Private { get; init; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Json);
}

/// <summary>
/// Sends a Web Push notification to each of the user's devices when a note's reminder is due.
/// <para>
/// Delivery is at least once: a reminder is marked handled (<see cref="Note.ReminderSentAt"/>) once every device has
/// either accepted it or turned out not to work, and devices whose push service was temporarily unavailable are retried
/// with increasing delays. Reminders more than <see cref="StaleAfter"/> late (the server was down, for example) are
/// dropped rather than delivered out of the blue. Reminders on trashed notes are skipped. Those of a blocked account wait
/// until it's unblocked, because one of its devices may be an intruder's.
/// </para>
/// </summary>
public sealed class ReminderService(
    IServiceScopeFactory scopes,
    ReminderSignal signal,
    WebPushClient push,
    IOptions<HoneyTrapOptions> honeyTrapOptions,
    TimeProvider time,
    ILogger<ReminderService> logger) : BackgroundService
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    /// <summary>The longest the service sleeps without checking the database, in case a wake-up was missed.</summary>
    public static readonly TimeSpan MaxIdle = TimeSpan.FromMinutes(5);

    public const int BatchSize = 50;

    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];

    private const int SnippetLength = 180;

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Accounts are only blocked while the honey traps are on.</summary>
    private readonly bool _honeyTraps = honeyTrapOptions.Value.Enabled;

    /// <summary>Reminders waiting to be retried, by note id. Kept in memory: after a restart every device is tried again.</summary>
    private readonly Dictionary<Guid, PendingDelivery> _pending = [];

    private sealed class PendingDelivery(long remindAt)
    {
        public long RemindAt { get; } = remindAt;
        /// <summary>Subscriptions that already got this reminder, or never will.</summary>
        public HashSet<Guid> Done { get; } = [];
        public int Attempts { get; set; }
        public long NextAttemptAt { get; set; }
    }

    private sealed record DueNote(Guid Id, string UserId, long RemindAt, string Title, string Content, long? TrashedAt, bool IsDeleted);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // Taken before checking, so a reminder saved while this pass runs still wakes the next one.
                var wake = signal.WaitAsync();
                long? next;
                try
                {
                    next = await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Sending reminders failed.");
                    next = time.NowMs() + (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
                }

                var wait = next is { } due
                    ? TimeSpan.FromMilliseconds(Math.Clamp(due - time.NowMs(), 0, (long)MaxIdle.TotalMilliseconds))
                    : MaxIdle;
                if (wait <= TimeSpan.Zero) continue;

                using var sleep = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                await Task.WhenAny(wake, Task.Delay(wait, time, sleep.Token));
                await sleep.CancelAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>
    /// Delivers every reminder that is due and returns when the next one is (Unix milliseconds), or null when no
    /// reminder is pending.
    /// </summary>
    public async Task<long?> RunOnceAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var seen = new HashSet<Guid>();
            while (await DeliverBatchAsync(seen, ct))
            {
            }

            // Retries for reminders that are no longer due (changed, cleared or deleted meanwhile) are dropped.
            var now = time.NowMs();
            foreach (var id in _pending.Where(p => p.Value.NextAttemptAt <= now && !seen.Contains(p.Key)).Select(p => p.Key).ToList())
            {
                _pending.Remove(id);
            }

            return await NextDueAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Handles one batch of due reminders; returns true when there may be more.</summary>
    private async Task<bool> DeliverBatchAsync(HashSet<Guid> seen, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = time.NowMs();
        var excluded = _pending.Where(p => p.Value.NextAttemptAt > now).Select(p => p.Key).Concat(seen).ToList();

        var due = await db.Notes.AsNoTracking()
            .Where(n => n.RemindAt != null && n.ReminderSentAt == null && n.RemindAt <= now && !excluded.Contains(n.Id))
            .Where(n => !_honeyTraps || !db.Users.Any(u => u.Id == n.UserId && u.BlockedAt != null))
            .OrderBy(n => n.RemindAt)
            .Take(BatchSize)
            .Select(n => new DueNote(n.Id, n.UserId, n.RemindAt!.Value, n.Title, n.Content.Substring(0, 2000), n.TrashedAt, n.IsDeleted))
            .ToListAsync(ct);
        if (due.Count == 0) return false;

        var userIds = due.Select(n => n.UserId).Distinct().ToList();
        var subscriptions = (await db.PushSubscriptions.AsNoTracking().Where(s => userIds.Contains(s.UserId)).ToListAsync(ct))
            .ToLookup(s => s.UserId);
        var privateUsers = (await db.Users.Where(u => userIds.Contains(u.Id) && u.AppLockEnabled).Select(u => u.Id).ToListAsync(ct))
            .ToHashSet();
        var staleCutoff = now - (long)StaleAfter.TotalMilliseconds;

        foreach (var note in due)
        {
            seen.Add(note.Id);
            var devices = subscriptions[note.UserId].ToList();
            if (note.IsDeleted || note.TrashedAt is not null || note.RemindAt < staleCutoff || devices.Count == 0)
            {
                _pending.Remove(note.Id);
                await MarkHandledAsync(db, note, now, ct);
                continue;
            }

            if (!_pending.TryGetValue(note.Id, out var pending) || pending.RemindAt != note.RemindAt)
            {
                pending = new PendingDelivery(note.RemindAt);
                _pending[note.Id] = pending;
            }

            var message = BuildMessage(note, privateUsers.Contains(note.UserId), now);
            var targets = devices.Where(d => !pending.Done.Contains(d.Id)).ToList();
            var results = await Task.WhenAll(targets.Select(d => push.SendAsync(d, message, ct)));
            for (var i = 0; i < targets.Count; i++)
            {
                var result = results[i];
                await PushSubscriptionRecorder.RecordAsync(db, targets[i].Id, result, now, ct);
                if (result.Outcome != PushOutcome.Failed) pending.Done.Add(targets[i].Id);
                if (result.Outcome is PushOutcome.Rejected or PushOutcome.Failed)
                {
                    logger.LogWarning("Reminder push to {Device} was not delivered ({Outcome}, {Status}): {Error}",
                        targets[i].Name, result.Outcome, result.StatusCode, result.Error);
                }
            }

            if (devices.All(d => pending.Done.Contains(d.Id)))
            {
                _pending.Remove(note.Id);
                await MarkHandledAsync(db, note, now, ct);
            }
            else
            {
                var delay = RetryDelays[Math.Min(pending.Attempts, RetryDelays.Length - 1)];
                pending.Attempts++;
                pending.NextAttemptAt = now + (long)delay.TotalMilliseconds;
            }
        }
        return due.Count == BatchSize;
    }

    private PushMessage BuildMessage(DueNote note, bool isPrivate, long now)
    {
        var payload = isPrivate
            ? new PushPayload { UserId = note.UserId, NoteId = note.Id, RemindAt = note.RemindAt, Private = true }
            : new PushPayload
            {
                UserId = note.UserId,
                NoteId = note.Id,
                RemindAt = note.RemindAt,
                Title = Truncate(note.Title is { Length: > 0 } title ? title : NoteRules.DeriveTitle(note.Content), 120),
                Body = QuickEndpoints.Snippet(note.Content, SnippetLength),
            };

        // The push service holds the message for an offline device until the reminder goes stale.
        var late = TimeSpan.FromMilliseconds(Math.Max(0, now - note.RemindAt));
        var ttl = StaleAfter - late < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : StaleAfter - late;
        // One topic per note: a newer reminder for the note replaces one the device hasn't received yet.
        return new PushMessage(payload.ToBytes(), ttl, Topic: note.Id.ToString("N"));
    }

    private static string Truncate(string value, int length) => value.Length > length ? value[..length].TrimEnd() + "…" : value;

    /// <summary>Marks the reminder handled, unless it was changed meanwhile (then the new time is still pending).</summary>
    private static Task<int> MarkHandledAsync(AppDbContext db, DueNote note, long now, CancellationToken ct) =>
        db.Notes
            .Where(n => n.Id == note.Id && n.RemindAt == note.RemindAt && n.ReminderSentAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReminderSentAt, now), ct);

    private async Task<long?> NextDueAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var waiting = _pending.Keys.ToList();
        var next = await db.Notes
            .Where(n => n.RemindAt != null && n.ReminderSentAt == null && !waiting.Contains(n.Id))
            .Where(n => !_honeyTraps || !db.Users.Any(u => u.Id == n.UserId && u.BlockedAt != null))
            .MinAsync(n => n.RemindAt, ct);
        foreach (var pending in _pending.Values)
        {
            if (next is null || pending.NextAttemptAt < next) next = pending.NextAttemptAt;
        }
        return next;
    }
}
