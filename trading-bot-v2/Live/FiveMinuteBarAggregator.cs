// Alpaca streams one-minute bars. Retain a bounded correction window in process memory,
// and persist only complete five-minute aggregates to the database.
internal sealed class FiveMinuteBarAggregator
{
    private readonly Dictionary<(string Feed, string Symbol), SortedDictionary<DateTimeOffset, SourceMinute>> minutes = [];
    private readonly HashSet<(string Feed, string Symbol, DateTimeOffset Start)> dirty = [];
    private DateTimeOffset validFrom = DateTimeOffset.MinValue;
    private DateTimeOffset retainedFrom = DateTimeOffset.MinValue;
    private const long BucketTicks = 5 * TimeSpan.TicksPerMinute;

    internal void Reset(DateTimeOffset connectedAt)
    {
        minutes.Clear();
        dirty.Clear();
        retainedFrom = DateTimeOffset.MinValue;
        var utc = connectedAt.ToUniversalTime();
        var floor = Floor(utc);
        // Skip a partially observed startup/reconnection interval.
        validFrom = floor == utc ? floor : floor.AddMinutes(5);
    }

    internal void Add(SourceMinute sample)
    {
        DateTimeOffset start = Floor(sample.Timestamp);
        if (start < validFrom || start < retainedFrom) return;
        var key = (sample.Feed, sample.Symbol);
        if (!minutes.TryGetValue(key, out var rows)) minutes[key] = rows = [];
        rows[sample.Timestamp] = sample; // Late corrections replace, rather than add to, that minute.
        dirty.Add((sample.Feed, sample.Symbol, start));
    }

    internal FiveMinuteBar[] Flush(DateTimeOffset completeThrough)
    {
        var result = new List<FiveMinuteBar>();
        foreach (var key in dirty.Where(key => key.Start.AddMinutes(5) <= completeThrough).ToArray())
        {
            var rows = minutes[(key.Feed, key.Symbol)].Values
                .Where(row => row.Timestamp >= key.Start && row.Timestamp < key.Start.AddMinutes(5)).ToArray();
            if (rows.Length > 0)
            {
                long volume = rows.Sum(row => row.Volume);
                decimal? vwap = volume > 0 && rows.All(row => row.Volume == 0 || row.Vwap.HasValue)
                    ? rows.Sum(row => (row.Vwap ?? 0) * row.Volume) / volume : null;
                result.Add(new FiveMinuteBar(key.Feed, key.Symbol, key.Start, rows[0].Open, rows.Max(row => row.High),
                    rows.Min(row => row.Low), rows[^1].Close, volume, rows.Sum(row => row.TradeCount), vwap));
            }
            dirty.Remove(key);
        }
        // Retain only one hour per symbol for late corrections. No minute samples are stored in Supabase.
        DateTimeOffset expiry = Floor(completeThrough.AddHours(-1));
        if (expiry > retainedFrom) retainedFrom = expiry;
        foreach (var rows in minutes.Values)
            foreach (var timestamp in rows.Keys.Where(timestamp => timestamp < expiry).ToArray()) rows.Remove(timestamp);
        dirty.RemoveWhere(key => key.Start.AddMinutes(5) < expiry);
        return result.ToArray();
    }

    private static DateTimeOffset Floor(DateTimeOffset timestamp) => new(timestamp.UtcTicks / BucketTicks * BucketTicks, TimeSpan.Zero);
}

internal sealed record SourceMinute(string Feed, string Symbol, DateTimeOffset Timestamp,
    decimal Open, decimal High, decimal Low, decimal Close, long Volume, long TradeCount, decimal? Vwap);
