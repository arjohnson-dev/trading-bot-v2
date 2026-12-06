using System.Text.Json.Serialization;

/// <summary>A completed five-minute price bar, matching the existing Supabase schema.</summary>
/// <param name="Feed">Market-data feed.</param>
/// <param name="Symbol">Stock symbol.</param>
/// <param name="Timestamp">UTC start of the five-minute interval.</param>
/// <param name="Open">Opening price.</param>
/// <param name="High">Highest price.</param>
/// <param name="Low">Lowest price.</param>
/// <param name="Close">Closing price.</param>
/// <param name="Volume">Shares traded.</param>
/// <param name="TradeCount">Number of trades.</param>
/// <param name="Vwap">Volume-weighted average price, when available.</param>
public sealed record FiveMinuteBar(string Feed, string Symbol, DateTimeOffset Timestamp,
    decimal Open, decimal High, decimal Low, decimal Close, long Volume,
    [property: JsonPropertyName("trade_count")] long TradeCount, decimal? Vwap);

/// <summary>Reads and stores five-minute bars without accessing archived backfill operations.</summary>
public interface IBarRepository
{
    /// <summary>Reads newest-first bars in an inclusive/exclusive UTC interval.</summary>
    /// <param name="symbol">Validated stock symbol.</param>
    /// <param name="feed">Validated feed.</param>
    /// <param name="from">Inclusive lower bound, when supplied.</param>
    /// <param name="to">Exclusive upper bound, when supplied.</param>
    /// <param name="limit">Maximum rows, from 1 to 1000.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The stored bars, newest first.</returns>
    Task<IReadOnlyList<FiveMinuteBar>> ReadAsync(string symbol, string feed, DateTimeOffset? from,
        DateTimeOffset? to, int limit, CancellationToken cancellationToken);

    /// <summary>Upserts live five-minute bars and late corrections by feed, symbol, and timestamp.</summary>
    /// <param name="bars">Bars to store.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A task that completes after persistence.</returns>
    Task SaveAsync(IReadOnlyCollection<FiveMinuteBar> bars, CancellationToken cancellationToken);
}
