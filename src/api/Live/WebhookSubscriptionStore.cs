using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>A persisted public receiver. Optional secrets are never exposed by public read endpoints.</summary>
public sealed record WebhookSubscription(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("slot")] int Slot,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("secret")] string? Secret,
    [property: JsonPropertyName("symbols")] string[] Symbols,
    [property: JsonPropertyName("deletion_token_hash")] string DeletionTokenHash)
{
    /// <summary>Creates delivery settings for a public receiver.</summary>
    public WebhookTarget ToTarget() => new() { Name = Name, Url = Url, Secret = Secret ?? "", Symbols = Symbols, PublicOnly = true };
}

/// <summary>Stores public subscriptions independently of process lifetime.</summary>
public interface IWebhookSubscriptionStore
{
    /// <summary>Reads all subscriptions, capped by the database at 100 slots.</summary>
    Task<WebhookSubscription[]> ReadAsync(CancellationToken token);
    /// <summary>Inserts without replacing an existing destination or slot; false means conflict.</summary>
    Task<bool> InsertAsync(WebhookSubscription subscription, CancellationToken token);
    /// <summary>Deletes only when both the ID and hashed deletion token match.</summary>
    Task<bool> DeleteAsync(Guid id, string tokenHash, CancellationToken token);
}

/// <summary>Uses the backend-only Supabase Data API for subscription persistence.</summary>
public sealed class SupabaseWebhookSubscriptionStore(HttpClient client, IConfiguration configuration) : IWebhookSubscriptionStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task<WebhookSubscription[]> ReadAsync(CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get,
            "webhook_subscriptions?select=id,slot,name,url,secret,symbols,deletion_token_hash&order=slot&limit=100", null, token);
        return await response.Content.ReadFromJsonAsync<WebhookSubscription[]>(Json, token)
            ?? throw new InvalidOperationException("Invalid subscription storage response.");
    }

    /// <inheritdoc />
    public async Task<bool> InsertAsync(WebhookSubscription subscription, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Post, "webhook_subscriptions", subscription, token);
        return response.StatusCode != HttpStatusCode.Conflict;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid id, string tokenHash, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Delete,
            $"webhook_subscriptions?id=eq.{id:D}&deletion_token_hash=eq.{Uri.EscapeDataString(tokenHash)}&select=id", null, token);
        var rows = await response.Content.ReadFromJsonAsync<JsonElement[]>(Json, token);
        return rows is { Length: 1 };
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken token)
    {
        if (!Uri.TryCreate(configuration["Supabase:Url"], UriKind.Absolute, out var project)
            || project.Scheme != "https" || project.AbsolutePath != "/" || project.UserInfo.Length > 0
            || project.Query.Length > 0 || project.Fragment.Length > 0
            || string.IsNullOrWhiteSpace(configuration["Supabase:SecretKey"]))
            throw new InvalidOperationException("Subscription storage is not configured.");
        using var request = new HttpRequestMessage(method, new Uri(project, "/rest/v1/" + path));
        request.Headers.Add("apikey", configuration["Supabase:SecretKey"]);
        request.Headers.Add("Prefer", method == HttpMethod.Delete ? "return=representation" : "return=minimal");
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        var response = await client.SendAsync(request, token);
        if (response.IsSuccessStatusCode || (method == HttpMethod.Post && response.StatusCode == HttpStatusCode.Conflict)) return response;
        response.Dispose();
        throw new HttpRequestException("Subscription storage request failed.");
    }
}
