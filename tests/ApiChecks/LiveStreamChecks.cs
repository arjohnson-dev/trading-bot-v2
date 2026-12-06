using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

static class LiveStreamChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static async Task RunAsync()
    {
        await using var app = ApiApplication.Build([], builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Live:Enabled"] = "false",
                ["Live:Feed"] = "iex",
                ["Live:TestEnabled"] = "false"
            });
        });
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var state = app.Services.GetRequiredService<LiveState>();
        const string route = "/api/v1/tickers/stream";
        foreach (string query in new[] { "symbols=INVALID", "symbols=NVDA,,AAPL", "symbols=" + new string('x', 257) })
        {
            using var invalid = await http.GetAsync(route + "?" + query);
            Check(invalid.StatusCode == HttpStatusCode.BadRequest, "invalid stream filter accepted");
        }
        using (var invalid = await http.GetAsync("/api/v1/tickers/test/stream?symbols=NVDA"))
            Check(invalid.StatusCode == HttpStatusCode.BadRequest, "production symbol accepted on test stream");

        using (var idle = await http.GetAsync("/api/v1/tickers/test/stream", HttpCompletionOption.ResponseHeadersRead))
        using (var reader = new StreamReader(await idle.Content.ReadAsStreamAsync()))
        using (var idleStatus = await ReadEventAsync(reader, "status"))
            Check(!idleStatus.RootElement.GetProperty("testConnected").GetBoolean(), "empty cache did not immediately open with upstream status");

        state.Accept("[{\"T\":\"t\",\"S\":\"FAKEPACA\",\"p\":100,\"s\":1,\"t\":\"2026-12-06T14:00:00Z\"}]", "test");
        state.Accept("[{\"T\":\"t\",\"S\":\"NVDA\",\"p\":200,\"s\":1,\"t\":\"2026-12-06T14:00:00Z\"}]", "iex");
        state.TestConnected = true;
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/tickers/test/stream");
        request.Headers.Add("Origin", "https://frontend-only.example");
        using var first = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using var second = await http.GetAsync(route + "?symbols=fakepaca", HttpCompletionOption.ResponseHeadersRead);
        Check(first.StatusCode == HttpStatusCode.OK && first.Content.Headers.ContentType?.MediaType == "text/event-stream", "stream response is not SSE");
        Check(first.Headers.GetValues("Access-Control-Allow-Origin").Single() == "*" && !first.Headers.Contains("Access-Control-Allow-Credentials"), "stream is not public to frontend origins");
        Check(first.Headers.CacheControl?.NoCache == true, "stream caching was not disabled");
        using var firstReader = new StreamReader(await first.Content.ReadAsStreamAsync());
        using var secondReader = new StreamReader(await second.Content.ReadAsStreamAsync());
        using var status = await ReadEventAsync(firstReader, "status");
        Check(status.RootElement.GetProperty("testConnected").GetBoolean(), "test stream did not report upstream status");
        using var initialA = await ReadEventAsync(firstReader, "ticker.updated");
        using var initialB = await ReadEventAsync(secondReader, "ticker.updated");
        Check(initialA.RootElement.GetProperty("data").GetArrayLength() == 1
            && initialA.RootElement.GetProperty("data")[0].GetProperty("symbol").GetString() == "FAKEPACA", "test snapshot leaked production data");
        Check(initialB.RootElement.GetProperty("data")[0].GetProperty("price").GetDecimal() == 100, "second listener lost initial snapshot");
        Check(state.ReadSnapshot().Prices.Length == 2, "observers consumed the shared latest-price cache");

        state.Accept("[{\"T\":\"t\",\"S\":\"FAKEPACA\",\"p\":101,\"s\":2,\"t\":\"2026-12-06T14:00:01Z\"}]", "test");
        state.Accept("[{\"T\":\"t\",\"S\":\"FAKEPACA\",\"p\":102,\"s\":3,\"t\":\"2026-12-06T14:00:02Z\"}]", "test");
        using var updateA = await ReadEventAsync(firstReader, "ticker.updated");
        using var updateB = await ReadEventAsync(secondReader, "ticker.updated");
        Check(updateA.RootElement.GetProperty("data")[0].GetProperty("price").GetDecimal() == 102
            && updateB.RootElement.GetProperty("data")[0].GetProperty("price").GetDecimal() == 102, "listeners did not independently receive coalesced changes");
        Check(updateA.RootElement.GetProperty("id").GetString() == updateB.RootElement.GetProperty("id").GetString(),
            "observers did not receive the same publisher event");
        state.TestConnected = false;
        using var disconnected = await ReadEventAsync(firstReader, "status");
        Check(!disconnected.RootElement.GetProperty("testConnected").GetBoolean(), "upstream disconnection did not reach browser");
        using (var production = await http.GetAsync(route, HttpCompletionOption.ResponseHeadersRead))
        using (var reader = new StreamReader(await production.Content.ReadAsStreamAsync()))
        using (var snapshot = await ReadEventAsync(reader, "ticker.updated"))
            Check(snapshot.RootElement.GetProperty("data").GetArrayLength() == 1
                && snapshot.RootElement.GetProperty("data")[0].GetProperty("symbol").GetString() == "NVDA", "default browser stream included FAKEPACA");
        first.Dispose(); second.Dispose();
        using (var reconnected = await http.GetAsync("/api/v1/tickers/test/stream", HttpCompletionOption.ResponseHeadersRead))
        using (var reader = new StreamReader(await reconnected.Content.ReadAsStreamAsync()))
        using (var snapshot = await ReadEventAsync(reader, "ticker.updated"))
            Check(snapshot.RootElement.GetProperty("data")[0].GetProperty("price").GetDecimal() == 102, "reconnect did not receive latest cached snapshot");
        state.Accept("[{\"T\":\"t\",\"S\":\"AAPL\",\"p\":300,\"s\":1,\"t\":\"2026-12-06T14:00:00Z\"}]", "iex");
        using (var single = await http.GetAsync(route + "?symbols=NVDA", HttpCompletionOption.ResponseHeadersRead))
        using (var subset = await http.GetAsync(route + "?symbols=NVDA,AAPL", HttpCompletionOption.ResponseHeadersRead))
        using (var singleReader = new StreamReader(await single.Content.ReadAsStreamAsync()))
        using (var subsetReader = new StreamReader(await subset.Content.ReadAsStreamAsync()))
        using (var singleEvent = await ReadEventAsync(singleReader, "ticker.updated"))
        using (var subsetEvent = await ReadEventAsync(subsetReader, "ticker.updated"))
        {
            Check(singleEvent.RootElement.GetProperty("data").GetArrayLength() == 1
                && singleEvent.RootElement.GetProperty("data")[0].GetProperty("symbol").GetString() == "NVDA", "single-symbol observer received other symbols");
            var selected = subsetEvent.RootElement.GetProperty("data").EnumerateArray().Select(price => price.GetProperty("symbol").GetString()).ToArray();
            Check(selected.SequenceEqual(new[] { "AAPL", "NVDA" }), "multi-symbol observer received unexpected symbols");
        }
        firstReader.Dispose(); secondReader.Dispose();
        foreach (string obsolete in new[] { "/api/v1/webhooks/status", "/api/v1/webhooks/subscriptions" })
        {
            using var response = await http.GetAsync(obsolete);
            Check(response.StatusCode == HttpStatusCode.NotFound, "obsolete callback endpoint still exists");
        }
        await CheckNoListenerCapAsync(http);
        await CheckObserverLifecycleAsync();
        await app.StopAsync();
        Console.WriteLine("PASS: shared observer broadcasts, single/multi-symbol filters, 105 simultaneous public listeners, snapshots, reconnect and observer cleanup.");
    }

    private static async Task CheckNoListenerCapAsync(HttpClient http)
    {
        var connections = new List<HttpResponseMessage>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            for (int listener = 0; listener < 105; listener++)
            {
                var response = await http.GetAsync("/api/v1/tickers/test/stream", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                connections.Add(response);
                Check(response.StatusCode == HttpStatusCode.OK, "listener was denied by a remaining connection cap");
            }
            using var status = JsonDocument.Parse(await http.GetStringAsync("/api/v1/stream/status", timeout.Token));
            Check(status.RootElement.GetProperty("listenerCount").GetInt32() >= 105, "observers were not registered with the shared publisher");
        }
        finally { foreach (var response in connections) response.Dispose(); }
        for (int attempt = 0; attempt < 50; attempt++)
        {
            using var status = JsonDocument.Parse(await http.GetStringAsync("/api/v1/stream/status"));
            if (status.RootElement.GetProperty("listenerCount").GetInt32() == 0) return;
            await Task.Delay(100);
        }
        throw new Exception("Disconnected HTTP observers were not removed from the publisher");
    }

    private static async Task CheckObserverLifecycleAsync()
    {
        var state = new LiveState();
        using var publisher = new LivePricePublisher(state);
        await publisher.StartAsync(CancellationToken.None);
        using var first = publisher.Subscribe();
        using var slow = publisher.Subscribe();
        await first.Reader.ReadAsync();
        await slow.Reader.ReadAsync();
        state.Accept("[{\"T\":\"t\",\"S\":\"NVDA\",\"p\":1,\"s\":1,\"t\":\"2026-12-06T14:00:00Z\"}]", "iex");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await first.Reader.ReadAsync(timeout.Token);
        state.Accept("[{\"T\":\"t\",\"S\":\"AAPL\",\"p\":2,\"s\":1,\"t\":\"2026-12-06T14:00:01Z\"}]", "iex");
        var latest = await first.Reader.ReadAsync(timeout.Token);
        var slowLatest = await slow.Reader.ReadAsync(timeout.Token);
        Check(latest.Id == slowLatest.Id && slowLatest.Snapshot.Prices.Length == 2,
            "slow observer lost a symbol update or blocked another observer");
        first.Dispose(); first.Dispose(); slow.Dispose();
        Check(publisher.ListenerCount == 0, "disposed observers leaked or unsubscribe was not idempotent");
        await publisher.StopAsync(CancellationToken.None);
    }

    private static async Task<JsonDocument> ReadEventAsync(StreamReader reader, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string eventType = "message";
        var data = new List<string>();
        while (true)
        {
            string? line = await reader.ReadLineAsync(timeout.Token);
            if (line is null) throw new Exception("SSE connection ended unexpectedly");
            if (line.StartsWith("event:")) eventType = line[6..].Trim();
            if (line.StartsWith("data:")) data.Add(line[5..].TrimStart());
            if (line.Length != 0) continue;
            if (eventType == expected && data.Count > 0) return JsonDocument.Parse(string.Join('\n', data));
            eventType = "message";
            data.Clear();
        }
    }
}
