# Trading Bot v2

ASP.NET Core API for stock symbols and stored five-minute bars, with live Alpaca ingestion and signed outbound webhooks for personal projects.

Application source lives in `src/api`, with verification projects in `tests` and standalone utilities in `tools`.

```text
Website / other project --GET--> HTTP API --read--> Supabase five_minute_bars
Alpaca --trades--> live cache --one-second batches--> your webhook receiver
Alpaca --minute bars/corrections--> five-minute aggregation --> Supabase five_minute_bars
```

The five-minute 2026 backfill remains isolated in [tools/Backfill2026](tools/Backfill2026/README.md). Normal startup cannot execute it, and the old `--backfill-2026` argument is rejected. No backfill or gap recovery runs automatically.

The replacement import completed on December 5, 2026 with **1,006,349 five-minute bars** for all 25 stocks after clearing the original one-minute data. Database size at verification fell from approximately **753 MB to 183 MB**. These are snapshots of that import, not fixed limits. `FAKEPACA` remains excluded from storage.

The import covers 2026 year-to-date: January 1, 2026 at `00:00:00Z` through the exclusive cutoff `2026-12-06T00:35:00Z` (December 5 at 7:35 PM in America/Indianapolis). It contains available source bars within that window, not future data for the remainder of 2026. Live collection can append rows afterward; rows are not automatically expired and no database-size cap is enforced by the application.

## Start the API

Requires a .NET 10 SDK. From the repository root:

```powershell
dotnet build trading-bot-v2.sln -warnaserror
dotnet run --project src/api/api.csproj
```

The default base URL is **http://localhost:5000**. Startup serves HTTP continuously; it no longer runs a connection sample and exits. Live ingestion and outbound delivery are disabled by default, so the historical API can run on its own.

```powershell
curl.exe "http://localhost:5000/health"
curl.exe "http://localhost:5000/api/v1/tickers"
curl.exe "http://localhost:5000/api/v1/tickers/NVDA/latest"
curl.exe "http://localhost:5000/api/v1/tickers/NVDA/bars?limit=10"
```

To use another listening URL:

```powershell
dotnet run --project src/api/api.csproj -- --urls http://127.0.0.1:5001
```

Keep the default loopback binding for local work. When deploying, configure your hosting, HTTPS, and access controls for your personal projects. This app does not issue consumer API keys or implement user login.

## Deploy to Railway

The root [Dockerfile](Dockerfile) builds only `src/api` with .NET 10 and runs it as a non-root user. It listens on `0.0.0.0` using Railway's `PORT` variable, falling back to port 8080. Railway terminates public HTTPS; the container serves HTTP internally. [.dockerignore](.dockerignore) excludes local build output and secret files.

1. Commit and push these files to your GitHub repository, then create a Railway project from that repository. Keep the service root at the repository root (`/`) so Railway finds the Dockerfile. Leave custom build and start commands empty.
2. In the service's **Variables**, add `Supabase__Url` and `Supabase__SecretKey` with the same values used by your local API. Local .NET user secrets are not uploaded. Leave `Live__Enabled=false` for the first deployment.
3. In the service settings, set the healthcheck path to `/health`, keep one replica in one region, and disable Serverless/app sleeping for continuous live collection. Use the On Failure restart policy. `/health` confirms process liveness; it does not verify storage or the live feed.
4. Deploy, then use **Settings → Networking → Generate Domain** to create a public HTTPS address. If asked for a target port, use Railway's `PORT` value, or 8080 when no `PORT` is set.
5. Verify `/health`, `/api/v1/tickers`, and `/api/v1/tickers/NVDA/latest?feed=sip` on that address. A 503 on history means storage configuration/access needs attention; a 404 means no matching stored bar exists.
6. Set `Api__AllowedOrigins__0` to your external website's exact origin if its browser calls this API. Use further numbered entries for additional origins, and apply/redeploy the variable changes. Point the website at your Railway HTTPS address.

For live ingestion, add `Alpaca__Key`, `Alpaca__Secret`, `Live__Enabled=true`, and `Live__Feed=iex`, then redeploy. Stop your local live collector before enabling Railway to avoid competing Alpaca connections. Keep one live instance; rolling deployments can briefly overlap connections, and the service retries after interruptions. Check `/api/v1/webhooks/status` and the service logs after deployment. Webhook receivers use the same configuration as below, with environment names such as `Live__Targets__0__Url` and `Live__Targets__0__Secret`.

