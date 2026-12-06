using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>Public registration input. Only the callback URL is required; signing is optional.</summary>
public sealed record WebhookRegistration(string? Url, string? Secret = null, string? Name = null, string[]? Symbols = null);

/// <summary>Registration response. Save the deletion token; it is only returned once.</summary>
public sealed record WebhookRegistrationResult(Guid Id, string DeletionToken);

/// <summary>A public-safe rejection of a subscription operation.</summary>
public sealed class WebhookRegistrationException(int statusCode, string message) : Exception(message)
{
    /// <summary>Gets the HTTP status for this rejection.</summary>
    public int StatusCode { get; } = statusCode;
}

/// <summary>Maintains public, persistent subscriptions and a bounded delivery cache.</summary>
public sealed class WebhookSubscriptions(IWebhookSubscriptionStore store,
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

    /// <summary>Registers a public callback without a login, API key, or verification challenge.</summary>
    public async Task<WebhookRegistrationResult> RegisterAsync(WebhookRegistration input, CancellationToken token)
    {
        string? secret = string.IsNullOrEmpty(input.Secret) ? null : input.Secret;
        if (!PublicWebhookDestination.TryParse(input.Url, out var uri)
            || (secret is not null && (secret.Length is < 32 or > 256 || secret.Any(character => character is < '!' or > '~')))
            || input.Name?.Length > 100 || input.Name?.Any(char.IsControl) == true || input.Symbols?.Length > TickerCatalog.All.Count)
            throw new WebhookRegistrationException(400, "Use a public HTTPS URL on port 443 without query/credentials and a name of at most 100 characters. An optional signing secret must be 32–256 printable ASCII characters without spaces.");
        string[] symbols = (input.Symbols ?? []).Select(symbol => symbol?.Trim().ToUpperInvariant() ?? "").Distinct().ToArray();
        if (symbols.Any(symbol => !TickerCatalog.All.Contains(symbol)))
            throw new WebhookRegistrationException(400, "Unknown symbol in subscription filter.");

        // A known URL can never be overwritten by an anonymous registration.
        var current = await store.ReadAsync(token);
        EnsureRoom(current, uri!.AbsoluteUri);

        await gate.WaitAsync(token);
        try
        {
            current = await store.ReadAsync(token);
            EnsureRoom(current, uri.AbsoluteUri);
            int slot = Enumerable.Range(0, 100).First(candidate => current.All(row => row.Slot != candidate));
            string deletionToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var subscription = new WebhookSubscription(Guid.NewGuid(), slot,
                string.IsNullOrWhiteSpace(input.Name) ? "subscriber" : input.Name.Trim(), uri.AbsoluteUri,
                secret, symbols, HashToken(deletionToken));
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

    private static string HashToken(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <inheritdoc />
    public void Dispose() => gate.Dispose();
}
