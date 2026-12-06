using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
var store = new FakeStore();
await using var app = ApiApplication.Build([], builder =>
{
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Live:Enabled"] = "false",
        ["Live:TestEnabled"] = "false",
        ["Api:AllowedOrigins:0"] = "https://my-project.example"
    });
    builder.Services.AddSingleton<IBarRepository>(store);
});
await app.StartAsync();
using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
Check((await http.GetAsync("/health")).IsSuccessStatusCode, "health failed");
using (var catalog = JsonDocument.Parse(await http.GetStringAsync("/api/v1/tickers")))
{
    Check(catalog.RootElement.GetProperty("symbols").GetArrayLength() == 25, "catalog count");
    Check(catalog.RootElement.GetProperty("testSymbol").GetString() == "FAKEPACA", "test catalog");
}
using (var history = JsonDocument.Parse(await http.GetStringAsync("/api/v1/tickers/nvda/bars?limit=1&from=2026-01-01T00:00:00Z&to=2026-12-05T00:00:00Z")))
{
    Check(history.RootElement.GetProperty("data").GetArrayLength() == 1, "history response");
    Check(history.RootElement.GetProperty("timeframe").GetString() == "5Min", "API returned the old timeframe");
    Check(history.RootElement.GetProperty("nextTo").ValueKind == JsonValueKind.String, "pagination cursor");
    Check(store.LastSymbol == "NVDA" && store.LastFeed == "sip", "normalization/default feed");
}
foreach (string query in new[] { "limit=0", "limit=1001", "feed=bad", "from=2026-12-05&to=2026-01-01", "limit=abc" })
    Check((await http.GetAsync("/api/v1/tickers/NVDA/bars?" + query)).StatusCode == HttpStatusCode.BadRequest, "query not rejected: " + query);
Check((await http.GetAsync("/api/v1/tickers/FAKEPACA/bars")).StatusCode == HttpStatusCode.NotFound, "test history exposed");
Check((await http.GetAsync("/api/v1/tickers/INVALID/latest")).StatusCode == HttpStatusCode.NotFound, "unknown symbol");
store.Empty = true;
Check((await http.GetAsync("/api/v1/tickers/NVDA/latest")).StatusCode == HttpStatusCode.NotFound, "missing latest");
store.Unavailable = true;
using (var outage = await http.GetAsync("/api/v1/tickers/NVDA/bars"))
{
    Check(outage.StatusCode == HttpStatusCode.ServiceUnavailable, "outage status");
    Check(!(await outage.Content.ReadAsStringAsync()).Contains("PRIVATE"), "upstream secret leaked");
}
using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/tickers"))
{
    request.Headers.Add("Origin", "https://my-project.example");
    using var response = await http.SendAsync(request);
    Check(response.Headers.GetValues("Access-Control-Allow-Origin").Single() == "https://my-project.example", "CORS");
}
Check((await http.GetAsync("/api/v1/tickers/NVDA/live")).StatusCode == HttpStatusCode.NotFound, "empty live state");
var state = app.Services.GetRequiredService<LiveState>();
state.Accept("[{\"T\":\"t\",\"S\":\"NVDA\",\"p\":123.456789,\"s\":3,\"t\":\"2026-12-04T20:00:02Z\"}]", "iex");
state.Accept("[{\"T\":\"t\",\"S\":\"NVDA\",\"p\":100,\"s\":1,\"t\":\"2026-12-04T20:00:01Z\"}]", "iex");
Check(state.Get("NVDA")!.Price == 123.456789m && state.Drain().Length == 1 && state.Drain().Length == 0, "coalescing/out-of-order handling");
Check((await http.GetAsync("/api/v1/tickers/NVDA/live")).IsSuccessStatusCode, "live API");
state.Connected = true;
state.TestConnected = true;
state.Accept("[{\"T\":\"t\",\"S\":\"FAKEPACA\",\"p\":100,\"s\":1,\"t\":\"2026-12-04T20:00:02Z\"}]", "test");
using (var fakeLive = JsonDocument.Parse(await http.GetStringAsync("/api/v1/tickers/FAKEPACA/live")))
    Check(fakeLive.RootElement.GetProperty("connected").GetBoolean(), "test live route did not use test connection state");
