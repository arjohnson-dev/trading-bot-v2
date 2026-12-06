using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

/// <summary>
/// Exchanges market-data messages with an Alpaca test or production feed over a WebSocket.
/// </summary>
/// <remarks>
/// Connect before subscribing or receiving messages. Connection and authentication responses
/// are validated during setup; subscription responses are returned alongside trade data.
/// </remarks>
public sealed class AlpacaConnectionManager : ConnectionManager
{
    // Each instance owns one socket and one authenticated feed session.
    private readonly Uri streamUri;
    private readonly string keyId;
    private readonly string secret;
    private const string AuthenticationAction = "auth";
    private const string SubscribeAction = "subscribe";
    private readonly ClientWebSocket socket = new();
    private bool authenticated;

    /// <summary>Creates a FAKEPACA test-stream connection using locally configured credentials.</summary>
    public AlpacaConnectionManager() : this("test", CredentialsManager.Instance.KeyId, CredentialsManager.Instance.Secret) { }

    /// <summary>Creates an isolated connection to a selected feed.</summary>
    /// <param name="feed">iex, sip, or test.</param>
    /// <param name="keyId">Server-side Alpaca key ID.</param>
    /// <param name="secret">Server-side Alpaca secret.</param>
    public AlpacaConnectionManager(string feed, string keyId, string secret)
    {
        if (feed is not ("iex" or "sip" or "test")) throw new ArgumentException("Invalid Alpaca feed.", nameof(feed));
        if (string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("Alpaca credentials are missing.");
        streamUri = new Uri($"wss://stream.data.alpaca.markets/v2/{feed}");
        this.keyId = keyId;
        this.secret = secret;
    }

    /// <summary>
    /// Opens the selected stream connection and sends the configured Alpaca credentials.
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
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await socket.ConnectAsync(streamUri, timeout.Token);
        await ReadSuccessAsync("connected", timeout.Token);

        string authenticationMessage = JsonSerializer.Serialize(new
        {
            action = AuthenticationAction,
            key = keyId,
            secret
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

    /// <summary>Subscribes to catalog trade prices and, on production feeds, minute bars and corrections.</summary>
    /// <param name="symbols">The symbols to subscribe to.</param>
    /// <param name="includeBars">Whether to include bars and late corrections.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A task that completes after the subscription request is sent.</returns>
    public async Task SubscribeAsync(IReadOnlyCollection<string> symbols, bool includeBars, CancellationToken cancellationToken)
    {
        if (!authenticated) throw new InvalidOperationException("Connect before subscribing.");
        if (symbols.Count == 0 || symbols.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("At least one valid symbol is required.", nameof(symbols));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        string message = includeBars
            ? JsonSerializer.Serialize(new { action = SubscribeAction, trades = symbols, bars = symbols, updatedBars = symbols })
            : JsonSerializer.Serialize(new { action = SubscribeAction, trades = symbols });
        await SendMessageAsync(message, timeout.Token);
        using var reply = JsonDocument.Parse(await ReceiveMessageAsync(timeout.Token));
        if (reply.RootElement.ValueKind != JsonValueKind.Array || reply.RootElement.GetArrayLength() == 0)
            throw new WebSocketException("Alpaca returned an invalid subscription response.");
        foreach (var item in reply.RootElement.EnumerateArray())
        {
            if (item.GetProperty("T").GetString() != "subscription") throw new WebSocketException("Alpaca did not confirm the subscription.");
            foreach (string channel in includeBars ? new[] { "trades", "bars", "updatedBars" } : new[] { "trades" })
            {
                var subscribed = item.GetProperty(channel).EnumerateArray().Select(value => value.GetString()).ToHashSet();
                if (symbols.Any(symbol => !subscribed.Contains(symbol))) throw new WebSocketException("Alpaca did not subscribe every requested stock and channel.");
            }
        }
    }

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