No database volume, migration command, or backfill command is required for this deployment. Live aggregation/cache state is in memory and resets on restart; the service does not automatically recover gaps. The API has no consumer authentication, so configure access controls if its public endpoints should be private.

See Railway's [Dockerfile deployment](https://docs.railway.com/builds/dockerfiles), [public HTTPS networking](https://docs.railway.com/networking/public-networking), and [healthcheck](https://docs.railway.com/deployments/healthchecks) documentation.

## Configuration and secrets

[appsettings.json](src/api/appsettings.json) contains nonsecret defaults. For the HTTP host, .NET user secrets override those defaults; environment variables override user secrets; command-line configuration overrides both. Environment names use double underscores, such as `Live__Enabled`. The host loads settings from the compiled/published output directory, where the build copies `appsettings.json`.

| Setting | Default | Used for |
| --- | --- | --- |
| `Urls` | `http://localhost:5000` | Listening address |
| `Supabase:Url` | Unset | HTTPS project root URL for history and live-bar persistence |
| `Supabase:SecretKey` | Unset | Server-side Data API access |
| `Alpaca:Key`, `Alpaca:Secret` | Unset | Required when live ingestion is enabled |
| `Live:Enabled` | `false` | Enable upstream connection and production-bar persistence |
| `Live:Feed` | `iex` | `iex`, `sip`, or `test` |
| `Live:Targets` | Empty array | Outbound receiver configurations |
| `Api:AllowedOrigins` | Empty array | Exact browser origins allowed by CORS |

Invalid live feed settings, missing Alpaca credentials when enabling live ingestion, and invalid receiver configurations prevent startup with a configuration error. Historical storage configuration is checked when used; it does not prevent catalog/liveness startup.

The existing local Alpaca and Supabase secrets are reused. If setting up another machine:

```powershell
dotnet user-secrets set "Supabase:Url" "https://YOUR-PROJECT.supabase.co" --project src/api/api.csproj
dotnet user-secrets set "Supabase:SecretKey" "YOUR_BACKEND_SECRET_KEY" --project src/api/api.csproj
dotnet user-secrets set "Alpaca:Key" "YOUR_ALPACA_KEY_ID" --project src/api/api.csproj
dotnet user-secrets set "Alpaca:Secret" "YOUR_ALPACA_SECRET" --project src/api/api.csproj
```