state.TestConnected = false;
using (var fakeLive = JsonDocument.Parse(await http.GetStringAsync("/api/v1/tickers/FAKEPACA/live")))
    Check(!fakeLive.RootElement.GetProperty("connected").GetBoolean(), "test disconnection masked by production connection");
using (var productionLive = JsonDocument.Parse(await http.GetStringAsync("/api/v1/tickers/NVDA/live")))
    Check(productionLive.RootElement.GetProperty("connected").GetBoolean(), "test disconnection changed production state");
for (int minute = 0; minute < 5; minute++)
{
    state.Accept(JsonSerializer.Serialize(new[] { new {
        T = "b", S = "NVDA", o = 10 + minute, h = 12 + minute, l = 9 + minute, c = 11 + minute,
        v = 100 * (minute + 1), n = 5, vw = 10.5m + minute,
        t = DateTimeOffset.Parse("2026-12-04T20:00:00Z").AddMinutes(minute)
    } }), "iex");
    state.Accept(JsonSerializer.Serialize(new[] { new {
        T = "t", S = "FAKEPACA", p = 100 + minute, s = 1,
        t = DateTimeOffset.Parse("2026-12-04T20:00:00Z").AddMinutes(minute)
    } }), "test");
}
Check(state.FlushBars(DateTimeOffset.Parse("2026-12-04T20:04:00Z")).Length == 0, "incomplete five-minute bar persisted");
var aggregate = state.FlushBars(DateTimeOffset.Parse("2026-12-04T20:05:00Z")).Single();
Check(aggregate.Open == 10 && aggregate.Close == 15 && aggregate.High == 16 && aggregate.Low == 9
    && aggregate.Volume == 1500 && aggregate.TradeCount == 25, "five-minute OHLCV aggregation");
Check(aggregate.Vwap == (10.5m * 100 + 11.5m * 200 + 12.5m * 300 + 13.5m * 400 + 14.5m * 500) / 1500, "weighted VWAP");
state.Accept("[{\"T\":\"u\",\"S\":\"NVDA\",\"o\":12,\"h\":20,\"l\":11,\"c\":19,\"v\":1000,\"n\":50,\"vw\":15,\"t\":\"2026-12-04T20:02:00Z\"}]", "iex");
var corrected = state.FlushBars(DateTimeOffset.Parse("2026-12-04T20:05:00Z")).Single();
Check(corrected.Volume == 2200 && corrected.TradeCount == 70 && corrected.High == 20 && corrected.Close == 15, "correction replacement");
Check(state.FlushBars(DateTimeOffset.Parse("2026-12-04T20:05:00Z")).Length == 0, "unchanged aggregate rewritten");
state.Accept("[{\"T\":\"b\",\"S\":\"FAKEPACA\",\"t\":\"2026-12-04T20:00:00Z\"}]", "test");
Check(state.FlushBars(DateTimeOffset.Parse("2026-12-04T20:10:00Z")).Length == 0, "test bar persisted");
state.ResetBarAggregation(DateTimeOffset.Parse("2026-12-04T20:07:00Z"));
state.Accept("[{\"T\":\"b\",\"S\":\"NVDA\",\"o\":10,\"h\":12,\"l\":9,\"c\":11,\"v\":100,\"n\":5,\"vw\":10.5,\"t\":\"2026-12-04T20:08:00Z\"}]", "iex");
Check(state.FlushBars(DateTimeOffset.Parse("2026-12-04T20:15:00Z")).Length == 0, "partial reconnect bucket persisted");
await app.StopAsync();

using var receiver = new FakeReceiver();
var delivery = new WebhookService(Options.Create(new LiveOptions()), state, new FakeFactory(receiver), NullLogger<WebhookService>.Instance,
    app.Services.GetRequiredService<WebhookSubscriptions>());
