using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SyncedNotes.Data;
using SyncedNotes.Infrastructure;

namespace SyncedNotes.HoneyTraps;

/// <summary>
/// Keeps a Cloudflare Zero Trust list (type IP) in step with the blocked addresses. An Access policy that excludes or
/// blocks the list then stops those visitors at Cloudflare. Each address records whether it's in the list, so whatever
/// couldn't be sent is simply picked up by the next run. Entries that weren't added by a honey trap are left alone.
/// </summary>
public sealed class CloudflareSync(
    IServiceScopeFactory scopes,
    IHttpClientFactory httpClients,
    IOptions<HoneyTrapOptions> options,
    TimeProvider time,
    ILogger<CloudflareSync> logger)
{
    public const string HttpClientName = "CloudflareZeroTrust";

    /// <summary>Starts the description of every entry this app adds, which is how it recognises them later.</summary>
    public const string Marker = "SyncedNotes honey trap";

    private const int PageSize = 1000;

    private readonly SemaphoreSlim _gate = new(1, 1);

    private sealed record ListItem(string Value, string? Description);

    /// <summary>Adds new blocks to the list and removes ended ones. Returns null, or what went wrong.</summary>
    public async Task<string?> RunAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = time.NowMs();

            string? error = null;
            if (options.Value.Cloudflare.IsActive)
            {
                var add = await db.BlockedAddresses.AsNoTracking()
                    .Where(b => b.CloudflareAddedAt == null && (b.ExpiresAt == null || b.ExpiresAt > now))
                    .OrderBy(b => b.BlockedAt)
                    .ToListAsync(ct);
                var remove = await db.BlockedAddresses.AsNoTracking()
                    .Where(b => b.CloudflareAddedAt != null && b.ExpiresAt <= now)
                    .Select(b => b.Address)
                    .ToListAsync(ct);
                if (add.Count > 0 || remove.Count > 0) error = await UpdateListAsync(add, remove, ct);
                if (error is null)
                {
                    var added = add.Select(b => b.Address).ToList();
                    await db.BlockedAddresses.Where(b => added.Contains(b.Address))
                        .ExecuteUpdateAsync(s => s.SetProperty(b => b.CloudflareAddedAt, now), ct);
                    // An address that was blocked again just now keeps its row, and goes back in the list next time.
                    await db.BlockedAddresses.Where(b => remove.Contains(b.Address))
                        .ExecuteUpdateAsync(s => s.SetProperty(b => b.CloudflareAddedAt, (long?)null), ct);
                }
                else
                {
                    logger.LogWarning("The Cloudflare Zero Trust list couldn't be updated: {Error}", error);
                }
            }

            // Ended blocks that are (no longer) in the Cloudflare list have nothing left to do.
            await db.BlockedAddresses.Where(b => b.ExpiresAt <= now && b.CloudflareAddedAt == null).ExecuteDeleteAsync(ct);
            return error;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> UpdateListAsync(List<BlockedAddress> add, List<string> remove, CancellationToken ct)
    {
        try
        {
            // Lists can't have duplicates, and an earlier update may have gone through without us hearing back, so
            // look at what's in the list first. Cloudflare may write an address differently, so compare as networks.
            var items = (await GetItemsAsync(ct)).ToLookup(i => ToNetwork(i.Value), StringComparer.OrdinalIgnoreCase);

            var append = add.Where(b => !items.Contains(ToNetwork(b.Address)))
                .Select(b => new
                {
                    value = ToNetwork(b.Address),
                    description = string.Create(CultureInfo.InvariantCulture,
                        $"{Marker}: {b.Reason}, {DateTimeOffset.FromUnixTimeMilliseconds(b.BlockedAt):yyyy-MM-dd}"),
                })
                .ToArray();
            var delete = remove.SelectMany(address => items[ToNetwork(address)])
                .Where(i => i.Description?.StartsWith(Marker, StringComparison.Ordinal) == true)
                .Select(i => i.Value)
                .ToArray();
            if (append.Length > 0 || delete.Length > 0)
            {
                using var _ = await SendAsync(HttpMethod.Patch, "", new { append, remove = delete }, ct);
            }
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return ex.Message;
        }
    }

    private async Task<List<ListItem>> GetItemsAsync(CancellationToken ct)
    {
        var items = new List<ListItem>();
        for (var page = 1; ; page++)
        {
            using var response = await SendAsync(HttpMethod.Get, $"/items?page={page}&per_page={PageSize}", null, ct);
            var before = items.Count;
            if (response.RootElement.TryGetProperty("result", out var result)) Collect(result, items);
            if (items.Count - before < PageSize) return items;
        }
    }

    private static void Collect(JsonElement element, List<ListItem> items)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray()) Collect(child, items);
        }
        else if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("value", out var value) && value.GetString() is { } text)
        {
            items.Add(new ListItem(text, element.TryGetProperty("description", out var description) ? description.GetString() : null));
        }
    }

    /// <summary>Calls the list's API. Throws <see cref="HttpRequestException"/> with Cloudflare's own explanation if it fails.</summary>
    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var cloudflare = options.Value.Cloudflare;
        var url = $"accounts/{Uri.EscapeDataString(cloudflare.AccountId.Trim())}/gateway/lists/{Uri.EscapeDataString(cloudflare.ListId.Trim())}{path}";
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cloudflare.ApiToken.Trim());
        if (body is not null) request.Content = JsonContent.Create(body);

        using var response = await httpClients.CreateClient(HttpClientName).SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonDocument? json = null;
        try
        {
            json = JsonDocument.Parse(text);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            // An error page instead of an API response; the status code says enough.
        }

        if (response.IsSuccessStatusCode && json!.RootElement.ValueKind == JsonValueKind.Object &&
            (!json.RootElement.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.False))
        {
            return json;
        }

        var reasons = new List<string>();
        if (json?.RootElement.ValueKind == JsonValueKind.Object &&
            json.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
        {
            reasons.AddRange(errors.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m) ? m.ToString() : "")
                .Where(m => m.Length > 0));
        }
        json?.Dispose();
        throw new HttpRequestException(
            $"Cloudflare answered {(int)response.StatusCode}{(reasons.Count > 0 ? $": {string.Join(" ", reasons)}" : ".")}");
    }

    private static string ToNetwork(string value) =>
        AddressRules.TryParseNetwork(value, out var network) ? network.ToString() : value;
}
