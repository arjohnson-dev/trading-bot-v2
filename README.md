# Trading Bot v2

## Overview

A public market-data service for 25 stock symbols, with live prices, stored five-minute bars, and webhooks for external projects.

- **Price webhooks:** batches the latest changed trade for each subscribed symbol about once per second. These are trade prices, not completed bars or every individual trade.
- **Historical bars:** aggregates production data into five-minute OHLCV bars and stores them in Supabase, regardless of subscriber count. Production collection requires `Live__Enabled=true` and a production feed such as `Live__Feed=iex`.
- **Continuous testing:** runs a separate FAKEPACA test stream by default, including outside market hours and with zero subscribers. Test data never enters historical storage.

The service reconnects after feed interruptions. Live prices and aggregation state reset on restart; stored bars and registered subscriptions persist. Historical gaps are not automatically recovered. The archived import tool is documented separately in [tools/Backfill2026](tools/Backfill2026/README.md).

**API base URL:**

```text
https://trading-bot-v2-production-9674ff63.up.railway.app
```

For local use, run `dotnet run --project src/api` with .NET 10 and use `http://localhost:5000`. The server needs Alpaca credentials for its default test stream and Supabase credentials for history/subscription storage; consumers do not need these keys. Server defaults are in [appsettings.json](src/api/appsettings.json).

## Webhook setup guide

### 1. Provide a receiver

Your project needs a backend endpoint that:

1. Is reachable over public HTTPS on port 443.
2. Accepts JSON `POST` requests.
3. Returns a `2xx` response promptly after accepting an event.

No login, API key, shared secret, or verification challenge is required. A browser cannot receive webhook POSTs directly; your backend can cache events or forward them to the browser.

A Node.js 20+ receiver with no dependencies is included in [examples/webhook-receiver.mjs](examples/webhook-receiver.mjs):

```powershell
node examples/webhook-receiver.mjs
```

It listens at `http://127.0.0.1:5099/webhooks/ticker`, prints accepted events, and returns HTTP 204. Expose it through an HTTPS tunnel for local development. When hosting it, set `HOST=0.0.0.0` and the host's `PORT`.

Registered callback URLs cannot contain credentials, query strings, or fragments. Private, loopback, link-local, and reserved destination addresses are blocked, including after DNS resolution. Redirects are not followed. Use the final HTTPS endpoint rather than a redirecting URL.

### 2. Register the callback

For a FAKEPACA test subscription, send this request from your external project:

```javascript
const api = 'https://trading-bot-v2-production-9674ff63.up.railway.app';
const response = await fetch(`${api}/api/v1/webhooks/test/subscriptions`, {
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ url: 'https://YOUR-PROJECT.example/webhooks/ticker' })
});
if (!response.ok) throw new Error(`Registration failed: HTTP ${response.status}`);
const { id, deletionToken } = await response.json();
// Save both values in your project so it can unsubscribe later.
```

Use `/api/v1/webhooks/subscriptions` instead for production prices. Add an optional filter to receive specific symbols:

```json
{
  "url": "https://YOUR-PROJECT.example/webhooks/ticker",
  "name": "my-project",
  "symbols": ["NVDA", "AAPL"]
}
```

