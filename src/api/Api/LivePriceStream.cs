using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;

/// <summary>Streams shared live prices to public browser clients without callback registration.</summary>
public static class LivePriceStream
{
    /// <summary>Opens a production/custom-symbol Server-Sent Events stream.</summary>
    public static IResult Open(string? symbols, LivePricePublisher publisher, IOptions<LiveOptions> options, HttpContext context) =>
        OpenCore(symbols, testOnly: false, publisher, options.Value, context);

    /// <summary>Opens a FAKEPACA-only Server-Sent Events stream.</summary>
    public static IResult OpenTest(string? symbols, LivePricePublisher publisher, IOptions<LiveOptions> options, HttpContext context) =>
        OpenCore(symbols, testOnly: true, publisher, options.Value, context);

    private static IResult OpenCore(string? query, bool testOnly, LivePricePublisher publisher, LiveOptions options, HttpContext context)
    {
        string[] symbols = string.IsNullOrWhiteSpace(query)
            ? testOnly ? [TickerCatalog.TestSymbol] : TickerCatalog.Stocks.ToArray()
            : query.Split(',').Select(symbol => symbol.Trim().ToUpperInvariant()).ToArray();
        if (symbols.Any(symbol => !TickerCatalog.All.Contains(symbol) || (testOnly && symbol != TickerCatalog.TestSymbol)))
            return Results.Problem("Use comma-separated catalog symbols; the test stream accepts only FAKEPACA.", statusCode: 400);
        symbols = symbols.Distinct().ToArray();
        // ASP.NET's SSE result disables buffering, flushes frames, and observes request cancellation.
        return TypedResults.ServerSentEvents(Events(publisher, options, symbols, context.RequestAborted));
    }

    private static async IAsyncEnumerable<SseItem<object>> Events(LivePricePublisher publisher, LiveOptions options, string[] symbols,
        [EnumeratorCancellation] CancellationToken token)
    {
        var sent = new Dictionary<string, LivePrice>(StringComparer.Ordinal);
        using var subscription = publisher.Subscribe();
        (bool Primary, bool Test)? previousConnection = null;
        var statusAt = DateTimeOffset.MinValue;
        await foreach (var broadcast in subscription.Reader.ReadAllAsync(token))
        {
            var now = broadcast.SentAt;
            var connection = (Primary: broadcast.Snapshot.Connected, Test: broadcast.Snapshot.TestConnected);
            if (previousConnection != connection || now >= statusAt)
            {
                yield return new SseItem<object>(new
                {
                    enabled = options.Enabled,
                    feed = options.Feed,
                    connected = connection.Primary,
                    testEnabled = options.TestEnabled,
                    testConnected = connection.Test,
                    symbols,
                    timestamp = now
                }, "status")
                { ReconnectionInterval = TimeSpan.FromSeconds(3) };
                previousConnection = connection;
                statusAt = now.AddSeconds(15);
            }
            var changed = broadcast.Snapshot.Prices.Where(price => symbols.Contains(price.Symbol))
                .Where(price => !sent.TryGetValue(price.Symbol, out var previous) || previous != price).ToArray();
            if (changed.Length > 0)
            {
                yield return new SseItem<object>(new
                {
                    id = broadcast.Id,
                    type = "ticker.updated",
                    sentAt = now,
                    data = changed
                }, "ticker.updated");
                foreach (var price in changed) sent[price.Symbol] = price;
            }
        }
    }
}
