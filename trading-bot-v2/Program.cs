// Inspect the watchlist without opening a connection or loading credentials.
if (args.Contains("--list-tickers", StringComparer.OrdinalIgnoreCase))
{
    Console.WriteLine(string.Join(", ", TickerCatalog.All));
    return;
}

// Dispose the WebSocket when the sample finishes, including when an operation fails.
using var connectionManager = new AlpacaConnectionManager();

// Connecting sends credentials; read the initial connection and authentication responses separately.
await connectionManager.ConnectAsync();
Console.WriteLine($"Alpaca: {await connectionManager.ReceiveMessageAsync()}");
Console.WriteLine($"Alpaca: {await connectionManager.ReceiveMessageAsync()}");

// FAKEPACA is the sample ticker used with the test-stream endpoint.
const string tickerSymbol = TickerCatalog.TestSymbol;
await connectionManager.SubscribeToTradesAsync(tickerSymbol);

// Read the subscription response before the first market-data message.
Console.WriteLine($"Subscription: {await connectionManager.ReceiveMessageAsync()}");
Console.WriteLine($"First trade: {await connectionManager.ReceiveMessageAsync()}");
