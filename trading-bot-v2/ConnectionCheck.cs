using System.Net.WebSockets;
using System.Text.Json;

internal static class ConnectionCheck
{
    internal static async Task RunAsync()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        try
        {
            using var connection = new AlpacaConnectionManager();
            await connection.ConnectAsync(cancellation.Token);
            Console.WriteLine("Alpaca: connected and authenticated.");
            await connection.SubscribeToTradesAsync(TickerCatalog.TestSymbol, cancellation.Token);
            // Distinguish acknowledgements and data by event type, never by message position.
            while (true)
            {
                string text = await connection.ReceiveMessageAsync(cancellation.Token);
                using var message = JsonDocument.Parse(text);
                foreach (var item in message.RootElement.EnumerateArray())
                {
                    string? type = item.GetProperty("T").GetString();
                    if (type == "error") throw new WebSocketException("Alpaca rejected the subscription.");
                    if (type == "subscription") Console.WriteLine($"Subscription: {text}");
                    if (type == "t" && item.GetProperty("S").GetString() == TickerCatalog.TestSymbol)
                    {
                        Console.WriteLine($"First trade: {item}");
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Connection test canceled or timed out.");
            Environment.ExitCode = 130;
        }
        catch (Exception error) when (error is InvalidOperationException or WebSocketException or JsonException)
        {
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 1;
        }

    }
}