Use a Supabase backend secret key (`sb_secret_...`) or compatible legacy service-role key. The app sends it through the `apikey` header and never returns it to API consumers. No publishable/anon key is needed in your websites. See [Supabase's key guidance](https://supabase.com/docs/guides/getting-started/api-keys).

The API reads the existing `public.five_minute_bars` schema. The schema replacement migration clears the original one-minute data and enforces five-minute timestamp alignment. Both schema migrations have already been applied to this project; do not reapply them. The replacement import remains isolated from normal app startup. Missing storage configuration yields HTTP 503 from history routes; catalog and liveness routes remain available.

For a browser project on a different origin, configure its exact origin and restart the API:

```powershell
dotnet user-secrets set "Api:AllowedOrigins:0" "http://localhost:3000" --project src/api/api.csproj
```

CORS allows configured origins to make GET requests; it is not authentication. No browser credentials or privileged keys should be included in requests.

## HTTP endpoints

Read responses and subscription creation responses are JSON; successful subscription deletion returns an empty HTTP 204. Routes use the prefix `/api/v1`; no Swagger UI is installed.

| Method and path | Purpose |
| --- | --- |
| `GET /health` | Process liveness: `{"status":"ok"}`; does not assert upstream/storage readiness |
| `GET /api/v1/tickers` | The 25 stock symbols, separate test symbol, and supported history feeds |
| `GET /api/v1/tickers/{symbol}/bars` | Newest-first historical five-minute bars with a pagination cursor |
| `GET /api/v1/tickers/{symbol}/latest` | Most recent stored completed five-minute bar |
| `GET /api/v1/tickers/{symbol}/live` | Last trade received by the running live service |
| `GET /api/v1/webhooks/status` | Live enabled/feed/connected state and configured receiver count |
| `POST /api/v1/webhooks/subscriptions` | Register a verified public HTTPS receiver without an account or API key |
| `DELETE /api/v1/webhooks/subscriptions/{id}` | Unsubscribe using the deletion token issued at registration |

Symbols are trimmed and normalized to uppercase. Historical routes accept only the 25 production stocks. `FAKEPACA` is available through the catalog and live test feed, never production history.

### Ticker catalog

```json
{
  "symbols": ["NVDA", "MU", "AMD", "AAPL", "SPCX", "AMZN", "TSLA", "MSFT", "META", "GOOGL", "AVGO", "SNDK", "DELL", "GOOG", "INTC", "INSM", "LLY", "ORCL", "LRCX", "GEV", "MRVL", "AMAT", "PLTR", "CRWV", "NBIS"],
  "testSymbol": "FAKEPACA",
  "historyFeeds": ["sip", "iex"]
}
```

[TickerCatalog.cs](src/api/TickerCatalog.cs) preserves a fixed November 25, 2026 snapshot of the [2026 YTD dollar-volume ranking](https://gainbot.ai/market-movers/ytd/active). It does not refresh automatically.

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

Example response with illustrative prices for a request using **`limit=1`**:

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

The array is newest first. `timestamp` identifies the UTC-aligned five-minute interval start, such as `20:50:00Z` or `20:55:00Z`. Prices are decimal values, `volume` is shares, and `trade_count` is the number of trades. VWAP may be null. Stored backfill prices are raw/unadjusted. There are no fabricated rows for five-minute intervals without source bars. History has a fixed `5Min` timeframe; no query option changes it to one-minute bars.

For the next page, keep the same symbol/feed/from/limit and set `to` to the URL-encoded `nextTo`. The exclusive upper bound avoids repeating the boundary bar. Stop when `nextTo` is null. When exactly a full final page is returned, the cursor may lead to one additional empty page; no records are lost. Reverse the returned array if your chart expects oldest-first data.

For example, retrieve older rows after the sample cursor above:

```powershell
curl.exe "http://localhost:5000/api/v1/tickers/NVDA/bars?feed=sip&from=2026-12-04T14%3A30%3A00Z&to=2026-12-04T20%3A55%3A00Z&limit=1"
```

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
dotnet user-secrets set "Live:Enabled" "true" --project src/api/api.csproj
dotnet user-secrets set "Live:Feed" "iex" --project src/api/api.csproj
dotnet run --project src/api/api.csproj
```

Live feeds are `iex`, `sip`, or `test`. IEX is the default production choice; feed access depends on your Alpaca account. SIP history from the completed import remains available independently of live SIP entitlement. The same service subscribes to all 25 production stocks and maintains one connection, reconnecting after interruptions. Avoid running multiple processes against an account with a one-stream connection limit. See [Alpaca's stock-stream documentation](https://docs.alpaca.markets/us/docs/real-time-stock-pricing-data).

Production subscriptions include trades, source one-minute bars, and late corrections. Source minutes are aggregated in process memory into five-minute OHLCV bars; only five-minute rows are upserted into Supabase using `(feed, symbol, timestamp)`.

- Open/close use the first/last source minute, high/low use the extrema, and volume/trade counts are summed. VWAP is weighted by source volume; it is null if positive-volume inputs lack VWAP or the total volume is zero.
- Corrections replace their source minute before recomputing the aggregate. Source minutes are retained in memory for approximately one hour; older corrections are ignored after eviction.
- Closed buckets are flushed with one minute of grace. For example, the `14:30Z`–`14:35Z` interval becomes eligible around `14:36Z`, rather than immediately at `14:35Z`.
- Startup and reconnect intervals that were only partially observed are skipped. Restarting clears the in-memory aggregation state.
- Live IEX bars do not overwrite historical SIP bars; query `feed=iex` to read them.
- Storage failures receive three attempts, then log a dropped-batch error. Disconnections and exhausted writes can leave history gaps; automatic historical recovery remains disabled.

The checked-in defaults configure no receivers. Enabling the feed without receivers updates the live cache and stores production bars, but sends no outbound webhooks.

For an always-available connection test, choose `Live:Feed=test` and enable live data. Only `FAKEPACA` is subscribed, and test data is never persisted. Inspect `/api/v1/tickers/FAKEPACA/live`. Change the feed back to `iex` before production use.

## Outbound webhook layer

Webhooks are **server-to-server POST requests**. A browser does not receive a webhook directly: your other project's backend accepts the POST and can forward updates to its website through its own WebSocket/SSE connection or cache.

Receivers can register themselves through the public subscription endpoint, or remain in trusted server configuration. Public status never exposes receiver URLs or signing secrets. Registration is server-to-server; browser CORS remains GET-only.

### Self-register a receiver (no login or API key)

Deploy an HTTPS receiver first. Generate a random signing secret, store it in the receiver's backend, and use that same secret when registering. For example, generate 32 random bytes as hex with Node.js:

```powershell
node -e "console.log(require('node:crypto').randomBytes(32).toString('hex'))"
```

The [reference receiver](examples/webhook-receiver.mjs) reads `TICKER_WEBHOOK_SECRET`. It defaults to loopback for local development; set `HOST=0.0.0.0` and your hosting provider's `PORT` when deploying it. Self-registration requires public HTTPS on port 443, so a local receiver needs its own HTTPS tunnel.

From your external project's **backend**, send:

```javascript
const response = await fetch(
  'https://trading-bot-v2-production-9674ff63.up.railway.app/api/v1/webhooks/subscriptions',
  {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      name: 'my-project',
      url: process.env.TICKER_WEBHOOK_URL,
      secret: process.env.TICKER_WEBHOOK_SECRET,
      symbols: ['NVDA', 'AAPL']
    })
  }
);
if (!response.ok) throw new Error(`Subscription failed: HTTP ${response.status}`);
const { id, deletionToken } = await response.json();
// Save id and deletionToken in this project's backend to unsubscribe later.
```

`symbols` is optional; omitting it or sending an empty array selects all active symbols. Filters are normalized to uppercase. Names are optional, up to 100 characters. Signing secrets must contain 32–256 printable ASCII characters without spaces. No `Authorization` header or pre-issued API key is required to subscribe.

Before storing the subscription, this service POSTs a signed challenge to the callback:

```json
{
  "id": "example-event-id",
  "type": "webhook.verification",
  "challenge": "64-character-random-hex-value",
  "sentAt": "2026-12-06T14:00:00Z"
}
```

Verify the usual `X-Ticker-*` headers and HMAC with your preconfigured secret, then return HTTP 200 with the **exact challenge string as plain text**, within five seconds. The reference receiver implements this. Do not blindly echo unverified challenges. The signing secret is never sent in the challenge. Failed verification does not create a subscription.

A successful registration returns HTTP 201 with `{ "id": "...", "deletionToken": "..." }`. The deletion token is returned only once; it protects removal of that subscription and is not needed for registration or delivery. To unsubscribe:

```javascript
const response = await fetch(`${api}/api/v1/webhooks/subscriptions/${id}`, {
  method: 'DELETE',
  headers: { 'X-Subscription-Token': deletionToken }
});
if (response.status !== 204) throw new Error(`Unsubscribe failed: HTTP ${response.status}`);
```

Subscriptions are persisted in the backend-only `public.webhook_subscriptions` table and become active without restarting/redeploying the sender. Apply only the new [subscription migration](supabase/migrations/20261206135855_webhook_subscriptions.sql) when preparing a new database; never rerun the old destructive bar migrations. Storage uses the existing backend credentials. The dispatcher refreshes registered receivers every 15 seconds; a locally accepted change updates its cache immediately. In-flight deliveries can still complete after deletion.

The service accepts at most 100 registered receivers, enforced by database slots, and allows 30 registration/deletion requests per minute per running instance. Request bodies are capped at 16 KiB. Callback URLs cannot contain credentials, query strings, or fragments; redirects are refused. The public transport checks DNS at connection time and connects only to validated public addresses, blocking private/loopback/link-local destinations and DNS rebinding. These restrictions apply to self-registered destinations; trusted server-configured loopback targets still work for development.

HTTP 400 means invalid input or callback verification failure; 409 means duplicate URL/capacity/concurrent slot conflict; 413 means the request is too large; 429 means rate limited; 503 means subscription storage is unavailable. An existing URL cannot be anonymously overwritten: unsubscribe first to change its secret or filters. There is no public subscription-list endpoint. Registration works with live ingestion disabled, but prices are only dispatched when `Live__Enabled=true` and the feed receives trades. No new `Live:Targets` entries or redeployment are needed for each subscribing project.

### Configure a receiver manually (optional)

Once that project has an HTTPS endpoint, set:

```powershell
dotnet user-secrets set "Live:Targets:0:Name" "my-project" --project src/api/api.csproj
dotnet user-secrets set "Live:Targets:0:Url" "https://YOUR-PROJECT.example/webhooks/ticker" --project src/api/api.csproj
dotnet user-secrets set "Live:Targets:0:Secret" "YOUR_RANDOM_SIGNING_SECRET_AT_LEAST_32_CHARACTERS" --project src/api/api.csproj
dotnet user-secrets set "Live:Targets:0:Symbols:0" "NVDA" --project src/api/api.csproj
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