An omitted or empty production filter selects all production symbols. FAKEPACA requires an explicit filter or the dedicated test subscription route. The test route always selects only FAKEPACA. Names and signing secrets are optional; full field rules are in the [API reference](#create-a-subscription).

Registration returns HTTP 201 immediately without contacting the callback. It confirms storage of the subscription, not successful delivery. Subscriptions survive restarts and need no per-project Railway variables or sender redeployment. The current process updates its receiver cache immediately; other processes refresh within 15 seconds.

### 3. Check delivery

Query `/api/v1/webhooks/status` and `/api/v1/tickers/FAKEPACA/live` to check the test connection and latest test trade. FAKEPACA runs by default using the server's existing Alpaca credentials; an explicit `Live__TestEnabled=false` overrides that default.

For production deliveries, the primary stream must be enabled and receiving trades. IEX and SIP access depends on the server's Alpaca entitlement. Production collection continues even when no receivers are registered.

An illustrative delivery:

```json
{
  "id": "520439cf3c124a11abf62261fa0a476a",
  "type": "ticker.updated",
  "sentAt": "2026-12-04T20:59:43Z",
  "data": [
    {
      "feed": "test",
      "symbol": "FAKEPACA",
      "price": 140.47,
      "size": 5,
      "timestamp": "2026-12-04T20:59:42.123Z"
    }
  ]
}
```

| Field | Meaning |
| --- | --- |
| `id` | Event identifier; deduplicate accepted events by this value. |
| `type` | Always `ticker.updated`. |
| `sentAt` | Time the batch was created. |
| `data` | Latest trade for each changed symbol that matches the receiver's filter. |
| `data[].feed` | `iex`, `sip`, or `test`. |
| `data[].symbol` | Stock symbol, or `FAKEPACA` for test data. |
| `data[].price` | Trade price. |
| `data[].size` | Shares in that trade, not daily volume. |
| `data[].timestamp` | Time of the trade; inspect this for freshness. |

Each request carries `Content-Type: application/json; charset=utf-8`, `X-Ticker-Event-Id` matching the payload ID, and `X-Ticker-Timestamp` containing Unix seconds for that delivery attempt. `X-Ticker-Signature` is included only when optional signing is configured.

**Delivery behavior:**

- Healthy receivers receive batches about once per second. Unchanged symbols are omitted; empty batches are not sent. Slow receivers can increase the interval while newer prices continue to coalesce.
- Any `2xx` response succeeds. Network failures, five-second timeouts, HTTP 429, and 5xx responses receive up to three total attempts, with one- and two-second retry delays. Other non-2xx responses stop that delivery immediately.
- Retries retain the event ID and body; delivery timestamp/signature headers refresh. Duplicate deliveries are possible, including when the receiver accepted a request before the sender timed out.
- Exhausted deliveries are dropped and logged. There is no persistent outbox, replay after restart, or exactly-once guarantee. Persist accepted events and deduplication IDs if your project needs them.

### 4. Unsubscribe or change a subscription

```javascript
const response = await fetch(`${api}/api/v1/webhooks/subscriptions/${id}`, {
  method: 'DELETE',
  headers: { 'X-Subscription-Token': deletionToken }
});
if (response.status !== 204) throw new Error(`Unsubscribe failed: HTTP ${response.status}`);
```

The deletion token is returned only at creation and requires no advance setup. Save it; the API cannot retrieve it later. To change a callback, filter, or optional secret, delete the old subscription and create another. Existing callback URLs cannot be overwritten. In-flight deliveries can finish after removal, and another process may retain its cached receiver for up to 15 seconds.

### Optional: verify the sender

Public delivery is unsigned by default, so the receiver does not verify who sent the data. To enable signing, add a `secret` when registering and store the same value in the receiving backend. The secret must be 32–256 printable ASCII characters without spaces. The reference receiver verifies signatures when `TICKER_WEBHOOK_SECRET` is set; leave it unset for public unsigned delivery.

The signature is:

```text
X-Ticker-Signature: sha256=<lowercase hex HMAC-SHA256>
signed bytes = UTF8(X-Ticker-Timestamp + ".") + exact raw UTF-8 request body
HMAC key = subscription secret
```

Verify the raw bytes before parsing or reserializing JSON, use constant-time comparison, reject timestamps outside a five-minute tolerance, and match the signed payload's `id` to `X-Ticker-Event-Id`. Deduplicate event IDs even after signature verification. Signing does not add a registration challenge.

### Troubleshooting

| Symptom | Check |
| --- | --- |
| Registered but no test events | `testEnabled`, `testConnected`, latest FAKEPACA trade, receiver logs, and the callback's HTTPS reachability. |
| Registered but no production events | `enabled`, `feed`, `connected`, symbol filters, and whether the market feed is producing trades. |
| Registration returns 409 | The callback already exists, capacity is full, or another registration took the same slot; see the response detail. |
| Registration returns 503 | Subscription storage configuration/access is unavailable. |
| Receiver returns 401 | Check timestamp freshness and clock synchronization; if signing is enabled, also check matching secrets and raw-body preservation. |
| Browser GET fails while a backend request works | The service must allow the website's exact origin through `Api__AllowedOrigins__0` (and further numbered entries). Public subscription POST/DELETE requests already allow any browser origin. |

Connection status is not a delivery audit log. Verify actual receipt in your project's backend.

## API reference

All endpoints are public; none require an API key or login. Subscription deletion requires only its automatically issued deletion token. Never send the server's Alpaca or Supabase credentials from a consuming project.

Send subscription bodies as JSON with `Content-Type: application/json`. Successful reads and creation responses are JSON; successful deletion has no body. Dates use ISO 8601 with an offset. Symbol paths are trimmed and normalized to uppercase.

Read routes allow browser requests only from configured exact origins. Subscription POST/DELETE routes allow any origin without browser credentials. No subscription-list or subscription-update endpoint is exposed.

| Method | Path | Result |
| --- | --- | --- |
| GET | `/health` | Process liveness. |
| GET | `/api/v1/tickers` | Supported symbols and history feeds. |
| GET | `/api/v1/tickers/{symbol}/bars` | Paginated historical five-minute bars. |
| GET | `/api/v1/tickers/{symbol}/latest` | Latest stored completed five-minute bar. |
| GET | `/api/v1/tickers/{symbol}/live` | Latest cached trade. |
| GET | `/api/v1/webhooks/status` | Stream and receiver-storage status. |
| POST | `/api/v1/webhooks/subscriptions` | Create a production/custom symbol subscription. |
| POST | `/api/v1/webhooks/test/subscriptions` | Create a FAKEPACA-only subscription. |
| DELETE | `/api/v1/webhooks/subscriptions/{id}` | Remove a subscription. |

### Health

`GET /health` → HTTP 200:

```json
{"status":"ok"}
```

Confirms that the HTTP process is running. It does not assert Alpaca connectivity, storage availability, or successful delivery.

### Ticker catalog

`GET /api/v1/tickers` → HTTP 200:

```json
{
  "symbols": ["NVDA", "MU", "AMD", "AAPL", "SPCX", "AMZN", "TSLA", "MSFT", "META", "GOOGL", "AVGO", "SNDK", "DELL", "GOOG", "INTC", "INSM", "LLY", "ORCL", "LRCX", "GEV", "MRVL", "AMAT", "PLTR", "CRWV", "NBIS"],
  "testSymbol": "FAKEPACA",
  "historyFeeds": ["sip", "iex"]
}
```

The production watchlist is fixed; it does not refresh automatically. FAKEPACA supports live/test webhooks, never historical routes.

### Historical bars

`GET /api/v1/tickers/{symbol}/bars`

| Query | Default | Accepted values |
| --- | --- | --- |
| `feed` | `sip` | `sip` or `iex`, lowercase. Feeds are stored separately. |
| `from` | Unbounded | Inclusive lower timestamp bound, ISO 8601 with offset. |
| `to` | Unbounded | Exclusive upper timestamp bound, ISO 8601 with offset. |
| `limit` | `78` | Integer from 1 to 1,000. |

If both bounds are present, `from` must precede `to`. Use `Z` for UTC; encode `+` as `%2B` in positive timezone offsets. An empty range does not trigger a download or backfill.

Example request:

```text
GET /api/v1/tickers/NVDA/bars?feed=sip&from=2026-12-04T14:30:00Z&to=2026-12-04T21:00:00Z&limit=1
```

HTTP 200, with illustrative prices:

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

Rows are newest first. `timestamp` is the UTC-aligned start of the five-minute interval. `open`, `high`, `low`, and `close` are prices; `volume` is shares; `trade_count` is the number of trades; nullable `vwap` is the volume-weighted average price. Imported prices are raw/unadjusted. No rows are fabricated for intervals without source data, and no query parameter changes the `5Min` timeframe.

**Pagination:** keep `symbol`, `feed`, `from`, and `limit` unchanged; set `to` to the returned `nextTo`, URL-encoded. Its exclusive bound avoids repeating the boundary bar. Stop when `nextTo` is null. A full final page can produce a cursor followed by one empty page. Empty history returns HTTP 200 with `data: []` and `nextTo: null`. Reverse rows if your chart needs oldest-first order.

Live production bars become eligible for persistence about one minute after the interval closes, allowing for late corrections. Startup/reconnect intervals that were only partially observed are skipped. Outages or exhausted storage retries can leave gaps; recovery is not automatic.

### Latest stored bar

`GET /api/v1/tickers/{symbol}/latest?feed=sip`

Supports the optional `feed` query from the history table. Returns HTTP 200 with one bar object in the same shape as a historical `data[]` item, without the surrounding envelope. Returns 404 if no matching bar is stored.

This is a completed five-minute bar, not a live quote. Its timestamp may be old after market close or an outage. Use `feed=iex` for bars collected by an IEX production stream; the default `sip` does not combine feeds.

### Latest live trade

`GET /api/v1/tickers/{symbol}/live` → HTTP 200:

```json
{
  "connected": true,
  "data": {
    "feed": "iex", "symbol": "NVDA", "price": 140.47,
    "size": 5, "timestamp": "2026-12-04T20:59:42.123Z"
  }
}
```

Fields match a webhook `data[]` item. There is no feed query: production symbols use the running primary stream; FAKEPACA uses the test stream. `connected` refers to that symbol's stream, not the freshness of its cached trade. Cached data remains readable during reconnection and disappears on restart. Responses use `Cache-Control: no-store`.

Before a matching trade arrives, a known symbol returns HTTP 404 with:

```json
{"error":"No live trade received for this symbol.","enabled":true}
```

Unknown symbols also return 404.

### Webhook status

`GET /api/v1/webhooks/status` → HTTP 200. Illustrative response with both streams connected and one registered receiver:

```json
{
  "enabled": true,
  "feed": "iex",
  "connected": true,
  "testEnabled": true,
  "testConnected": true,
  "receiverCount": 1,
  "registeredReceiverCount": 1,
  "subscriptionStorageAvailable": true,
  "intervalSeconds": 1,
  "delivery": "best-effort"
}
```

| Field | Meaning |
| --- | --- |
| `enabled`, `feed`, `connected` | Primary stream configuration and connection state. |
| `testEnabled`, `testConnected` | Separate FAKEPACA stream state; test ingestion is enabled by default. |
| `receiverCount` | Configured receivers plus currently cached registered receivers, including test receivers. |
| `registeredReceiverCount` | Currently cached self-registered receivers. |
| `subscriptionStorageAvailable` | Whether the latest subscription-storage refresh succeeded. Refreshes are cached for up to 15 seconds; failed refreshes clear registered delivery targets until a successful refresh. |
| `intervalSeconds`, `delivery` | Nominal batch interval and best-effort delivery policy. |

This endpoint does not expose callback URLs, secrets, deletion tokens, or delivery results. `connected: true` does not prove bar storage or webhook delivery is succeeding.

### Create a subscription

`POST /api/v1/webhooks/subscriptions`

`POST /api/v1/webhooks/test/subscriptions` uses the same body but pins the filter to FAKEPACA. If `symbols` is supplied there, every entry must be FAKEPACA (case-insensitive).

| JSON field | Required | Rules |
| --- | --- | --- |
| `url` | Yes | Absolute public HTTPS URL on port 443; at most 2,048 characters; no embedded credentials, query, or fragment. |
| `name` | No | At most 100 characters, without control characters. Missing/blank values become `subscriber`. |
| `symbols` | No | Up to 26 entries from the catalog; trimmed, uppercased, and deduplicated. Missing/empty selects production symbols on an IEX/SIP primary feed. Explicit `FAKEPACA` opts into test data; the dedicated test route sets it automatically. In legacy primary test-only mode (`Live:Feed=test`), an empty filter selects FAKEPACA. |
| `secret` | No | Omitted, null, or empty means unsigned. Otherwise 32–256 printable ASCII characters without spaces; enables the optional signing described in the webhook guide. |

Minimal body:

```json
{"url":"https://YOUR-PROJECT.example/webhooks/ticker"}
```

HTTP 201 response:

```json
{
  "id": "0a4cd742-c9dc-44c8-b7d9-105c5d46d06b",
  "deletionToken": "<64-character hexadecimal token>"
}
```

The `Location` header contains `/api/v1/webhooks/subscriptions/{id}` for removal. The response uses `Cache-Control: no-store`. Callback URLs and signing secrets are not returned. A duplicate callback returns 409; there is no overwrite or upsert operation.

Both creation routes and deletion share a limit of 30 requests per minute per running instance, with no queue. The service permits at most 100 registered receivers, and request bodies are capped at 16 KiB. Callback public-address restrictions also apply at connection time, protecting against DNS changes to private destinations.

### Delete a subscription

`DELETE /api/v1/webhooks/subscriptions/{id}`

Provide the creation response's token in `X-Subscription-Token`. The ID must be a UUID. HTTP 204 means removed, with no response body. A missing/incorrect token or unknown subscription returns 404; a malformed UUID does not match the route and also returns 404. Storage failure returns 503. Responses use `Cache-Control: no-store`.

The same route removes production and test subscriptions. No login or additional API key is needed.

### HTTP errors

| Status | Meaning |
| --- | --- |
| `400` | Invalid query/body values or a non-FAKEPACA filter on the test subscription route. |
| `404` | Unknown symbol/subscription, unavailable latest bar/trade, or missing/incorrect deletion token. |
| `409` | Duplicate callback URL, full subscription capacity, or concurrent slot conflict. |
| `413` | Request body exceeds 16 KiB. |
| `415` | Subscription request body is not sent as JSON. |
| `429` | Subscription creation/deletion rate limit exceeded; retry after the current one-minute window. |
| `503` | Required historical or subscription storage is unavailable, missing configuration, or returned an invalid response. |

Subscription validation and storage errors use Problem Details JSON. Do not depend on a single error-body shape for all failures: binding errors and unknown routes can differ. Errors do not return upstream credentials or storage response bodies.
