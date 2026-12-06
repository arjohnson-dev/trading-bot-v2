using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.RateLimiting;
using System.Text.Json;
using System.Threading.RateLimiting;

/// <summary>Builds the personal-project HTTP API and its independently hosted live services.</summary>
public static class ApiApplication
{
    /// <summary>Creates an HTTP host with configuration, routes, CORS, storage, and live services.</summary>
    /// <param name="args">ASP.NET Core command-line settings.</param>
    /// <param name="configure">Optional host customization for isolated integration checks.</param>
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
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16 * 1024);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddFixedWindowLimiter("subscriptions", limiter =>
            {
                limiter.PermitLimit = 30;
                limiter.Window = TimeSpan.FromMinutes(1);
                limiter.QueueLimit = 0;
            });
        });
        builder.Services.AddOptions<LiveOptions>().Bind(builder.Configuration.GetSection("Live"))
            .Validate(settings => settings.Feed is "iex" or "sip" or "test", "Live:Feed must be iex, sip, or test.")
            .Validate(settings => !(settings.Enabled || settings.TestEnabled) || (!string.IsNullOrWhiteSpace(builder.Configuration["Alpaca:Key"])
                && !string.IsNullOrWhiteSpace(builder.Configuration["Alpaca:Secret"])), "Configure Alpaca:Key and Alpaca:Secret before enabling live data.")
            .Validate(settings => settings.Targets.All(target => Uri.TryCreate(target.Url, UriKind.Absolute, out var url)
                && (url.Scheme == "https" || (url.Scheme == "http" && url.IsLoopback))
                && url.UserInfo.Length == 0 && url.Fragment.Length == 0 && url.Query.Length == 0
                && (target.Secret.Length == 0 || target.Secret.Length >= 32) && target.Symbols.All(symbol => TickerCatalog.All.Contains(symbol))),
                "Webhook targets need HTTPS (or HTTP loopback), no URL credentials/query, known symbols, and an optional signing secret of at least 32 characters.")
            .ValidateOnStart();
        builder.Services.AddHttpClient<IBarRepository, SupabaseBarRepository>(client => client.Timeout = TimeSpan.FromSeconds(20));
        builder.Services.AddHttpClient("webhooks").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddHttpClient("public-webhooks").ConfigurePrimaryHttpMessageHandler(PublicWebhookDestination.CreateHandler);
        builder.Services.AddHttpClient<IWebhookSubscriptionStore, SupabaseWebhookSubscriptionStore>(client => client.Timeout = TimeSpan.FromSeconds(10));
        builder.Services.AddSingleton<WebhookSubscriptions>();
        builder.Services.AddSingleton<LiveState>();
        builder.Services.AddHostedService<MarketDataService>();
        builder.Services.AddHostedService<WebhookService>();
        builder.Services.AddProblemDetails();
        builder.Services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy =>
            {
                string[] origins = builder.Configuration.GetSection("Api:AllowedOrigins").Get<string[]>() ?? [];
                if (origins.Length > 0) policy.WithOrigins(origins).WithMethods("GET").AllowAnyHeader();
            });
            options.AddPolicy("public-subscriptions", policy => policy.AllowAnyOrigin().WithMethods("POST", "DELETE").AllowAnyHeader());
        });
        configure?.Invoke(builder);
        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseCors();
        app.UseRateLimiter();
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/api/v1/tickers", () => Results.Ok(new { symbols = TickerCatalog.Stocks, testSymbol = TickerCatalog.TestSymbol, historyFeeds = new[] { "sip", "iex" } }));
        app.MapGet("/api/v1/tickers/{symbol}/bars", ReadBarsAsync);
        app.MapGet("/api/v1/tickers/{symbol}/latest", ReadLatestAsync);
        app.MapGet("/api/v1/tickers/{symbol}/live", (string symbol, LiveState state, IOptions<LiveOptions> settings, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            symbol = symbol.Trim().ToUpperInvariant();
            if (!TickerCatalog.All.Contains(symbol)) return Results.NotFound();
            bool test = symbol == TickerCatalog.TestSymbol;
            bool enabled = test ? settings.Value.TestEnabled || (settings.Value.Enabled && settings.Value.Feed == "test") : settings.Value.Enabled;
            var price = state.Get(symbol);
            return price is null ? Results.NotFound(new { error = "No live trade received for this symbol.", enabled })
                : Results.Ok(new { connected = test ? state.TestConnected : state.Connected, data = price });
        });
        app.MapGet("/api/v1/webhooks/status", async (LiveState state, IOptions<LiveOptions> settings, WebhookSubscriptions subscriptions, CancellationToken token) =>
        {
            var registered = await subscriptions.GetTargetsAsync(token);
            return Results.Ok(new
            {
                enabled = settings.Value.Enabled,
                feed = settings.Value.Feed,
                connected = state.Connected,
                testEnabled = settings.Value.TestEnabled || (settings.Value.Enabled && settings.Value.Feed == "test"),
                testConnected = state.TestConnected,
                receiverCount = settings.Value.Targets.Length + registered.Length,
                registeredReceiverCount = registered.Length,
                subscriptionStorageAvailable = subscriptions.StorageAvailable,
                intervalSeconds = 1,
                delivery = "best-effort"
            });
        });
        app.MapPost("/api/v1/webhooks/subscriptions", RegisterWebhookAsync).RequireRateLimiting("subscriptions").RequireCors("public-subscriptions");
        app.MapPost("/api/v1/webhooks/test/subscriptions", RegisterTestWebhookAsync).RequireRateLimiting("subscriptions").RequireCors("public-subscriptions");
        app.MapDelete("/api/v1/webhooks/subscriptions/{id:guid}", DeleteWebhookAsync).RequireRateLimiting("subscriptions").RequireCors("public-subscriptions");
        return app;
    }

    private static Task<IResult> RegisterTestWebhookAsync(WebhookRegistration input, WebhookSubscriptions subscriptions,
        HttpContext context, CancellationToken token)
    {
        if (input.Symbols?.Any(symbol => !string.Equals(symbol?.Trim(), TickerCatalog.TestSymbol, StringComparison.OrdinalIgnoreCase)) == true)
            return Task.FromResult<IResult>(Results.Problem("The test endpoint subscribes only to FAKEPACA.", statusCode: 400));
        return RegisterWebhookAsync(input with { Symbols = [TickerCatalog.TestSymbol] }, subscriptions, context, token);
    }

    private static async Task<IResult> RegisterWebhookAsync(WebhookRegistration input, WebhookSubscriptions subscriptions,
        HttpContext context, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await subscriptions.RegisterAsync(input, token);
            return Results.Created($"/api/v1/webhooks/subscriptions/{result.Id:D}", result);
        }
        catch (WebhookRegistrationException error) { return Results.Problem(error.Message, statusCode: error.StatusCode); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or OperationCanceledException)
        { return Results.Problem("Subscription storage is unavailable.", statusCode: 503); }
    }

    private static async Task<IResult> DeleteWebhookAsync(Guid id, WebhookSubscriptions subscriptions,
        HttpContext context, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return await subscriptions.DeleteAsync(id, context.Request.Headers["X-Subscription-Token"].ToString(), token)
                ? Results.NoContent() : Results.NotFound();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or OperationCanceledException)
        { return Results.Problem("Subscription storage is unavailable.", statusCode: 503); }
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
