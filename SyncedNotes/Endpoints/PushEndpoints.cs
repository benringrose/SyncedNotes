using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncedNotes.Data;
using SyncedNotes.Infrastructure;
using SyncedNotes.Reminders;
using SyncedNotes.WebPush;

namespace SyncedNotes.Endpoints;

/// <summary>The keys of a browser's PushSubscription, as <c>PushSubscription.toJSON()</c> returns them.</summary>
public sealed record PushSubscriptionKeys(string? P256dh, string? Auth);

public sealed record PushSubscriptionRequest(string? Endpoint, PushSubscriptionKeys? Keys, string? Name);

public sealed record PushTestRequest(Guid? SubscriptionId);

/// <summary>Devices that receive reminder notifications (Web Push subscriptions).</summary>
public static class PushEndpoints
{
    public static void MapPushEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/push")
            .RequireAuthorization()
            .AddEndpointFilter<AntiCsrfHeaderFilter>()
            .AddEndpointFilter<RequireActiveSessionFilter>()
            .WithTags("Push");

        group.MapGet("", GetAsync);
        group.MapPost("/subscriptions", SubscribeAsync).RequireRateLimiting(RateLimits.Push);
        group.MapDelete("/subscriptions/{id:guid}", async (Guid id, ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
        {
            var userId = principal.GetUserId();
            var removed = await db.PushSubscriptions.Where(s => s.Id == id && s.UserId == userId).ExecuteDeleteAsync(ct);
            return removed > 0 ? Results.NoContent() : ApiProblems.NotFound();
        });
        group.MapPost("/test", TestAsync).RequireRateLimiting(RateLimits.Push);
    }

    private static object Describe(PushSubscription s) => new
    {
        s.Id,
        s.Name,
        // The endpoint itself is a secret (anyone holding it and the keys could message the device).
        host = Uri.TryCreate(s.Endpoint, UriKind.Absolute, out var uri) ? uri.Host : "",
        s.CreatedAt,
        s.LastSuccessAt,
        s.FailureCount,
    };

    private static async Task<IResult> GetAsync(
        ClaimsPrincipal principal, AppDbContext db, IOptions<WebPushOptions> options, VapidKeyStore vapid, CancellationToken ct)
    {
        var userId = principal.GetUserId();
        var enabled = options.Value.Enabled;
        var subscriptions = await db.PushSubscriptions.AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(ct);
        return Results.Ok(new
        {
            enabled,
            publicKey = enabled ? (await vapid.GetAsync(ct)).PublicKeyBase64Url : null,
            subscriptions = subscriptions.Select(Describe),
        });
    }

    /// <summary>
    /// Registers this browser for notifications, or refreshes its registration. Browsers call this on every start, so
    /// it is idempotent: the endpoint identifies the subscription. A subscription another account registered moves to
    /// this one (the same browser signed in with a different account), because only that browser knows the endpoint.
    /// </summary>
    private static async Task<IResult> SubscribeAsync(
        PushSubscriptionRequest request,
        ClaimsPrincipal principal,
        HttpRequest http,
        AppDbContext db,
        IOptions<WebPushOptions> options,
        TimeProvider time,
        CancellationToken ct)
    {
        if (!options.Value.Enabled) return Disabled();
        if (!PushEndpointRules.IsAllowed(request.Endpoint, options.Value.AllowedHosts, out var error))
        {
            return ApiProblems.BadRequest("This push service isn't supported.", error);
        }
        if (!WebPushCrypto.AreValidSubscriptionKeys(request.Keys?.P256dh, request.Keys?.Auth))
        {
            return ApiProblems.BadRequest("The subscription's keys are missing or invalid.");
        }

        var userId = principal.GetUserId();
        var now = time.NowMs();
        var endpoint = request.Endpoint!.Trim();
        var name = request.Name?.Trim() is { Length: > 0 } n ? (n.Length > 100 ? n[..100] : n) : "Browser";

        var subscription = await db.PushSubscriptions.FirstOrDefaultAsync(s => s.Endpoint == endpoint, ct);
        if (subscription is null || subscription.UserId != userId)
        {
            if (subscription is null)
            {
                subscription = new PushSubscription { Id = Guid.NewGuid(), Endpoint = endpoint };
                db.PushSubscriptions.Add(subscription);
            }
            subscription.CreatedAt = now;
            subscription.LastSuccessAt = null;

            // Keep at most MaxSubscriptionsPerUser devices: the one that has gone longest without a notification goes.
            var existing = await db.PushSubscriptions.Where(s => s.UserId == userId)
                .OrderBy(s => s.LastSuccessAt ?? s.CreatedAt)
                .ToListAsync(ct);
            db.PushSubscriptions.RemoveRange(existing.Take(Math.Max(0, existing.Count - PushLimits.MaxSubscriptionsPerUser + 1)));
        }

        subscription.UserId = userId;
        subscription.P256dh = request.Keys!.P256dh!.Trim();
        subscription.Auth = request.Keys.Auth!.Trim();
        subscription.Name = name;
        subscription.Origin = http.BaseUrl();
        subscription.FailureCount = 0;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The same browser registered twice at once; the other request saved it.
            return ApiProblems.Conflict("This device is already being registered. Try again.");
        }
        return Results.Ok(Describe(subscription));
    }

    /// <summary>Sends a test notification to one device (normally the one asking) or to all of them.</summary>
    private static async Task<IResult> TestAsync(
        PushTestRequest? request,
        ClaimsPrincipal principal,
        AppDbContext db,
        WebPushClient push,
        IOptions<WebPushOptions> options,
        TimeProvider time,
        CancellationToken ct)
    {
        if (!options.Value.Enabled) return Disabled();
        var userId = principal.GetUserId();
        var query = db.PushSubscriptions.AsNoTracking().Where(s => s.UserId == userId);
        if (request?.SubscriptionId is { } id) query = query.Where(s => s.Id == id);
        var devices = await query.ToListAsync(ct);
        if (devices.Count == 0) return ApiProblems.NotFound("No device is set up for notifications.");

        var payload = new PushPayload
        {
            Type = "test",
            UserId = userId,
            Title = "Notifications are on",
            Body = "Reminders for your notes will appear like this.",
        };
        var message = new PushMessage(payload.ToBytes(), TimeSpan.FromMinutes(5));
        var now = time.NowMs();
        var results = await Task.WhenAll(devices.Select(d => push.SendAsync(d, message, ct)));
        for (var i = 0; i < devices.Count; i++)
        {
            await PushSubscriptionRecorder.RecordAsync(db, devices[i].Id, results[i], now, ct);
        }

        return Results.Ok(new
        {
            results = devices.Select((d, i) => new
            {
                d.Id,
                d.Name,
                outcome = results[i].Outcome.ToString().ToLowerInvariant(),
                status = results[i].StatusCode,
                error = results[i].Error,
            }),
        });
    }

    private static IResult Disabled() =>
        ApiProblems.Conflict("Notifications are turned off on this server.", "The server's administrator can turn them on with WebPush:Enabled.");
}
