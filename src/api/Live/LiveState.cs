using System.Text.Json;

/// <summary>Maintains bounded latest-price snapshots for HTTP reads and once-per-second batches.</summary>
public sealed class LiveState
{
    private readonly object gate = new();
    private readonly Dictionary<string, LivePrice> latest = [];
    private readonly Dictionary<string, LivePrice> pending = [];
    private bool connected;
    private bool testConnected;
    private readonly FiveMinuteBarAggregator barAggregator = new();

    /// <summary>Gets or sets whether the primary upstream stream is authenticated and subscribed.</summary>
    public bool Connected { get { lock (gate) return connected; } set { lock (gate) connected = value; } }

    /// <summary>Gets or sets whether Alpaca's separate test endpoint is connected.</summary>
    public bool TestConnected { get { lock (gate) return testConnected; } set { lock (gate) testConnected = value; } }

    /// <summary>Gets the latest price for one symbol, or null before a trade arrives.</summary>
    /// <param name="symbol">The symbol to read.</param>
    /// <returns>The last received price.</returns>
    public LivePrice? Get(string symbol) { lock (gate) return latest.GetValueOrDefault(symbol); }

    /// <summary>Accepts upstream events, caching trades and buffering source minute bars for five-minute aggregation.</summary>
    /// <param name="message">An Alpaca JSON event array.</param>
    /// <param name="feed">The configured upstream feed.</param>
    public void Accept(string message, string feed)
    {
        using var document = JsonDocument.Parse(message);
        foreach (var item in document.RootElement.EnumerateArray())
        {
            string? type = item.GetProperty("T").GetString();
            if (type == "error") throw new InvalidOperationException("Alpaca rejected a stream request.");
            if (type is not ("t" or "b" or "u")) continue;
            string symbol = item.GetProperty("S").GetString()!;
            if (feed == "test" ? symbol != TickerCatalog.TestSymbol : !TickerCatalog.Stocks.Contains(symbol)) continue;
            DateTimeOffset time = item.GetProperty("t").GetDateTimeOffset().ToUniversalTime();
            if (type == "t")
            {
                var price = new LivePrice(feed, symbol, item.GetProperty("p").GetDecimal(), item.GetProperty("s").GetInt64(), time);
                if (price.Price <= 0 || price.Size < 0) throw new JsonException("Invalid trade values.");
                lock (gate)
                {
                    if (latest.TryGetValue(symbol, out var old) && old.Timestamp > time) continue;
                    latest[symbol] = pending[symbol] = price;
                }
            }
            else if (feed != "test")
            {
                if (time.Ticks % TimeSpan.TicksPerMinute != 0) throw new JsonException("Invalid source minute timestamp.");
                var sample = new SourceMinute(feed, symbol, time, item.GetProperty("o").GetDecimal(), item.GetProperty("h").GetDecimal(),
                    item.GetProperty("l").GetDecimal(), item.GetProperty("c").GetDecimal(), item.GetProperty("v").GetInt64(),
                    item.GetProperty("n").GetInt64(), item.TryGetProperty("vw", out var vwap) && vwap.ValueKind != JsonValueKind.Null ? vwap.GetDecimal() : null);
                if (sample.Volume < 0 || sample.TradeCount < 0 || sample.Low <= 0 || sample.High < Math.Max(sample.Open, sample.Close)
                    || sample.Low > Math.Min(sample.Open, sample.Close) || sample.High < sample.Low)
                    throw new JsonException("Invalid source bar values.");
                lock (gate) barAggregator.Add(sample);
            }
        }
    }

    /// <summary>Resets aggregation after connection setup, excluding partially observed five-minute intervals.</summary>
    /// <param name="connectedAt">Time at which stream subscriptions became active.</param>
    public void ResetBarAggregation(DateTimeOffset connectedAt) { lock (gate) barAggregator.Reset(connectedAt); }

    /// <summary>Takes completed, changed five-minute bars while retaining a bounded late-correction window.</summary>
    /// <param name="completeThrough">Completion watermark; the live worker uses UTC now minus one minute.</param>
    /// <returns>Aggregated OHLCV bars, never raw one-minute samples.</returns>
    public FiveMinuteBar[] FlushBars(DateTimeOffset completeThrough) { lock (gate) return barAggregator.Flush(completeThrough); }

    /// <summary>Atomically takes changed prices; multiple trades per symbol coalesce into the newest one.</summary>
    /// <returns>At most one update for each subscribed symbol.</returns>
    public LivePrice[] Drain()
    {
        lock (gate)
        {
            var result = pending.Values.OrderBy(price => price.Symbol, StringComparer.Ordinal).ToArray();
            pending.Clear();
            return result;
        }
    }
}
