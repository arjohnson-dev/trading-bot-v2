using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

static class WebhookSubscriptionChecks
{
    private const string Secret = "subscription-test-secret-at-least-32-characters";
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static async Task RunAsync()
    {
        foreach (string address in new[] { "0.0.0.0", "10.1.2.3", "127.0.0.1", "100.100.100.200", "169.254.169.254",
            "172.16.0.1", "192.168.1.1", "192.0.0.1", "192.88.99.1", "198.19.0.1", "224.0.0.1", "255.255.255.255",
            "::1", "::", "fc00::1", "fe80::1", "::ffff:127.0.0.1", "2001:db8::1", "2002:7f00:1::1", "3fff::1" })
            Check(!PublicWebhookDestination.IsPublicAddress(IPAddress.Parse(address)), "unsafe address accepted: " + address);
        foreach (string address in new[] { "1.1.1.1", "8.8.8.8", "2606:4700:4700::1111" })
            Check(PublicWebhookDestination.IsPublicAddress(IPAddress.Parse(address)), "public address rejected");
        using (var handler = PublicWebhookDestination.CreateHandler())
        using (var blockedClient = new HttpClient(handler))
        {
            Check(!handler.AllowAutoRedirect && !handler.UseProxy, "public transport permits redirects or proxy bypass");
            try { await blockedClient.GetAsync("https://127.0.0.1/"); throw new Exception("private connection was attempted"); }
            catch (HttpRequestException error) { Check(error.ToString().Contains("resolve only to public"), "connection guard did not block private IP"); }
        }

        var store = new MemorySubscriptions();
        using var receiver = new PublicReceiver();
        var factory = new SubscriptionFactory(receiver);
        await using var app = ApiApplication.Build([], builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Live:Enabled"] = "false", ["Live:TestEnabled"] = "false" });
            builder.Services.AddSingleton<IWebhookSubscriptionStore>(store);
            builder.Services.AddSingleton<IHttpClientFactory>(factory);
        });
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string path = "/api/v1/webhooks/subscriptions";
        using (var preflight = new HttpRequestMessage(HttpMethod.Options, path))
        {
            preflight.Headers.Add("Origin", "https://any-project.example");
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            preflight.Headers.Add("Access-Control-Request-Headers", "content-type");
            using var response = await http.SendAsync(preflight);
            Check(response.IsSuccessStatusCode && response.Headers.GetValues("Access-Control-Allow-Origin").Single() == "*",
                "public browser registration requires a configured CORS origin");
            Check(!response.Headers.Contains("Access-Control-Allow-Credentials"), "public subscription CORS enabled browser credentials");
        }
        var registration = new { url = "https://subscriber.example/webhooks/ticker", secret = Secret, name = "my-project", symbols = new[] { "nvda", "NVDA" } };
        using var accepted = await http.PostAsJsonAsync(path, registration);
        Check(accepted.StatusCode == HttpStatusCode.Created, "public registration failed: " + await accepted.Content.ReadAsStringAsync());
        using var receipt = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
        Guid id = receipt.RootElement.GetProperty("id").GetGuid();
        string deletionToken = receipt.RootElement.GetProperty("deletionToken").GetString()!;
        Check(accepted.Headers.CacheControl?.NoStore == true && deletionToken.Length == 64, "registration receipt protection");
        Check(store.Rows.Single().Symbols.SequenceEqual(new[] { "NVDA" }) && store.Rows.Single().DeletionTokenHash != deletionToken, "normalization or deletion token hashing");
        Check(receiver.Deliveries == 0 && !factory.Names.Contains("public-webhooks"), "registration attempted an outbound verification challenge");

