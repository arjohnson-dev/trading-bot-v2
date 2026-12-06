using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Supabase:Url"] = "https://example.supabase.co",
    ["Supabase:SecretKey"] = "sb_secret_test",
    ["Alpaca:Key"] = "key",
    ["Alpaca:Secret"] = "secret"
}).Build();
using var server = new FakeServer();
using var mismatchServer = new FakeServer { Interrupt = false, BadCount = true };
try { await BackfillCommand.RunAsync(configuration, transport: mismatchServer); throw new Exception("Expected count-mismatch rejection"); }
catch (InvalidOperationException error) when (error.Message.Contains("row-count verification failed")) { }
if (mismatchServer.Completed.Count != 0) throw new Exception("Count mismatch was marked complete");
server.MissingJob = true;
try { await BackfillCommand.RunAsync(configuration, transport: server); throw new Exception("Expected missing-job rejection"); }
catch (InvalidOperationException error) when (error.Message.Contains("Creating a new import is disabled")) { }
if (server.AlpacaRequests != 0) throw new Exception("Missing job triggered a historical request");
server.MissingJob = false;
try { await BackfillCommand.RunAsync(configuration, transport: server); throw new Exception("Expected interruption"); }
catch (InvalidOperationException error) when (error.Message.Contains("HTTP 400")) { }
if (server.Completed.Count != 0) throw new Exception("Interrupted symbol was marked complete");
server.Interrupt = false;
await BackfillCommand.RunAsync(configuration, transport: server);
if (server.Completed.Count != 25 || server.Rows.Count != 50) throw new Exception("Pagination/import count failed");
int requests = server.AlpacaRequests;
await BackfillCommand.RunAsync(configuration, transport: server);
if (requests != server.AlpacaRequests) throw new Exception("Completed import fetched again");
Console.WriteLine("PASS: pagination, replay after interruption, upsert deduplication, verification, and second-run skipping.");

sealed class FakeServer : HttpMessageHandler
{
    public bool Interrupt = true;
    public bool MissingJob;
    public bool BadCount;
    public int AlpacaRequests;
    public HashSet<string> Completed = [];
    public HashSet<string> Rows = [];
    private readonly string job = JsonSerializer.Serialize(new[] { new {
        end_time = "2026-12-05T23:45:00Z", symbols = TickerCatalog.Stocks
    } });
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        string path = uri.AbsolutePath;
        var query = uri.Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2))
            .GroupBy(part => part[0]).ToDictionary(group => group.Key, group => Uri.UnescapeDataString(group.First()[1]));
        string result = "[]";
        if (uri.Host == "data.alpaca.markets")
        {
            AlpacaRequests++;
            string symbol = query["symbols"];
            if (query["timeframe"] != "5Min") throw new Exception("Backfill requested one-minute bars");
            if (symbol == "FAKEPACA") throw new Exception("Synthetic symbol requested");
            bool second = query.ContainsKey("page_token");
            if (second && Interrupt) return new HttpResponseMessage(HttpStatusCode.BadRequest);
            result = JsonSerializer.Serialize(new
            {
                bars = new Dictionary<string, object>
                {
                    [symbol] = new[] {
                new { t = second ? "2026-01-02T14:35:00Z" : "2026-01-02T14:30:00Z", o = 10.123456789m, h = 11m, l = 9m, c = 10m, v = 20L, n = 2L, vw = 10m }
            }
                },
                next_page_token = second ? null : "page2"
            });
        }
        else
        {
            if (request.Headers.Contains("Authorization") || request.Headers.GetValues("apikey").Single() != "sb_secret_test")
                throw new Exception("Incorrect secret key header");
            if (request.Method == HttpMethod.Post)
            {
                string body = await request.Content!.ReadAsStringAsync(token);
                if (path.EndsWith("backfill_jobs")) throw new Exception("Recovery must never create another job");
                else if (path.EndsWith("backfill_progress"))
                    Completed.Add(JsonDocument.Parse(body).RootElement[0].GetProperty("symbol").GetString()!);
                else foreach (var row in JsonDocument.Parse(body).RootElement.EnumerateArray())
                {
                    if (!request.Headers.GetValues("Prefer").Single().Contains("merge-duplicates")) throw new Exception("Not an upsert");
                    Rows.Add(row.GetProperty("symbol").GetString() + row.GetProperty("timestamp").GetString());
                }
            }
            else if (request.Method == HttpMethod.Head)
            {
                var count = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
                count.Content.Headers.TryAddWithoutValidation("Content-Range", BadCount ? "*/0" : "*/2");
                return count;
            }
            else if (path.EndsWith("backfill_jobs")) result = MissingJob ? "[]" : job;
            else if (Completed.Contains(query["symbol"][3..])) result = "[{\"bar_count\":2}]";
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result, Encoding.UTF8, "application/json") };
    }
}
