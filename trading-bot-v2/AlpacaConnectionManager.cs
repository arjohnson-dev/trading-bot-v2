using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

/// <summary>
/// Exchanges market-data messages with Alpaca's test stream over a WebSocket.
/// </summary>
/// <remarks>
/// Connect before subscribing or receiving messages. Connection and authentication responses
/// are validated during setup; subscription responses are returned alongside trade data.
/// </remarks>
public sealed class AlpacaConnectionManager : ConnectionManager
{
    // The test stream provides sample market data for the demonstration in Program.cs.
    private const string StreamUri = "wss://stream.data.alpaca.markets/v2/test";
    private const string AuthenticationAction = "auth";
    private const string SubscribeAction = "subscribe";
    private readonly ClientWebSocket socket = new();
    private bool authenticated;

    /// <summary>
    /// Opens the test-stream connection and sends the configured Alpaca credentials.
    /// </summary>
    /// <param name="cancellationToken">A token that can cancel connecting or sending credentials.</param>
    /// <returns>A task that completes after the server confirms authentication.</returns>
    /// <remarks>
    /// Consumes the connection and authentication responses with a 15-second setup timeout.
    /// </remarks>
    /// <exception cref="WebSocketException">The WebSocket connection or send operation fails.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public override async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        var credentials = CredentialsManager.Instance;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await socket.ConnectAsync(new Uri(StreamUri), timeout.Token);
        await ReadSuccessAsync("connected", timeout.Token);

        string authenticationMessage = JsonSerializer.Serialize(new
        {
            action = AuthenticationAction,
            key = credentials.KeyId,
            secret = credentials.Secret
        });

        await SendMessageAsync(authenticationMessage, timeout.Token);
        await ReadSuccessAsync("authenticated", timeout.Token);
        authenticated = true;
    }

    /// <summary>
    /// Sends a request to receive trade updates for a ticker symbol.
    /// </summary>
    /// <param name="tickerSymbol">The ticker symbol to include in the trade subscription.</param>
    /// <param name="cancellationToken">A token that can cancel sending the subscription request.</param>
    /// <returns>A task that completes when the subscription request has been sent.</returns>
    /// <remarks>
    /// Await <see cref="ConnectAsync"/> before subscribing.
    /// Use <see cref="ReceiveMessageAsync"/> to read the server's subscription response.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Authentication has not completed or the WebSocket is not open.</exception>
    /// <exception cref="ArgumentException">The ticker symbol is missing or blank.</exception>
    /// <exception cref="WebSocketException">The WebSocket send operation fails.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public async Task SubscribeToTradesAsync(
        string tickerSymbol,
        CancellationToken cancellationToken = default)
    {
        if (!authenticated) throw new InvalidOperationException("Connect and authenticate before subscribing.");
        if (string.IsNullOrWhiteSpace(tickerSymbol)) throw new ArgumentException("A ticker symbol is required.", nameof(tickerSymbol));
        string subscriptionMessage = JsonSerializer.Serialize(new
        {
            action = SubscribeAction,
            trades = new[] { tickerSymbol }
        });

        await SendMessageAsync(subscriptionMessage, cancellationToken);
    }

    /// <summary>
    /// Receives one complete text message from the Alpaca stream.
    /// </summary>
    /// <param name="cancellationToken">A token that can cancel waiting for or receiving the message.</param>
    /// <returns>A task whose result is the UTF-8 text of the message, without parsing its JSON payload.</returns>
    /// <remarks>
    /// A message may contain a connection response, authentication response, subscription response,
    /// error, or market data. Fragmented messages are assembled before decoding.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The WebSocket is not open for receiving.</exception>
    /// <exception cref="WebSocketException">
    /// The server closes the connection, a non-text message arrives, or the receive operation fails.
    /// </exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public override async Task<string> ReceiveMessageAsync(
        CancellationToken cancellationToken = default)
    {
        using var message = new MemoryStream();
        var buffer = new byte[4096];
        ValueWebSocketReceiveResult result;

        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new WebSocketException("Alpaca closed the connection.");
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                throw new WebSocketException("Expected a text message.");
            }

            // A WebSocket message can span several receives; append only the bytes received.
            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        // Decode after assembly so a UTF-8 character split across fragments stays intact.
        return Encoding.UTF8.GetString(message.ToArray());
    }

    /// <summary>
    /// Releases the underlying WebSocket and its resources.
    /// </summary>
    /// <remarks>This does not perform a graceful WebSocket closing handshake.</remarks>
    public override void Dispose() => socket.Dispose();

    private async Task ReadSuccessAsync(string expected, CancellationToken cancellationToken)
    {
        using var message = JsonDocument.Parse(await ReceiveMessageAsync(cancellationToken));
        if (message.RootElement.ValueKind != JsonValueKind.Array)
            throw new WebSocketException("Expected an Alpaca event array during setup.");
        bool confirmed = false;
        foreach (var item in message.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("T", out var type)) continue;
            if (type.GetString() == "error") throw new WebSocketException($"Alpaca rejected {expected} setup.");
            if (type.GetString() == "success" && item.TryGetProperty("msg", out var status) && status.GetString() == expected)
                confirmed = true;
        }
        if (!confirmed) throw new WebSocketException($"Alpaca did not confirm {expected} setup.");
    }

    /// <summary>
    /// Encodes a message as UTF-8 and sends it as a single WebSocket text message.
    /// </summary>
    /// <param name="message">The serialized JSON message to send.</param>
    /// <param name="cancellationToken">A token that can cancel the send operation.</param>
    /// <returns>A task that completes when the message has been sent.</returns>
    private async Task SendMessageAsync(
        string message,
        CancellationToken cancellationToken)
    {
        byte[] payload = Encoding.UTF8.GetBytes(message);
        await socket.SendAsync(
            payload,
            WebSocketMessageType.Text,
            endOfMessage: true,
            cancellationToken);
    }
}
