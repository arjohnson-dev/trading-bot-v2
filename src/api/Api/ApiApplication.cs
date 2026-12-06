using Microsoft.Extensions.Options;

/// <summary>Hosts public market-data reads and observer streams independently of bar persistence.</summary>
public static class ApiApplication
{
    /// <summary>Creates the HTTP host, market ingestion, and one shared price publisher.</summary>
    /// <param name="args">Host configuration arguments.</param>
    /// <param name="configure">Optional customization for isolated checks.</param>
    /// <returns>The configured application, not yet listening.</returns>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(ApiApplication).Assembly.FullName,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.AddUserSecrets<CredentialsManager>(optional: true).AddEnvironmentVariables().AddCommandLine(args);
        builder.Services.AddOptions<LiveOptions>().Bind(builder.Configuration.GetSection("Live"))
            .Validate(settings => settings.Feed is "iex" or "sip", "Live:Feed must be iex or sip; FAKEPACA has its own test stream.")
            .Validate(settings => !(settings.Enabled || settings.TestEnabled) || (!string.IsNullOrWhiteSpace(builder.Configuration["Alpaca:Key"])
                && !string.IsNullOrWhiteSpace(builder.Configuration["Alpaca:Secret"])), "Configure Alpaca:Key and Alpaca:Secret before enabling live data.")
            .ValidateOnStart();
        builder.Services.AddHttpClient<IBarRepository, SupabaseBarRepository>(client => client.Timeout = TimeSpan.FromSeconds(20));
        builder.Services.AddSingleton<LiveState>();
        builder.Services.AddSingleton<LivePricePublisher>();
        builder.Services.AddHostedService(services => services.GetRequiredService<LivePricePublisher>());
        builder.Services.AddHostedService<MarketDataService>();
        builder.Services.AddProblemDetails();
        builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().WithMethods("GET").AllowAnyHeader()));
        configure?.Invoke(builder);
        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseCors();
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/api/v1/tickers", () => Results.Ok(new { symbols = TickerCatalog.Stocks, testSymbol = TickerCatalog.TestSymbol, historyFeeds = new[] { "sip", "iex" } }));
        app.MapGet("/api/v1/tickers/stream", LivePriceStream.Open);
        app.MapGet("/api/v1/tickers/test/stream", LivePriceStream.OpenTest);
        app.MapGet("/api/v1/tickers/{symbol}/bars", ReadBarsAsync);
        app.MapGet("/api/v1/tickers/{symbol}/latest", ReadLatestAsync);
        app.MapGet("/api/v1/tickers/{symbol}/live", (string symbol, LiveState state, IOptions<LiveOptions> settings, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            symbol = symbol.Trim().ToUpperInvariant();
            if (!TickerCatalog.All.Contains(symbol)) return Results.NotFound();
            bool test = symbol == TickerCatalog.TestSymbol;
            bool enabled = test ? settings.Value.TestEnabled : settings.Value.Enabled;
            var price = state.Get(symbol);
            return price is null ? Results.NotFound(new { error = "No live trade received for this symbol.", enabled })
                : Results.Ok(new { connected = test ? state.TestConnected : state.Connected, data = price });
        });
        app.MapGet("/api/v1/stream/status", (LiveState state, IOptions<LiveOptions> settings, LivePricePublisher publisher) => Results.Ok(new
        {
            enabled = settings.Value.Enabled,
            feed = settings.Value.Feed,
            connected = state.Connected,
            testEnabled = settings.Value.TestEnabled,
            testConnected = state.TestConnected,
            listenerCount = publisher.ListenerCount,
            intervalSeconds = 1
        }));
        return app;
    }

    private static async Task<IResult> ReadBarsAsync(string symbol, string? feed, DateTimeOffset? from, DateTimeOffset? to,
        int? limit, IBarRepository repository, CancellationToken cancellationToken)
    {
        symbol = symbol.Trim().ToUpperInvariant();
        if (!TickerCatalog.Stocks.Contains(symbol)) return Results.NotFound(new { error = "Unknown production stock symbol." });
        feed ??= "sip";
        int count = limit ?? 78;
        if (feed is not ("sip" or "iex") || count is < 1 or > 1000 || (from.HasValue && to.HasValue && from >= to))
            return Results.BadRequest(new { error = "Use feed sip/iex, limit 1..1000, and from earlier than to." });
        try
        {
            var rows = await repository.ReadAsync(symbol, feed, from, to, count, cancellationToken);
            return Results.Ok(new { symbol, feed, timeframe = "5Min", data = rows, nextTo = rows.Count == count ? rows[^1].Timestamp : (DateTimeOffset?)null });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        { return Results.Problem("Historical storage is unavailable.", statusCode: 503); }
    }

    private static async Task<IResult> ReadLatestAsync(string symbol, string? feed, IBarRepository repository, CancellationToken cancellationToken)
    {
        symbol = symbol.Trim().ToUpperInvariant();
        if (!TickerCatalog.Stocks.Contains(symbol)) return Results.NotFound();
        feed ??= "sip";
        if (feed is not ("sip" or "iex")) return Results.BadRequest(new { error = "Use feed sip or iex." });
        try
        {
            var rows = await repository.ReadAsync(symbol, feed, null, null, 1, cancellationToken);
            return rows.Count == 0 ? Results.NotFound() : Results.Ok(rows[0]);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        { return Results.Problem("Historical storage is unavailable.", statusCode: 503); }
    }
}