var target = new WebhookTarget { Name = "test", Url = "https://receiver.example/ticker", Secret = new string('s', 32), Symbols = ["NVDA"] };
await delivery.DeliverAsync(target, [state.Get("NVDA")!, new LivePrice("iex", "MU", 20, 1, DateTimeOffset.UtcNow)], CancellationToken.None);
Check(receiver.Bodies.Count == 2 && receiver.Bodies[0] == receiver.Bodies[1] && receiver.Ids[0] == receiver.Ids[1], "stable retry event");
using (var payload = JsonDocument.Parse(receiver.Bodies[0])) Check(payload.RootElement.GetProperty("data").GetArrayLength() == 1, "symbol filter");
for (int i = 0; i < receiver.Bodies.Count; i++)
{
    string expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(target.Secret), Encoding.UTF8.GetBytes(receiver.Times[i] + "." + receiver.Bodies[i])));
    Check(receiver.Signatures[i] == expected, "HMAC signature");
}
var allTarget = new WebhookTarget { Name = "production", Url = target.Url, Secret = target.Secret };
await delivery.DeliverAsync(allTarget, [state.Get("NVDA")!, state.Get("FAKEPACA")!], CancellationToken.None);
using (var payload = JsonDocument.Parse(receiver.Bodies.Last()))
    Check(payload.RootElement.GetProperty("data").GetArrayLength() == 1
        && payload.RootElement.GetProperty("data")[0].GetProperty("symbol").GetString() == "NVDA", "FAKEPACA leaked into default production webhook");
await delivery.DeliverAsync(new WebhookTarget { Name = "test", Url = target.Url, Secret = target.Secret, Symbols = ["FAKEPACA"] },
    [state.Get("NVDA")!, state.Get("FAKEPACA")!], CancellationToken.None);
using (var payload = JsonDocument.Parse(receiver.Bodies.Last()))
    Check(payload.RootElement.GetProperty("data").GetArrayLength() == 1
        && payload.RootElement.GetProperty("data")[0].GetProperty("symbol").GetString() == "FAKEPACA", "explicit FAKEPACA webhook did not isolate test data");
Console.WriteLine("PASS: HTTP routes, history validation/pagination, CORS, storage outages, live prices, corrections, coalescing, signed webhook filtering and retries.");
await WebhookSubscriptionChecks.RunAsync();

sealed class FakeStore : IBarRepository
{
    public bool Empty, Unavailable;
    public string? LastSymbol, LastFeed;
    public Task<IReadOnlyList<FiveMinuteBar>> ReadAsync(string symbol, string feed, DateTimeOffset? from, DateTimeOffset? to, int limit, CancellationToken token)
    {
        LastSymbol = symbol; LastFeed = feed;
        if (Unavailable) throw new HttpRequestException("PRIVATE upstream response");
        return Task.FromResult<IReadOnlyList<FiveMinuteBar>>(Empty ? [] : [new FiveMinuteBar(feed, symbol, DateTimeOffset.Parse("2026-12-04T20:00:00Z"), 10, 12, 9, 11, 100, 5, 10.5m)]);
    }
    public Task SaveAsync(IReadOnlyCollection<FiveMinuteBar> bars, CancellationToken token) => Task.CompletedTask;
}
sealed class FakeFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}
sealed class FakeReceiver : HttpMessageHandler
{
    public readonly List<string> Bodies = [], Ids = [], Times = [], Signatures = [];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Bodies.Add(await request.Content!.ReadAsStringAsync(token));
        Ids.Add(request.Headers.GetValues("X-Ticker-Event-Id").Single());
        Times.Add(request.Headers.GetValues("X-Ticker-Timestamp").Single());
        Signatures.Add(request.Headers.GetValues("X-Ticker-Signature").Single());
        return new HttpResponseMessage(Bodies.Count == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NoContent);
    }
}