`GET /api/v1/webhooks/status` returns enabled/feed/connected state, the total configured and registered receiver count, the registered-only count, subscription-storage availability, one-second interval, and `delivery: "best-effort"`. With live disabled, an available subscription table, and no receivers:

```json
{
  "enabled": false,
  "feed": "iex",
  "connected": false,
  "receiverCount": 0,
  "registeredReceiverCount": 0,
  "subscriptionStorageAvailable": true,
  "intervalSeconds": 1,
  "delivery": "best-effort"
}
```

This is connection/configuration status, not a delivery audit log. `connected: true` does not establish that storage writes or receiver deliveries are succeeding.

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

`ApiChecks` hosts the real routes with fake storage and verifies validation, pagination, CORS, outages, live coalescing, five-minute OHLCV/VWAP aggregation, correction replacement, partial reconnect exclusion, and webhook filtering/signatures/retries. `BackfillChecks` uses fake HTTP only and checks `5Min` requests, interrupted-import replay, row-count verification, and completed-job skipping; it never runs a real import.

`ApiChecks` also verifies anonymous self-registration, signed receiver consent, persistence across registry restarts, dynamic delivery without configured targets, private-address rejection at connection time, deletion-token checks, request/rate limits, and public-status secret protection.

An optional isolated schema check uses [tests/check-schema.mjs](tests/check-schema.mjs) with a temporary npm installation of `@electric-sql/pglite`. Pass the npm installation directory, the original schema migration, and the replacement migration in that order:

