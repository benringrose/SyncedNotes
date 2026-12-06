using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using SyncedNotes.Data;

namespace SyncedNotes.WebPush;

public enum PushOutcome
{
    /// <summary>The push service accepted the message.</summary>
    Delivered,
    /// <summary>The subscription has expired or was cancelled (404 or 410): it should be removed.</summary>
    Gone,
    /// <summary>The push service refused the message and retrying won't help (for example a VAPID key mismatch).</summary>
    Rejected,
    /// <summary>A network error, timeout, rate limit or server error: worth retrying later.</summary>
    Failed,
}

public sealed record PushResult(PushOutcome Outcome, int? StatusCode = null, string? Error = null);

public sealed record PushMessage(byte[] Payload, TimeSpan TimeToLive, string? Topic = null, string Urgency = "high");

/// <summary>Sends encrypted, VAPID-signed messages to browsers' push services (RFC 8030, 8291 and 8292).</summary>
public sealed class WebPushClient(
    IHttpClientFactory httpClients,
    VapidKeyStore vapid,
    IOptions<WebPushOptions> options,
    TimeProvider time,
    ILogger<WebPushClient> logger)
{
    public const string HttpClientName = "WebPush";

    /// <summary>How long the VAPID token is valid; push services accept at most 24 hours.</summary>
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(12);

    public async Task<PushResult> SendAsync(PushSubscription subscription, PushMessage message, CancellationToken ct = default)
    {
        if (!PushEndpointRules.IsAllowed(subscription.Endpoint, options.Value.AllowedHosts, out var error))
        {
            return new PushResult(PushOutcome.Rejected, Error: error);
        }
        if (!WebPushCrypto.TryDecode(subscription.P256dh, out var p256dh) || !WebPushCrypto.TryDecode(subscription.Auth, out var auth))
        {
            return new PushResult(PushOutcome.Rejected, Error: "The subscription's keys are invalid.");
        }

        byte[] body;
        try
        {
            body = WebPushCrypto.Encrypt(message.Payload, p256dh, auth);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            return new PushResult(PushOutcome.Rejected, Error: ex.Message);
        }

        var keys = await vapid.GetAsync(ct);
        var endpoint = new Uri(subscription.Endpoint);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentEncoding.Add("aes128gcm");
        request.Headers.TryAddWithoutValidation("TTL", ((long)message.TimeToLive.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("Urgency", message.Urgency);
        if (message.Topic is { Length: > 0 } topic) request.Headers.TryAddWithoutValidation("Topic", topic);
        var authorization = keys.CreateAuthorization(
            endpoint.GetLeftPart(UriPartial.Authority), time.GetUtcNow() + TokenLifetime, SubjectFor(subscription));
        request.Headers.TryAddWithoutValidation("Authorization", authorization);

        try
        {
            using var response = await httpClients.CreateClient(HttpClientName).SendAsync(request, ct);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode) return new PushResult(PushOutcome.Delivered, status);

            var reason = await ReadReasonAsync(response, ct);
            return response.StatusCode switch
            {
                HttpStatusCode.NotFound or HttpStatusCode.Gone => new PushResult(PushOutcome.Gone, status, reason),
                HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout => new PushResult(PushOutcome.Failed, status, reason),
                _ when status >= 500 => new PushResult(PushOutcome.Failed, status, reason),
                _ => new PushResult(PushOutcome.Rejected, status, reason),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Push to {Host} failed: {Error}", endpoint.Host, ex.Message);
            return new PushResult(PushOutcome.Failed, Error: ex.Message);
        }
    }

    /// <summary>The VAPID contact: configured, or else the app's own address when it is served over HTTPS.</summary>
    private string? SubjectFor(PushSubscription subscription)
    {
        if (options.Value.Subject is { Length: > 0 } subject) return subject;
        return subscription.Origin is { } origin && origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? origin : null;
    }

    private static async Task<string?> ReadReasonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            text = text.Trim();
            return text.Length == 0 ? response.ReasonPhrase : text.Length > 300 ? text[..300] : text;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return response.ReasonPhrase;
        }
    }
}
