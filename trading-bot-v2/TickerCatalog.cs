/// <summary>Provides the application's stock watchlist and connection-test symbol.</summary>
/// <remarks>
/// Fixed snapshot of Gainbot's 2026 year-to-date most-active US common stocks,
/// ranked by dollar trading volume as of November 25, 2026 close.
/// This is not a completed full-year ranking and does not refresh automatically.
/// Source: https://gainbot.ai/market-movers/ytd/active
/// </remarks>
public static class TickerCatalog
{
    /// <summary>Alpaca's synthetic symbol, used only with its test-stream endpoint.</summary>
    public const string TestSymbol = "FAKEPACA";

    /// <summary>Gets the 25 stock symbols in descending order of YTD dollar trading volume.</summary>
    public static IReadOnlyList<string> Stocks { get; } = Array.AsReadOnly(new[]
    {
        "NVDA", "MU", "AMD", "AAPL", "SPCX",
        "AMZN", "TSLA", "MSFT", "META", "GOOGL",
        "AVGO", "SNDK", "DELL", "GOOG", "INTC",
        "INSM", "LLY", "ORCL", "LRCX", "GEV",
        "MRVL", "AMAT", "PLTR", "CRWV", "NBIS"
    });

    /// <summary>Gets all 26 symbols, with the connection-test symbol last.</summary>
    /// <remarks>
    /// This catalog is not a subscription payload. Subscribe to <see cref="Stocks"/>
    /// on a live feed and <see cref="TestSymbol"/> on the test feed.
    /// </remarks>
    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly(Stocks.Append(TestSymbol).ToArray());
}
