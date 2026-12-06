/// <summary>Configures live Alpaca ingestion and outbound webhook delivery.</summary>
public sealed class LiveOptions
{
    /// <summary>Gets or sets whether to connect to the primary upstream stream and persist production bars.</summary>
    public bool Enabled { get; set; }
    /// <summary>Gets or sets whether to run the continuously available FAKEPACA stream; enabled by default.</summary>
    public bool TestEnabled { get; set; } = true;
    /// <summary>Gets or sets iex, sip, or test. Test uses FAKEPACA only.</summary>
    public string Feed { get; set; } = "iex";
    /// <summary>Gets or sets server-configured webhook receivers.</summary>
    public WebhookTarget[] Targets { get; set; } = [];
}

/// <summary>A server-configured or public self-registered webhook destination.</summary>
public sealed class WebhookTarget
{
    /// <summary>Gets or sets a nonsecret name used in delivery logs.</summary>
    public string Name { get; set; } = "receiver";
    /// <summary>Gets or sets an HTTPS destination, or HTTP loopback for development.</summary>
    public string Url { get; set; } = "";
    /// <summary>Gets or sets an optional HMAC signing secret of at least 32 characters; empty means unsigned delivery.</summary>
    public string Secret { get; set; } = "";
    /// <summary>Gets or sets a symbol filter; empty means production symbols, or FAKEPACA in primary test-only mode.</summary>
    public string[] Symbols { get; set; } = [];
    /// <summary>Gets or sets whether delivery must use the public-address-only transport.</summary>
    public bool PublicOnly { get; set; }
}

/// <summary>A latest traded price, rather than a completed minute bar.</summary>
/// <param name="Feed">Upstream feed.</param>
/// <param name="Symbol">Stock or test symbol.</param>
/// <param name="Price">Latest trade price.</param>
/// <param name="Size">Share size of this trade, not cumulative volume.</param>
/// <param name="Timestamp">Upstream trade time.</param>
public sealed record LivePrice(string Feed, string Symbol, decimal Price, long Size, DateTimeOffset Timestamp);
