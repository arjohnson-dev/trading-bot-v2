using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>Public registration input; the receiver preconfigures the supplied signing secret.</summary>
public sealed record WebhookRegistration(string? Url, string? Secret, string? Name = null, string[]? Symbols = null);

/// <summary>Verified registration response. Save the deletion token; it is only returned once.</summary>
public sealed record WebhookRegistrationResult(Guid Id, string DeletionToken);

/// <summary>A public-safe rejection of a subscription operation.</summary>
public sealed class WebhookRegistrationException(int statusCode, string message) : Exception(message)
{
    /// <summary>Gets the HTTP status for this rejection.</summary>
    public int StatusCode { get; } = statusCode;
}

/// <summary>Verifies callback consent and maintains a bounded cache of persistent subscriptions.</summary>
public sealed class WebhookSubscriptions(IWebhookSubscriptionStore store, IHttpClientFactory clients,
    ILogger<WebhookSubscriptions> logger) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private WebhookSubscription[] cached = [];
    private DateTimeOffset refreshAt;

    /// <summary>Gets whether the most recent subscription storage read succeeded.</summary>
    public bool StorageAvailable { get; private set; }

    /// <summary>Loads registered receivers, refreshing at most every 15 seconds and failing closed on outages.</summary>
    public async Task<WebhookTarget[]> GetTargetsAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (DateTimeOffset.UtcNow >= refreshAt)
            {
                try { cached = await store.ReadAsync(token); StorageAvailable = true; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or OperationCanceledException)
                {
                    cached = [];
                    StorageAvailable = false;
                    logger.LogWarning("Webhook subscription storage is unavailable ({ErrorType}).", error.GetType().Name);
                }
                refreshAt = DateTimeOffset.UtcNow.AddSeconds(15);
            }
            return cached.Select(subscription => subscription.ToTarget()).ToArray();
        }
        finally { gate.Release(); }
    }

    /// <summary>Registers only after a signed callback challenge has been echoed by the receiver.</summary>
    public async Task<WebhookRegistrationResult> RegisterAsync(WebhookRegistration input, CancellationToken token)
    {
        if (!PublicWebhookDestination.TryParse(input.Url, out var uri) || input.Secret is null || input.Secret.Length is < 32 or > 256
            || input.Secret.Any(character => character is < '!' or > '~')
            || input.Name?.Length > 100 || input.Name?.Any(char.IsControl) == true || input.Symbols?.Length > TickerCatalog.All.Count)
            throw new WebhookRegistrationException(400, "Use a public HTTPS URL on port 443 without query/credentials, a 32–256 character printable ASCII secret without spaces, and a name of at most 100 characters.");
        string[] symbols = (input.Symbols ?? []).Select(symbol => symbol?.Trim().ToUpperInvariant() ?? "").Distinct().ToArray();
        if (symbols.Any(symbol => !TickerCatalog.All.Contains(symbol)))
            throw new WebhookRegistrationException(400, "Unknown symbol in subscription filter.");

        // A known URL can never be overwritten by an anonymous registration.
        var current = await store.ReadAsync(token);
        EnsureRoom(current, uri!.AbsoluteUri);
        await VerifyAsync(uri, input.Secret, token);

        await gate.WaitAsync(token);
        try
        {
            current = await store.ReadAsync(token);
            EnsureRoom(current, uri.AbsoluteUri);
            int slot = Enumerable.Range(0, 100).First(candidate => current.All(row => row.Slot != candidate));
            string deletionToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var subscription = new WebhookSubscription(Guid.NewGuid(), slot,
                string.IsNullOrWhiteSpace(input.Name) ? "subscriber" : input.Name.Trim(), uri.AbsoluteUri,
                input.Secret, symbols, HashToken(deletionToken));
            if (!await store.InsertAsync(subscription, token))
                throw new WebhookRegistrationException(409, "Destination or subscription slot already exists; retry if another registration was in progress.");
            cached = [.. current, subscription];
            StorageAvailable = true;
            refreshAt = DateTimeOffset.UtcNow.AddSeconds(15);
            return new(subscription.Id, deletionToken);
        }
        finally { gate.Release(); }
    }

    /// <summary>Removes a subscription using its one-time-issued deletion token, without a user account.</summary>
    public async Task<bool> DeleteAsync(Guid id, string? deletionToken, CancellationToken token)
    {
        if (deletionToken is null || deletionToken.Length != 64 || deletionToken.Any(character => !Uri.IsHexDigit(character))) return false;
        await gate.WaitAsync(token);
        try
        {
            bool removed = await store.DeleteAsync(id, HashToken(deletionToken), token);
            if (removed) { cached = cached.Where(row => row.Id != id).ToArray(); refreshAt = DateTimeOffset.MinValue; }
            return removed;
        }
        finally { gate.Release(); }
    }

    private static void EnsureRoom(WebhookSubscription[] rows, string url)
    {
        if (rows.Any(row => row.Url == url)) throw new WebhookRegistrationException(409, "This callback URL is already registered.");
        if (rows.Length >= 100) throw new WebhookRegistrationException(409, "Subscription capacity has been reached.");
    }

    private async Task VerifyAsync(Uri uri, string secret, CancellationToken token)
    {
        string challenge = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        string id = Guid.NewGuid().ToString("N");
        string body = JsonSerializer.Serialize(new { id, type = "webhook.verification", challenge, sentAt = DateTimeOffset.UtcNow });
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var client = clients.CreateClient("public-webhooks");
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Ticker-Event-Id", id);
            request.Headers.Add("X-Ticker-Timestamp", timestamp);
            request.Headers.Add("X-Ticker-Signature", "sha256=" + WebhookSignature.Compute(secret, timestamp, body));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentLength is not > 128)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                byte[] buffer = new byte[129];
                int read = 0, count;
                while (read < buffer.Length && (count = await stream.ReadAsync(buffer.AsMemory(read), timeout.Token)) != 0) read += count;
                if (Encoding.UTF8.GetString(buffer, 0, read) == challenge) return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException) { }
        throw new WebhookRegistrationException(400, "Callback verification failed. Verify the signature and return the challenge as plain text within five seconds.");
    }

    private static string HashToken(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <inheritdoc />
    public void Dispose() => gate.Dispose();
}
