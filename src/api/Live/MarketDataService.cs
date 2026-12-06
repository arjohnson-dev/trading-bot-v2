using Microsoft.Extensions.Options;
using System.Net.WebSockets;
using System.Text.Json;

/// <summary>Maintains a primary feed and optional independent test feed; only production bars are persisted.</summary>
public sealed class MarketDataService(IOptions<LiveOptions> options, IConfiguration configuration,
    LiveState state, IBarRepository repository, ILogger<MarketDataService> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        options.Value.Enabled ? StreamAsync(options.Value.Feed, primary: true, stoppingToken) : Task.CompletedTask,
        options.Value.TestEnabled && !(options.Value.Enabled && options.Value.Feed == "test")
            ? StreamAsync("test", primary: false, stoppingToken) : Task.CompletedTask,
        PersistAsync(stoppingToken));

    private async Task StreamAsync(string feed, bool primary, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var connection = new AlpacaConnectionManager(feed, configuration["Alpaca:Key"] ?? "", configuration["Alpaca:Secret"] ?? "");
                await connection.ConnectAsync(stoppingToken);
                await connection.SubscribeAsync(feed == "test" ? [TickerCatalog.TestSymbol] : TickerCatalog.Stocks,
                    feed != "test", stoppingToken);
                if (feed != "test") state.ResetBarAggregation(DateTimeOffset.UtcNow);
                if (primary) state.Connected = true;
                if (feed == "test") state.TestConnected = true;
                logger.LogInformation("Live {Feed} stream connected.", feed);
                while (!stoppingToken.IsCancellationRequested)
                {
                    state.Accept(await connection.ReceiveMessageAsync(stoppingToken), feed);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) when (error is WebSocketException or InvalidOperationException or JsonException
                or HttpRequestException or OperationCanceledException or KeyNotFoundException or FormatException)
            {
                logger.LogWarning("Live {Feed} stream interrupted ({ErrorType}); reconnecting in five seconds.", feed, error.GetType().Name);
            }
            finally
            {
                if (primary) state.Connected = false;
                if (feed == "test") state.TestConnected = false;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task PersistAsync(CancellationToken token)
    {
        if (!options.Value.Enabled || options.Value.Feed == "test") return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                // One minute of grace lets the source's final minute and late updates arrive.
                var bars = state.FlushBars(DateTimeOffset.UtcNow.AddMinutes(-1));
                if (bars.Length > 0) await SaveBarsAsync(bars, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task SaveBarsAsync(IReadOnlyCollection<FiveMinuteBar> bars, CancellationToken token)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try { await repository.SaveAsync(bars, token); return; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is HttpRequestException or InvalidOperationException or OperationCanceledException)
            {
                if (attempt == 2) { logger.LogError("Could not store {Count} live bars after three attempts; historical recovery is not automatic.", bars.Count); return; }
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), token);
            }
        }
    }
}
