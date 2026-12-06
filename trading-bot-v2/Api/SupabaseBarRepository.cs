using System.Net.Http.Json;
using System.Text.Json;

/// <summary>Accesses the existing five_minute_bars table through Supabase's server-side Data API.</summary>
public sealed class SupabaseBarRepository(HttpClient client, IConfiguration configuration) : IBarRepository
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FiveMinuteBar>> ReadAsync(string symbol, string feed, DateTimeOffset? from,
        DateTimeOffset? to, int limit, CancellationToken cancellationToken)
    {
        if (!TickerCatalog.Stocks.Contains(symbol) || feed is not ("sip" or "iex") || limit is < 1 or > 1000)
            throw new ArgumentException("Invalid history query.");
        string path = $"five_minute_bars?symbol=eq.{Uri.EscapeDataString(symbol)}&feed=eq.{feed}&order=timestamp.desc&limit={limit}"
            + "&select=feed,symbol,timestamp,open,high,low,close,volume,trade_count,vwap";
        if (from.HasValue) path += "&timestamp=gte." + Uri.EscapeDataString(from.Value.ToUniversalTime().ToString("O"));
        if (to.HasValue) path += "&timestamp=lt." + Uri.EscapeDataString(to.Value.ToUniversalTime().ToString("O"));
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        return await response.Content.ReadFromJsonAsync<FiveMinuteBar[]>(Json, cancellationToken)
            ?? throw new InvalidOperationException("Storage returned an invalid response.");
    }

    /// <inheritdoc />
    public async Task SaveAsync(IReadOnlyCollection<FiveMinuteBar> bars, CancellationToken cancellationToken)
    {
        if (bars.Count == 0) return;
        if (bars.Any(bar => bar.Timestamp.UtcTicks % (5 * TimeSpan.TicksPerMinute) != 0
            || bar.Feed is not ("sip" or "iex") || !TickerCatalog.Stocks.Contains(bar.Symbol)))
            throw new ArgumentException("Only aligned five-minute production bars may be stored.", nameof(bars));
        var rows = bars.GroupBy(bar => (bar.Feed, bar.Symbol, bar.Timestamp)).Select(group => group.Last()).ToArray();
        using var response = await SendAsync(HttpMethod.Post, "five_minute_bars?on_conflict=feed,symbol,timestamp", rows, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken token)
    {
        if (!Uri.TryCreate(configuration["Supabase:Url"], UriKind.Absolute, out var project)
            || project.Scheme != "https" || project.UserInfo.Length > 0 || project.AbsolutePath != "/"
            || project.Query.Length > 0 || project.Fragment.Length > 0
            || string.IsNullOrWhiteSpace(configuration["Supabase:SecretKey"]))
            throw new InvalidOperationException("Supabase is not configured.");
        using var request = new HttpRequestMessage(method, new Uri(project, "/rest/v1/" + path));
        request.Headers.Add("apikey", configuration["Supabase:SecretKey"]);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
            request.Headers.Add("Prefer", "resolution=merge-duplicates,return=minimal");
        }
        var response = await client.SendAsync(request, token);
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        throw new HttpRequestException("Storage request failed.");
    }
}