        using (var duplicate = await http.PostAsJsonAsync(path, registration)) Check(duplicate.StatusCode == HttpStatusCode.Conflict, "duplicate URL overwritten");
        Check(receiver.Deliveries == 0 && store.Rows.Count == 1, "duplicate registration changed receiver");
        foreach (string url in new[] { "http://receiver.example/", "https://127.0.0.1/", "https://2130706433/", "https://[::1]/",
            "https://[::ffff:127.0.0.1]/", "https://receiver.example:8443/", "https://user:pass@receiver.example/", "https://receiver.example/?token=x" })
        {
            using var invalid = await http.PostAsJsonAsync(path, new { url, secret = Secret });
            Check(invalid.StatusCode == HttpStatusCode.BadRequest, "unsafe URL not rejected: " + url);
        }
        using (var invalid = await http.PostAsJsonAsync(path, new { url = "https://receiver.example/", secret = "short" }))
            Check(invalid.StatusCode == HttpStatusCode.BadRequest, "short signing secret accepted");
        using (var invalid = await http.PostAsJsonAsync(path, new { url = "https://receiver.example/", secret = Secret, symbols = new[] { "INVALID" } }))
            Check(invalid.StatusCode == HttpStatusCode.BadRequest, "unknown symbol accepted");
        store.Unavailable = true;
        using (var outage = await http.PostAsJsonAsync(path, new { url = "https://outage.example/", secret = Secret }))
        {
            Check(outage.StatusCode == HttpStatusCode.ServiceUnavailable, "subscription outage not surfaced");
            Check(!(await outage.Content.ReadAsStringAsync()).Contains("PRIVATE"), "storage details leaked");
        }
        store.Unavailable = false;

        // A fresh registry reads the persisted registration, independent of the registering process's cache.
        using var restarted = new WebhookSubscriptions(store, NullLogger<WebhookSubscriptions>.Instance);
        Check((await restarted.GetTargetsAsync(CancellationToken.None)).Single().PublicOnly, "persisted subscription did not survive registry restart");
        var state = new LiveState();
        state.Accept("[{\"T\":\"t\",\"S\":\"NVDA\",\"p\":123,\"s\":1,\"t\":\"2026-12-06T14:00:00Z\"}]", "iex");
        using (var worker = new WebhookService(Options.Create(new LiveOptions { Enabled = true }), state,
            factory, NullLogger<WebhookService>.Instance, restarted))
        {
            await worker.StartAsync(CancellationToken.None);
            for (int attempt = 0; attempt < 30 && receiver.Deliveries == 0; attempt++) await Task.Delay(100);
            await worker.StopAsync(CancellationToken.None);
        }
        Check(receiver.Deliveries == 1, "dynamic delivery failed with zero configured targets");
        Check(factory.Names.Contains("public-webhooks") && !factory.Names.Contains("webhooks"), "dynamic delivery bypassed public-only transport");

