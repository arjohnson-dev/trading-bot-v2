/// <summary>Configures production ingestion and the independent FAKEPACA test stream.</summary>
public sealed class LiveOptions
{
    /// <summary>Gets or sets whether to connect to the primary upstream stream and persist production bars.</summary>
    public bool Enabled { get; set; }
    /// <summary>Gets or sets whether to run the continuously available FAKEPACA stream; enabled by default.</summary>
    public bool TestEnabled { get; set; } = true;
    /// <summary>Gets or sets the production feed: iex or sip. FAKEPACA uses its independent test feed.</summary>
    public string Feed { get; set; } = "iex";
}

/// <summary>A latest traded price, rather than a completed minute bar.</summary>
/// <param name="Feed">Upstream feed.</param>
/// <param name="Symbol">Stock or test symbol.</param>
/// <param name="Price">Latest trade price.</param>
/// <param name="Size">Share size of this trade, not cumulative volume.</param>
/// <param name="Timestamp">Upstream trade time.</param>
public sealed record LivePrice(string Feed, string Symbol, decimal Price, long Size, DateTimeOffset Timestamp);
