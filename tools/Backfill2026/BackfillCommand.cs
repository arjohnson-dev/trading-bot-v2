using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

/// <summary>Recovers unfinished symbols in an existing 2026 import, with database checkpoints.</summary>
public static class BackfillCommand
{
    /// <summary>Resumes an existing backfill, verifies persisted counts, and skips completed symbols.</summary>
    /// <param name="configuration">Alpaca and Supabase credentials and optional Backfill:Feed.</param>
    /// <param name="cancellationToken">Cancels requests and delays without marking unfinished symbols complete.</param>
    /// <param name="transport">Optional HTTP transport for isolated integration testing.</param>
    /// <returns>A task that completes after all symbols have been imported or previously completed.</returns>
    public static async Task RunAsync(IConfiguration configuration, CancellationToken cancellationToken = default, HttpMessageHandler? transport = null)
    {
        string Required(string key) => !string.IsNullOrWhiteSpace(configuration[key])
            ? configuration[key]! : throw new InvalidOperationException($"Missing {key} configuration.");
        string feed = configuration["Backfill:Feed"] ?? "sip";
        if (feed is not ("sip" or "iex")) throw new InvalidOperationException("Backfill:Feed must be sip or iex.");
        if (!Uri.TryCreate(Required("Supabase:Url"), UriKind.Absolute, out var baseUri)
            || baseUri.Scheme != "https" || baseUri.UserInfo.Length > 0 || baseUri.Query.Length > 0 || baseUri.Fragment.Length > 0
            || baseUri.AbsolutePath != "/")
            throw new InvalidOperationException("Supabase:Url must be an HTTPS project URL without credentials or query parameters.");
        using var database = new HttpClient(transport ?? new HttpClientHandler(), disposeHandler: transport is null) { BaseAddress = new Uri(baseUri.GetLeftPart(UriPartial.Authority) + "/rest/v1/") };
        database.DefaultRequestHeaders.Add("apikey", Required("Supabase:SecretKey"));
        using var alpaca = new HttpClient(transport ?? new HttpClientHandler(), disposeHandler: transport is null) { BaseAddress = new Uri("https://data.alpaca.markets/") };
        alpaca.DefaultRequestHeaders.Add("APCA-API-KEY-ID", Required("Alpaca:Key"));
        alpaca.DefaultRequestHeaders.Add("APCA-API-SECRET-KEY", Required("Alpaca:Secret"));

        string id = "five-minute-bars-2026-" + feed;
        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        // Recovery only: never create another job or expand the completed import's window.
        using var job = await ReadAsync(database, $"backfill_jobs?id=eq.{id}&select=end_time,symbols", cancellationToken);
        if (job.RootElement.GetArrayLength() != 1) throw new InvalidOperationException("No existing 2026 backfill job found. Creating a new import is disabled.");
        var state = job.RootElement[0];
        DateTimeOffset cutoff = state.GetProperty("end_time").GetDateTimeOffset();
        if (cutoff <= start || cutoff > start.AddYears(1) || cutoff.UtcTicks % (5 * TimeSpan.TicksPerMinute) != 0)
            throw new InvalidOperationException("Stored backfill window must be within 2026 and aligned to five minutes.");
        string[] symbols = state.GetProperty("symbols").Deserialize<string[]>()!;
        if (symbols.Length == 0 || symbols.Distinct(StringComparer.Ordinal).Count() != symbols.Length
            || symbols.Any(symbol => symbol == TickerCatalog.TestSymbol || !TickerCatalog.Stocks.Contains(symbol)))
            throw new InvalidOperationException("Stored backfill watchlist does not match the stock catalog.");
        Console.WriteLine($"Backfill {id}: {symbols.Length} stocks, {start:O} to {cutoff:O} (exclusive). FAKEPACA excluded.");

        foreach (string symbol in symbols)
        {
            using var progress = await ReadAsync(database,
                $"backfill_progress?job_id=eq.{id}&symbol=eq.{symbol}&select=bar_count", cancellationToken);
            if (progress.RootElement.GetArrayLength() > 0)
            {
                Console.WriteLine($"{symbol}: already complete; skipped.");
                continue;
            }
            long total = 0;
            string? page = null;
            do
            {
                // Alpaca's end is inclusive; subtract one tick to implement our exclusive cutoff.
                string path = $"v2/stocks/bars?symbols={symbol}&timeframe=5Min&feed={feed}&adjustment=raw&sort=asc&limit=10000"
                    + $"&start={Uri.EscapeDataString(start.ToString("O"))}&end={Uri.EscapeDataString(cutoff.AddTicks(-1).ToString("O"))}"
                    + (page is null ? "" : "&page_token=" + Uri.EscapeDataString(page));
                await Task.Delay(350, cancellationToken);
                using var response = await ReadAsync(alpaca, path, cancellationToken);
                var rows = new List<Dictionary<string, object?>>();
                if (response.RootElement.TryGetProperty("bars", out var bars) && bars.ValueKind == JsonValueKind.Object
                    && bars.TryGetProperty(symbol, out var values))
                {
                    foreach (var bar in values.EnumerateArray())
                    {
                        DateTimeOffset timestamp = bar.GetProperty("t").GetDateTimeOffset().ToUniversalTime();
                        if (timestamp < start || timestamp >= cutoff || timestamp.Ticks % (5 * TimeSpan.TicksPerMinute) != 0)
                            throw new InvalidOperationException("Alpaca returned a bar outside the requested five-minute range.");
                        rows.Add(new Dictionary<string, object?>
                        {
                            ["feed"] = feed,
                            ["symbol"] = symbol,
                            ["timestamp"] = timestamp,
                            ["open"] = bar.GetProperty("o").GetDecimal(),
                            ["high"] = bar.GetProperty("h").GetDecimal(),
                            ["low"] = bar.GetProperty("l").GetDecimal(),
                            ["close"] = bar.GetProperty("c").GetDecimal(),
                            ["volume"] = bar.GetProperty("v").GetInt64(),
                            ["trade_count"] = bar.GetProperty("n").GetInt64(),
                            ["vwap"] = bar.TryGetProperty("vw", out var vwap) && vwap.ValueKind != JsonValueKind.Null ? vwap.GetDecimal() : null
                        });
                    }
                }
                // Smaller writes avoid oversized requests; replaying an interrupted symbol is safe.
                await Parallel.ForEachAsync(rows.Chunk(1000), new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4,
                    CancellationToken = cancellationToken
                }, async (batch, token) =>
                    await WriteAsync(database, "five_minute_bars?on_conflict=feed,symbol,timestamp", batch,
                        "resolution=merge-duplicates,return=minimal", token));
                total += rows.Count;
                Console.WriteLine($"{symbol}: {total:N0} bars saved so far.");
                string? next = response.RootElement.TryGetProperty("next_page_token", out var token) ? token.GetString() : null;
                if (next is not null && next == page) throw new InvalidOperationException("Alpaca repeated a pagination token.");
                page = next;
            } while (page is not null);

            // Check the actual stored row count before recording durable completion.
            string filter = $"five_minute_bars?feed=eq.{feed}&symbol=eq.{symbol}&timestamp=gte.{Uri.EscapeDataString(start.ToString("O"))}"
                + $"&timestamp=lt.{Uri.EscapeDataString(cutoff.ToString("O"))}&select=symbol";
            using var countResponse = await SendAsync(database, () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Head, filter);
                request.Headers.Add("Prefer", "count=exact");
                return request;
            }, cancellationToken);
            // PostgREST omits the unit prefix expected by .NET's typed ContentRange parser.
            string range = countResponse.Content.Headers.TryGetValues("Content-Range", out var contentRanges)
                ? contentRanges.Single() : (countResponse.Headers.TryGetValues("Content-Range", out var ranges) ? ranges.Single() : "");
            if (!long.TryParse(range.Split('/').Last(), NumberStyles.None, CultureInfo.InvariantCulture, out long stored) || stored != total)
                throw new InvalidOperationException($"{symbol}: database row-count verification failed; completion was not recorded.");
            await WriteAsync(database, "backfill_progress?on_conflict=job_id,symbol", new[] { new { job_id = id, symbol, bar_count = total } },
                "resolution=merge-duplicates,return=minimal", cancellationToken);
            Console.WriteLine($"{symbol}: verified {stored:N0} bars; complete." + (stored == 0 ? " No source bars exist in this window." : ""));
        }
        Console.WriteLine("Backfill complete. Repeating this command skips completed symbols. No live collector was started.");
    }

    private static async Task<JsonDocument> ReadAsync(HttpClient client, string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(client, () => new HttpRequestMessage(HttpMethod.Get, path), cancellationToken);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private static async Task WriteAsync(HttpClient client, string path, object value, string preference, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(client, () =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(value) };
            request.Headers.Add("Prefer", preference);
            return request;
        }, cancellationToken);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var request = createRequest();
                var response = await client.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode) return response;
                var status = response.StatusCode;
                TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta;
                response.Dispose();
                if (attempt >= 5 || (status != HttpStatusCode.TooManyRequests && (int)status < 500))
                    throw new InvalidOperationException($"{(client.BaseAddress!.Host == "data.alpaca.markets" ? "Alpaca" : "Supabase")} returned HTTP {(int)status}. Check credentials, feed access, and schema. Run again to resume.");
                await Task.Delay(retryAfter is { TotalSeconds: > 0 and <= 60 } ? retryAfter.Value : TimeSpan.FromSeconds(Math.Min(30, 1 << attempt)), cancellationToken);
            }
            catch (HttpRequestException) when (attempt < 5)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 1 << attempt)), cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < 5)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 1 << attempt)), cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException("Request timed out after retries. Run the recovery command to resume.");
            }
        }
    }
}