        string status = await http.GetStringAsync("/api/v1/webhooks/status");
        using (var parsed = JsonDocument.Parse(status)) Check(parsed.RootElement.GetProperty("registeredReceiverCount").GetInt32() == 1, "registered receiver count");
        Check(!status.Contains(Secret) && !status.Contains("subscriber.example") && !status.Contains(deletionToken), "public status leaked receiver secrets");
        Check((await http.GetAsync(path)).StatusCode == HttpStatusCode.MethodNotAllowed, "public subscription listing exposed");
        using (var missing = await http.DeleteAsync(path + "/" + id)) Check(missing.StatusCode == HttpStatusCode.NotFound, "anonymous removal accepted");
        using (var request = new HttpRequestMessage(HttpMethod.Delete, path + "/" + id))
        {
            request.Headers.Add("X-Subscription-Token", new string('a', 64));
            using var wrong = await http.SendAsync(request);
            Check(wrong.StatusCode == HttpStatusCode.NotFound && store.Rows.Count == 1, "wrong deletion token accepted");
        }
        using (var request = new HttpRequestMessage(HttpMethod.Delete, path + "/" + id))
        {
            request.Headers.Add("X-Subscription-Token", deletionToken);
            using var deleted = await http.SendAsync(request);
            Check(deleted.StatusCode == HttpStatusCode.NoContent && store.Rows.Count == 0, "subscriber could not unsubscribe");
        }
        using (var oversized = await http.PostAsync(path, new StringContent(JsonSerializer.Serialize(new { name = new string('x', 20000) }), Encoding.UTF8, "application/json")))
            Check(oversized.StatusCode == HttpStatusCode.RequestEntityTooLarge, "registration request body unbounded");
        const string testPath = "/api/v1/webhooks/test/subscriptions";
        using (var rejected = await http.PostAsJsonAsync(testPath, registration))
            Check(rejected.StatusCode == HttpStatusCode.BadRequest, "test subscription accepted production symbols");
        using (var testRegistration = await http.PostAsJsonAsync(testPath, new { url = "https://test-receiver.example/ticker" }))
        {
            Check(testRegistration.StatusCode == HttpStatusCode.Created, "test subscription endpoint failed");
            Check(store.Rows.Single().Symbols.SequenceEqual(new[] { "FAKEPACA" }), "test subscription was not pinned to FAKEPACA");
            Check(store.Rows.Single().Secret is null, "URL-only test subscription unexpectedly requires a signing secret");
            state.Accept("[{\"T\":\"t\",\"S\":\"FAKEPACA\",\"p\":100,\"s\":1,\"t\":\"2026-12-06T14:00:00Z\"}]", "test");
            using var testRegistry = new WebhookSubscriptions(store, NullLogger<WebhookSubscriptions>.Instance);
            using var worker = new WebhookService(Options.Create(new LiveOptions { Enabled = false, TestEnabled = true, Feed = "iex" }),
                state, factory, NullLogger<WebhookService>.Instance, testRegistry);
            await worker.StartAsync(CancellationToken.None);
            for (int attempt = 0; attempt < 30 && receiver.Deliveries < 2; attempt++) await Task.Delay(100);
            await worker.StopAsync(CancellationToken.None);
            Check(receiver.Deliveries == 2, "test-only stream did not dispatch when primary live ingestion was disabled");
            Check(receiver.UnsignedDeliveries == 1, "URL-only receiver did not receive an unsigned webhook");
            using var lastDelivery = JsonDocument.Parse(receiver.LastBody);
            Check(lastDelivery.RootElement.GetProperty("data")[0].GetProperty("symbol").GetString() == "FAKEPACA", "test receiver got production data");
            using var testReceipt = JsonDocument.Parse(await testRegistration.Content.ReadAsStringAsync());
            using var delete = new HttpRequestMessage(HttpMethod.Delete, path + "/" + testReceipt.RootElement.GetProperty("id").GetGuid());
            delete.Headers.Add("X-Subscription-Token", testReceipt.RootElement.GetProperty("deletionToken").GetString());
            using var deleted = await http.SendAsync(delete);
            Check(deleted.StatusCode == HttpStatusCode.NoContent, "could not remove public test subscription");
        }
        using (var publicRegistration = await http.PostAsJsonAsync(path, new { url = "https://public-receiver.example/ticker" }))
        {
            Check(publicRegistration.StatusCode == HttpStatusCode.Created && store.Rows.Single().Secret is null
                && store.Rows.Single().Symbols.Length == 0, "normal URL-only subscription failed");
            using var registry = new WebhookSubscriptions(store, NullLogger<WebhookSubscriptions>.Instance);
            using var worker = new WebhookService(Options.Create(new LiveOptions()), state, factory, NullLogger<WebhookService>.Instance, registry);
            await worker.DeliverAsync((await registry.GetTargetsAsync(CancellationToken.None)).Single(),
                [new LivePrice("iex", "NVDA", 123, 1, DateTimeOffset.UtcNow)], CancellationToken.None);
            Check(receiver.UnsignedDeliveries == 2, "public production receiver did not receive unsigned data");
        }
        bool limited = false;
        for (int attempt = 0; attempt < 31; attempt++)
        {
            using var response = await http.DeleteAsync(path + "/" + Guid.NewGuid());
            if (response.StatusCode == HttpStatusCode.TooManyRequests) { limited = true; break; }
        }
        Check(limited, "public subscription endpoint has no rate limit");
        await app.StopAsync();
        await CheckStorageApiAsync();
        Console.WriteLine("PASS: URL-only registration without challenges, optional signed delivery, public unsigned production/test webhooks, persistence, private-address rejection, unsubscribe and request/rate limits.");
    }

    private static async Task CheckStorageApiAsync()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Supabase:Url"] = "https://storage.example/",
            ["Supabase:SecretKey"] = "backend-test-key"
        }).Build();
        var row = new WebhookSubscription(Guid.NewGuid(), 0, "stored", "https://receiver.example/", Secret, ["NVDA"], new string('a', 64));
        using var handler = new StorageHandler(row);
        using var client = new HttpClient(handler);
        var storage = new SupabaseWebhookSubscriptionStore(client, configuration);
        Check((await storage.ReadAsync(CancellationToken.None)).Single().Secret == Secret, "persisted subscription JSON not read correctly");
        Check(await storage.InsertAsync(row, CancellationToken.None), "storage insert failed");
        handler.Conflict = true;
        Check(!await storage.InsertAsync(row, CancellationToken.None), "storage conflict overwritten");
        Check(await storage.DeleteAsync(row.Id, row.DeletionTokenHash, CancellationToken.None), "storage deletion response not parsed");
        using var publicHandler = new StorageHandler(row with { Secret = null });
        using var publicClient = new HttpClient(publicHandler);
        var publicStorage = new SupabaseWebhookSubscriptionStore(publicClient, configuration);
        Check((await publicStorage.ReadAsync(CancellationToken.None)).Single().ToTarget().Secret == "", "unsigned storage row could not be read");
        Check(await publicStorage.InsertAsync(row with { Secret = null }, CancellationToken.None), "unsigned row could not be inserted");
    }

    private sealed class StorageHandler(WebhookSubscription row) : HttpMessageHandler
    {
        public bool Conflict;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.RequestUri!.Host == "storage.example" && request.RequestUri.AbsolutePath == "/rest/v1/webhook_subscriptions", "incorrect subscription storage route");
            Check(request.Headers.GetValues("apikey").Single() == "backend-test-key", "missing backend storage key");
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { row }) };
            if (request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Check(body.RootElement.GetProperty("deletion_token_hash").GetString() == row.DeletionTokenHash, "deletion hash not persisted");
                Check(!request.RequestUri.Query.Contains("on_conflict"), "anonymous registration can overwrite stored receiver");
                return new(Conflict ? HttpStatusCode.Conflict : HttpStatusCode.Created);
            }
            Check(request.Method == HttpMethod.Delete && request.RequestUri.Query.Contains("id=eq." + row.Id)
                && request.RequestUri.Query.Contains("deletion_token_hash=eq." + row.DeletionTokenHash), "storage deletion not scoped to token and ID");
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new { row.Id } }) };
        }
    }

    private sealed class MemorySubscriptions : IWebhookSubscriptionStore
    {
        public readonly List<WebhookSubscription> Rows = [];
        public bool Unavailable;
        public Task<WebhookSubscription[]> ReadAsync(CancellationToken token) => Unavailable
            ? throw new HttpRequestException("PRIVATE storage error") : Task.FromResult(Rows.ToArray());
        public Task<bool> InsertAsync(WebhookSubscription row, CancellationToken token)
        {
            if (Rows.Any(existing => existing.Url == row.Url || existing.Slot == row.Slot)) return Task.FromResult(false);
            Rows.Add(row);
            return Task.FromResult(true);
        }
        public Task<bool> DeleteAsync(Guid id, string hash, CancellationToken token) =>
            Task.FromResult(Rows.RemoveAll(row => row.Id == id && row.DeletionTokenHash == hash) == 1);
    }

    private sealed class SubscriptionFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public readonly List<string> Names = [];
        public HttpClient CreateClient(string name) { Names.Add(name); return new(handler, disposeHandler: false); }
    }

    private sealed class PublicReceiver : HttpMessageHandler
    {
        public int Deliveries, UnsignedDeliveries;
        public string LastBody = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            LastBody = await request.Content!.ReadAsStringAsync(token);
            string timestamp = request.Headers.GetValues("X-Ticker-Timestamp").Single();
            if (request.Headers.TryGetValues("X-Ticker-Signature", out var signatures))
                Check(signatures.Single() == "sha256=" + WebhookSignature.Compute(Secret, timestamp, LastBody), "invalid optional subscription delivery signature");
            else Interlocked.Increment(ref UnsignedDeliveries);
            using var payload = JsonDocument.Parse(LastBody);
            Check(payload.RootElement.GetProperty("type").GetString() == "ticker.updated", "receiver was sent an unnecessary verification challenge");
            Interlocked.Increment(ref Deliveries);
            return new(HttpStatusCode.NoContent);
        }
    }
}
