using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>Signs webhook payloads over their exact UTF-8 bytes.</summary>
public static class WebhookSignature
{
    /// <summary>Computes lowercase hexadecimal HMAC-SHA256 over timestamp, a dot, and raw JSON bytes.</summary>
    /// <param name="secret">Receiver-specific signing secret.</param>
    /// <param name="timestamp">Unix timestamp in seconds as sent in the delivery header.</param>
    /// <param name="body">Exact JSON string.</param>
    /// <returns>The hexadecimal signature without its sha256= prefix.</returns>
    public static string Compute(string secret, string timestamp, string body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp + "." + body)));
}

/// <summary>Delivers coalesced latest prices to configured receivers, independently of stream ingestion.</summary>
public sealed class WebhookService(IOptions<LiveOptions> options, LiveState state,
    IHttpClientFactory clients, ILogger<WebhookService> logger, WebhookSubscriptions subscriptions) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled && !options.Value.TestEnabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var targets = options.Value.Targets.Concat(await subscriptions.GetTargetsAsync(stoppingToken)).ToArray();
                var updates = state.Drain();
                if (updates.Length == 0) continue;
                await Task.WhenAll(targets.Select(target => DeliverAsync(target, updates, stoppingToken)));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>Delivers one batch with a stable event ID and bounded retries.</summary>
    /// <param name="target">Trusted destination and signing settings.</param>
    /// <param name="prices">Changed prices.</param>
    /// <param name="token">Shutdown cancellation.</param>
    /// <returns>A task that completes after success or exhausted attempts.</returns>
    public async Task DeliverAsync(WebhookTarget target, LivePrice[] prices, CancellationToken token)
    {
        var filtered = prices.Where(price => target.Symbols.Length == 0
            ? price.Symbol != TickerCatalog.TestSymbol || options.Value.Feed == "test"
            : target.Symbols.Contains(price.Symbol)).ToArray();
        if (filtered.Length == 0) return;
        string id = Guid.NewGuid().ToString("N");
        string body = JsonSerializer.Serialize(new { id, type = "ticker.updated", sentAt = DateTimeOffset.UtcNow, data = filtered }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (target.PublicOnly && !PublicWebhookDestination.TryParse(target.Url, out _)) return;
        using var client = clients.CreateClient(target.PublicOnly ? "public-webhooks" : "webhooks");
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(HttpMethod.Post, target.Url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Ticker-Event-Id", id);
            request.Headers.Add("X-Ticker-Timestamp", timestamp);
            if (target.Secret.Length > 0)
                request.Headers.Add("X-Ticker-Signature", "sha256=" + WebhookSignature.Compute(target.Secret, timestamp, body));
            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.IsSuccessStatusCode) return;
                if ((int)response.StatusCode < 500 && (int)response.StatusCode != 429) break;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
            if (attempt < 2) await Task.Delay(TimeSpan.FromSeconds(attempt + 1), token);
        }
        logger.LogWarning("Webhook {Receiver} delivery {EventId} failed after bounded attempts.", target.Name, id);
    }
}
