using Microsoft.EntityFrameworkCore;
using SyncedNotes.Data;

namespace SyncedNotes.WebPush;

/// <summary>Records the outcome of a push on its subscription, and removes subscriptions that no longer work.</summary>
public static class PushSubscriptionRecorder
{
    /// <summary>Consecutive refused deliveries after which a subscription is removed.</summary>
    public const int MaxFailures = 5;

    public static async Task RecordAsync(AppDbContext db, Guid subscriptionId, PushResult result, long now, CancellationToken ct)
    {
        var subscriptions = db.PushSubscriptions.Where(s => s.Id == subscriptionId);
        switch (result.Outcome)
        {
            case PushOutcome.Delivered:
                await subscriptions.ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.LastSuccessAt, now)
                    .SetProperty(p => p.FailureCount, 0), ct);
                break;
            case PushOutcome.Gone:
                // The browser unsubscribed, or the push service expired the subscription: it will never work again.
                await subscriptions.ExecuteDeleteAsync(ct);
                break;
            case PushOutcome.Rejected:
                await subscriptions.ExecuteUpdateAsync(s => s.SetProperty(p => p.FailureCount, p => p.FailureCount + 1), ct);
                await subscriptions.Where(p => p.FailureCount >= MaxFailures).ExecuteDeleteAsync(ct);
                break;
            case PushOutcome.Failed:
                // Usually temporary (offline push service, rate limit): counted, but never a reason to remove it.
                await subscriptions.ExecuteUpdateAsync(s => s.SetProperty(p => p.FailureCount, p => p.FailureCount + 1), ct);
                break;
        }
    }
}
