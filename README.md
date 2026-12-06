# Trading Bot v2

ASP.NET Core API for stock symbols and stored five-minute bars, with live Alpaca ingestion and signed outbound webhooks for personal projects.

```text
Website / other project --GET--> HTTP API --read--> Supabase five_minute_bars
Alpaca --trades--> live cache --one-second batches--> your webhook receiver
Alpaca --minute bars/corrections--> five-minute aggregation --> Supabase five_minute_bars
```

The five-minute 2026 backfill remains isolated in [tools/Backfill2026](tools/Backfill2026/README.md). Normal startup cannot execute it, and the old `--backfill-2026` argument is rejected. No backfill or gap recovery runs automatically.

The owner-requested replacement imported **1,006,349 five-minute bars** for all 25 stocks after clearing the original one-minute data. Database size fell from approximately **753 MB to 183 MB**. `FAKEPACA` remains excluded from storage.

## Start the API

Requires a .NET 10 SDK. From the repository root:

```powershell
dotnet build trading-bot-v2.sln -warnaserror
dotnet run --project trading-bot-v2/trading-bot-v2.csproj
```

The default base URL is **http://localhost:5000**. Startup serves HTTP continuously; it no longer runs a connection sample and exits. Live ingestion and outbound delivery are disabled by default, so the historical API can run on its own.

```powershell
curl.exe "http://localhost:5000/health"
curl.exe "http://localhost:5000/api/v1/tickers"
curl.exe "http://localhost:5000/api/v1/tickers/NVDA/latest"
curl.exe "http://localhost:5000/api/v1/tickers/NVDA/bars?limit=10"
```

To use another listening URL, pass `--urls http://127.0.0.1:5001` after `--`. Keep the default loopback binding for local work. When deploying, configure your hosting, HTTPS, and access controls for your personal projects. This app does not issue consumer API keys or implement user login.

## Configuration and secrets

[appsettings.json](trading-bot-v2/appsettings.json) contains nonsecret defaults. .NET user secrets override those defaults; environment variables override user secrets; command-line configuration overrides both. Environment names use double underscores, such as `Live__Enabled`.

The existing local Alpaca and Supabase secrets are reused. If setting up another machine:

```powershell
dotnet user-secrets set "Supabase:Url" "https://YOUR-PROJECT.supabase.co" --project trading-bot-v2/trading-bot-v2.csproj
dotnet user-secrets set "Supabase:SecretKey" "YOUR_BACKEND_SECRET_KEY" --project trading-bot-v2/trading-bot-v2.csproj
dotnet user-secrets set "Alpaca:Key" "YOUR_ALPACA_KEY_ID" --project trading-bot-v2/trading-bot-v2.csproj
dotnet user-secrets set "Alpaca:Secret" "YOUR_ALPACA_SECRET" --project trading-bot-v2/trading-bot-v2.csproj
```