```powershell
$schemaCheckPath = Join-Path $env:TEMP 'trading-bot-sql-validation'
npm install --prefix $schemaCheckPath @electric-sql/pglite --no-audit --no-fund
node tests/check-schema.mjs $schemaCheckPath supabase/migrations/20261206000555_backfill_minute_bars.sql supabase/migrations/20261206005149_replace_one_minute_with_five_minute_bars.sql
node tests/check-subscription-schema.mjs $schemaCheckPath supabase/migrations/20261206135855_webhook_subscriptions.sql
```

These check reset behavior, five-minute timestamp enforcement, upserts, subscription capacity/uniqueness, token-scoped deletion, and access controls in an in-memory database. They do not apply migrations to Supabase.

With your existing Alpaca secrets and Node.js installed, this smoke test launches temporary loopback sender/receiver processes, connects to the real test feed, verifies a signed delivery, checks the live cache, and shuts both processes down:

```powershell
pwsh -NoProfile -File tests/LiveSmoke.ps1
```

It uses ports 5099 and 5138, a temporary signing secret passed through process environments, and `FAKEPACA` only. It does not write production bars or change your saved receiver configuration. Stop other test-feed connections first.

Additional CLI commands:

```powershell
dotnet run --project src/api/api.csproj -- --list-tickers
dotnet run --project src/api/api.csproj -- --test-connection
```

The second command runs a bounded, single-trade `FAKEPACA` connection check and exits. That legacy connection-check path reads Alpaca credentials from .NET user secrets only; the HTTP host and standalone recovery tool also support environment variables. XML IntelliSense documentation remains enabled for public C# APIs.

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
| A new five-minute bar is not visible at the boundary | Persistence waits one minute after the interval closes; startup/reconnect partial intervals are skipped |
| Database size grows again | Live collection appends five-minute rows; there is no automatic expiration or size cap |

## Project layout

| Path | Responsibility |
| --- | --- |
| [ApiApplication.cs](src/api/Api/ApiApplication.cs) | HTTP host, validation, CORS, and routes |
| [SupabaseBarRepository.cs](src/api/Api/SupabaseBarRepository.cs) | Stored history reads and live-bar upserts |
| [FiveMinuteBar.cs](src/api/Api/FiveMinuteBar.cs) | Five-minute bar model and repository contract |
| [MarketDataService.cs](src/api/Live/MarketDataService.cs) | Live connection, reconnects, and production-bar persistence |
| [FiveMinuteBarAggregator.cs](src/api/Live/FiveMinuteBarAggregator.cs) | Bounded source-minute aggregation and late corrections |
| [LiveState.cs](src/api/Live/LiveState.cs) | Latest-price cache and bounded batch coalescing |
| [WebhookService.cs](src/api/Live/WebhookService.cs) | Signed outbound delivery and retries |
| [tools/Backfill2026](tools/Backfill2026/README.md) | Archived, disabled-by-default recovery tool |