Use a Supabase backend secret key (`sb_secret_...`) or compatible legacy service-role key. The app sends it through the `apikey` header and never returns it to API consumers. No publishable/anon key is needed in your websites. See [Supabase's key guidance](https://supabase.com/docs/guides/getting-started/api-keys).

The API reads the existing `public.five_minute_bars` schema. The schema replacement migration clears the original one-minute data and enforces five-minute timestamp alignment. Both schema migrations have already been applied to this project; do not reapply them. The replacement import remains isolated from normal app startup. Missing storage configuration yields HTTP 503 from history routes; catalog and liveness routes remain available.

For a browser project on a different origin, configure its exact origin and restart the API:

```powershell
dotnet user-secrets set "Api:AllowedOrigins:0" "http://localhost:3000" --project trading-bot-v2/trading-bot-v2.csproj
```

CORS allows configured origins to make GET requests; it is not authentication. No browser credentials or privileged keys should be included in requests.

## HTTP endpoints

All successful responses are JSON. Routes use the prefix `/api/v1`; no Swagger UI is installed.

| Method and path | Purpose |
| --- | --- |
| `GET /health` | Process liveness: `{"status":"ok"}`; does not assert upstream/storage readiness |
| `GET /api/v1/tickers` | The 25 stock symbols, separate test symbol, and supported history feeds |
| `GET /api/v1/tickers/{symbol}/bars` | Newest-first historical five-minute bars with a pagination cursor |
| `GET /api/v1/tickers/{symbol}/latest` | Most recent stored completed five-minute bar |
| `GET /api/v1/tickers/{symbol}/live` | Last trade received by the running live service |
| `GET /api/v1/webhooks/status` | Live enabled/feed/connected state and configured receiver count |

Symbols are trimmed and normalized to uppercase. Historical routes accept only the 25 production stocks. `FAKEPACA` is available through the catalog and live test feed, never production history.

### Ticker catalog

```json
{
  "symbols": ["NVDA", "MU", "AMD", "AAPL", "SPCX", "AMZN", "TSLA", "MSFT", "META", "GOOGL", "AVGO", "SNDK", "DELL", "GOOG", "INTC", "INSM", "LLY", "ORCL", "LRCX", "GEV", "MRVL", "AMAT", "PLTR", "CRWV", "NBIS"],
  "testSymbol": "FAKEPACA",
  "historyFeeds": ["sip", "iex"]
}
```

[TickerCatalog.cs](trading-bot-v2/TickerCatalog.cs) preserves a fixed November 25, 2026 snapshot of the [2026 YTD dollar-volume ranking](https://gainbot.ai/market-movers/ytd/active). It does not refresh automatically.

### Historical bars

```powershell
curl.exe "http://localhost:5000/api/v1/tickers/NVDA/bars?feed=sip&from=2026-12-04T14:30:00Z&to=2026-12-04T21:00:00Z&limit=78"
```

| Query parameter | Default | Meaning |
| --- | --- | --- |
| `feed` | `sip` | `sip` or `iex`; feeds are stored and queried separately |
| `from` | None | Inclusive lower timestamp bound, ISO 8601 with an offset |
| `to` | None | Exclusive upper timestamp bound, ISO 8601 with an offset |
| `limit` | 78 | Maximum rows, integer 1–1,000 |

`from` must precede `to` when both are supplied. Use `Z` for UTC; URL-encode `+` in positive offsets. Bounds can span any stored history; there is no automatic download when a range is empty.

Example response with illustrative prices:

```json
{
  "symbol": "NVDA",
  "feed": "sip",
  "timeframe": "5Min",
  "data": [
    {
      "feed": "sip", "symbol": "NVDA", "timestamp": "2026-12-04T20:55:00Z",
      "open": 140.25, "high": 140.60, "low": 140.10, "close": 140.45,
      "volume": 12345, "trade_count": 78, "vwap": 140.36
    }
  ],
  "nextTo": "2026-12-04T20:55:00Z"
}
```

The array is newest first. `timestamp` identifies the five-minute interval start. Prices are decimal values, `volume` is shares, and `trade_count` is the number of trades. VWAP may be null. Stored backfill prices are raw/unadjusted. There are no fabricated rows for minutes without source bars.

For the next page, keep the same symbol/feed/from/limit and set `to` to the URL-encoded `nextTo`. The exclusive upper bound avoids repeating the boundary bar. Stop when `nextTo` is null. When exactly a full final page is returned, the cursor may lead to one additional empty page; no records are lost. Reverse the returned array if your chart expects oldest-first data.

### Latest stored five-minute bar versus live price

`GET /api/v1/tickers/NVDA/latest?feed=sip` returns one bar object, without the history envelope. It is the latest **stored completed five-minute bar**, not a live quote. Its timestamp may be old after market close or an outage.

`GET /api/v1/tickers/NVDA/live` returns the latest **trade** received since the process started:

```json
{
  "connected": true,
  "data": {
    "feed": "iex", "symbol": "NVDA", "price": 140.47,
    "size": 5, "timestamp": "2026-12-04T20:59:42.123Z"
  }
}
```

`size` is that trade's size, not daily volume. `connected` describes the upstream connection; always inspect the timestamp for freshness. Cached data remains readable during reconnection and is lost on restart. Before a matching trade arrives, the live route returns 404. Responses use `Cache-Control: no-store`.

### Errors

| Status | Meaning |
| --- | --- |
| `200` | Success; history can contain an empty `data` array |
| `400` | Invalid feed, limit, date binding, or date ordering |
| `404` | Unknown symbol, unavailable latest bar, or no cached live trade |
| `503` | Historical storage is missing, unavailable, or returned an invalid response |

History storage failures return Problem Details JSON without exposing upstream response bodies or credentials. Request cancellation is propagated. Unexpected failures use the server's exception handler.

## Enable live data

```powershell
dotnet user-secrets set "Live:Enabled" "true" --project trading-bot-v2/trading-bot-v2.csproj
dotnet user-secrets set "Live:Feed" "iex" --project trading-bot-v2/trading-bot-v2.csproj
dotnet run --project trading-bot-v2/trading-bot-v2.csproj
```

Live feeds are `iex`, `sip`, or `test`. IEX is the default production choice; feed access depends on your Alpaca account. SIP history from the completed import remains available independently of live SIP entitlement. The same service subscribes to all 25 production stocks and maintains one connection, reconnecting after interruptions. Avoid running multiple processes against an account with a one-stream connection limit. See [Alpaca's stock-stream documentation](https://docs.alpaca.markets/us/docs/real-time-stock-pricing-data).

Production subscriptions include trades, source one-minute bars, and late corrections. Source minutes are aggregated in process memory into five-minute OHLCV bars; only five-minute rows are upserted into Supabase using `(feed, symbol, timestamp)`. Open/close use the first/last source minute, high/low use the extrema, volume/trade counts are summed, and VWAP is weighted by source volume. Corrections replace their source minute before recomputing the aggregate. Closed buckets are flushed with one minute of grace; source minutes are retained in memory for only one hour. Startup and reconnect intervals that were only partially observed are skipped. Live IEX bars do not overwrite historical SIP bars; query `feed=iex` to read them. Storage failures receive three attempts, then log a dropped-batch error. Disconnections and exhausted writes can leave history gaps; automatic historical recovery remains disabled.

No receiver is configured yet, as requested. Enabling the feed without receivers updates the live cache and stores production bars, but sends no outbound webhooks.

For an always-available connection test, choose `Live:Feed=test` and enable live data. Only `FAKEPACA` is subscribed, and test data is never persisted. Inspect `/api/v1/tickers/FAKEPACA/live`. Change the feed back to `iex` before production use.

## Outbound webhook layer

Webhooks are **server-to-server POST requests**. A browser does not receive a webhook directly: your other project's backend accepts the POST and can forward updates to its website through its own WebSocket/SSE connection or cache.

Receivers are trusted server configuration, not public registrations. There is no unauthenticated POST endpoint for creating destinations. The API never returns receiver URLs or signing secrets.

### Configure your future receiver

Once that project has an HTTPS endpoint, set:

```powershell
dotnet user-secrets set "Live:Targets:0:Name" "my-project" --project trading-bot-v2/trading-bot-v2.csproj
dotnet user-secrets set "Live:Targets:0:Url" "https://YOUR-PROJECT.example/webhooks/ticker" --project trading-bot-v2/trading-bot-v2.csproj
dotnet user-secrets set "Live:Targets:0:Secret" "YOUR_RANDOM_SIGNING_SECRET_AT_LEAST_32_CHARACTERS" --project trading-bot-v2/trading-bot-v2.csproj
dotnet user-secrets set "Live:Targets:0:Symbols:0" "NVDA" --project trading-bot-v2/trading-bot-v2.csproj
```

Also enable `Live:Enabled`, select the feed, and restart. Use uppercase symbols. An absent/empty `Symbols` list means all subscribed stocks; add indices 1, 2, etc. to filter more stocks. Add `Targets:1`, etc. for more receivers. Target changes require restart. HTTPS is required except for HTTP loopback development URLs. URL credentials, query strings, and fragments are rejected; redirects are not followed. Use the signing secret for verification, rather than URL tokens.

### Payload and frequency

At healthy delivery speeds, the dispatcher sends one batch each second containing the latest price for each changed symbol. It does not send every individual trade, and unchanged symbols are omitted. No POST is made for an empty batch. Example:

```json
{
  "id": "520439cf3c124a11abf62261fa0a476a",
  "type": "ticker.updated",
  "sentAt": "2026-12-04T20:59:43Z",
  "data": [
    { "feed": "iex", "symbol": "NVDA", "price": 140.47, "size": 5, "timestamp": "2026-12-04T20:59:42.123Z" }
  ]
}
```

Slow or failing receivers lengthen the effective interval; incoming trades continue to coalesce into the newest price per symbol. Memory is bounded by the watchlist rather than an unbounded tick queue. Out-of-order older trades do not replace newer cached prices.

### Signature verification

Each delivery includes:

| Header | Contents |
| --- | --- |
| `Content-Type` | `application/json; charset=utf-8` |
| `X-Ticker-Event-Id` | Same identifier as payload `id` |
| `X-Ticker-Timestamp` | Current Unix time in seconds, as a decimal string |
| `X-Ticker-Signature` | `sha256=` followed by lowercase hexadecimal HMAC-SHA256 |

The signed input is the timestamp header, a literal dot, then the **exact raw UTF-8 request body**. The HMAC key is your receiver's signing secret. Verify before parsing/re-serializing the body, use constant-time comparison, and reject timestamps outside a five-minute tolerance. Match the event-id header to the signed payload ID and deduplicate processed IDs.

A working reference receiver is included at [examples/webhook-receiver.mjs](examples/webhook-receiver.mjs). It uses Node.js 20+ built-ins, verifies signatures, enforces a body limit, checks timestamp freshness, deduplicates IDs in memory, prints accepted events, and returns HTTP 204. Copy its verification logic into your other project's backend. For a production receiver, persist deduplication and accepted events according to your application's reliability needs.

### Delivery behavior

- Any 2xx response is success.
- Network errors, five-second timeouts, HTTP 429, and 5xx responses receive up to three total attempts, with one- and two-second delays.
- Other non-2xx statuses stop delivery immediately. Redirects are not followed.
- The event ID and JSON body remain stable across retries; timestamp/signature headers refresh for each attempt.
- Return success promptly after accepting the event. A receiver can process a request before a sender timeout, so duplicates are possible.
- After exhausted attempts, the batch is logged and dropped. Delivery is best-effort, with no persistent outbox, restart replay, or exactly-once guarantee.

`GET /api/v1/webhooks/status` returns enabled/feed/connected state, receiver count, one-second interval, and `delivery: "best-effort"`. It is connection/configuration status, not a delivery audit log.

## Website example: read stored prices

After configuring your website's CORS origin, this uses the actual historical API. No credentials are sent from the browser:

```html
<div id="ticker" role="status">Loading…</div>
<script type="module">
  const api = 'http://localhost:5000'; // Use your HTTPS API URL when deployed.
  const output = document.querySelector('#ticker');
  async function poll() {
    try {
      const response = await fetch(`${api}/api/v1/tickers/NVDA/latest?feed=sip`, {
        signal: AbortSignal.timeout(10000), cache: 'no-store'
      });
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      const bar = await response.json();
      output.textContent = `${bar.symbol}: $${Number(bar.close).toFixed(2)} · ${new Date(bar.timestamp).toLocaleString()} · ${bar.feed}`;
    } catch { output.textContent = 'Price unavailable'; }
    setTimeout(poll, 60000);
  }
  poll();
</script>
```

This polls stored completed five-minute bars, not webhook prices. Your webhook receiver can provide a separate browser-facing live path in the other project.

## Checks and local live smoke test

```powershell
dotnet build trading-bot-v2.sln -warnaserror
dotnet format trading-bot-v2.sln --verify-no-changes --no-restore
dotnet run --project tests/ApiChecks/ApiChecks.csproj
dotnet run --project tests/BackfillChecks/BackfillChecks.csproj
```

`ApiChecks` hosts the real routes with fake storage and verifies validation, pagination, CORS, outages, live coalescing, corrections, webhook filtering/signatures/retries. `BackfillChecks` uses fake HTTP only and never runs a real import.

With your existing Alpaca secrets and Node.js installed, this smoke test launches temporary loopback sender/receiver processes, connects to the real test feed, verifies a signed delivery, checks the live cache, and shuts both processes down:

```powershell
pwsh -NoProfile -File tests/LiveSmoke.ps1
```

It uses ports 5099 and 5138, a temporary signing secret passed through process environments, and `FAKEPACA` only. It does not write production bars or change your saved receiver configuration. Stop other test-feed connections first.

Additional CLI commands:

```powershell
dotnet run --project trading-bot-v2/trading-bot-v2.csproj -- --list-tickers
dotnet run --project trading-bot-v2/trading-bot-v2.csproj -- --test-connection
```

The second command runs a bounded, single-trade `FAKEPACA` connection check and exits. XML IntelliSense documentation remains enabled for public C# APIs.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| History returns 503 | Supabase URL/backend key, table permissions, and existing schema |
| Live returns 404 | Live is disabled, wrong feed/symbol, or no trade has arrived since startup |
| No weekend production updates | Use the test feed to exercise delivery outside market hours |
| Live connected is false | Alpaca credentials, feed entitlement, logs, and account connection limits |
| History is SIP but live is IEX | Expected defaults; each response carries its feed and storage keeps them separate |
| No webhooks | Enable live ingestion and configure a receiver; zero configured receivers means no outbound requests |
| Receiver returns 401 | Same secret on both sides, raw bytes preserved, timestamp tolerance and clock synchronization |
| Browser fails while curl works | Configure the browser's exact origin and use HTTPS consistently |
| Gaps after outage | Live persistence is bounded-retry; the archived historical import never runs automatically |

## Project layout

| Path | Responsibility |
| --- | --- |
| [ApiApplication.cs](trading-bot-v2/Api/ApiApplication.cs) | HTTP host, validation, CORS, and routes |
| [SupabaseBarRepository.cs](trading-bot-v2/Api/SupabaseBarRepository.cs) | Stored history reads and live-bar upserts |
| [MarketDataService.cs](trading-bot-v2/Live/MarketDataService.cs) | Live connection, reconnects, and production-bar persistence |
| [LiveState.cs](trading-bot-v2/Live/LiveState.cs) | Latest-price cache and bounded batch coalescing |
| [WebhookService.cs](trading-bot-v2/Live/WebhookService.cs) | Signed outbound delivery and retries |
| [tools/Backfill2026](tools/Backfill2026/README.md) | Archived, disabled-by-default recovery tool |
