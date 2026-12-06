# Trading Bot v2

## Overview

A public market-data service that records five-minute bars and broadcasts live prices to subscribed projects, including frontend-only apps.

```text
Alpaca trades → shared price cache → one publisher → independent project observers
Alpaca minute bars → five-minute aggregation → stored history
```

One publisher serves all symbols. Each project chooses one symbol, a subset, or all production stocks. Projects share the upstream feed; subscribing does not open another Alpaca connection. Production bar collection continues for all 25 stocks regardless of listeners.

Subscriptions use public Server-Sent Events (SSE): the browser opens a connection, receives events, and closes it to unsubscribe. There are no API keys, shared secrets, registration requests, signatures, deletion tokens, rate limits, or application-imposed listener caps. All endpoints allow browser requests from any origin.

The independent FAKEPACA test stream starts automatically, including outside market hours and with zero listeners. Test data never enters historical storage. Production collection requires `Live__Enabled=true` and `Live__Feed=iex` or `sip`; access depends on the server's Alpaca entitlement.

**Base URL:**

```text
https://trading-bot-v2-production-9674ff63.up.railway.app
```

Local development uses .NET 10: `dotnet run --project src/api`, then `http://localhost:5000`. Alpaca and Supabase credentials belong only on the service; consuming projects need none. Defaults are in [appsettings.json](src/api/appsettings.json). Stored history survives restarts; live prices and aggregation state reset. Historical gaps are not automatically recovered. The archived import is documented separately in [tools/Backfill2026](tools/Backfill2026/README.md).

## Subscription guide

### Connect a project

A frontend-only app can subscribe directly. No backend, callback URL, or setup request is needed:

```javascript
const api = 'https://trading-bot-v2-production-9674ff63.up.railway.app';
const stream = new EventSource(`${api}/api/v1/tickers/stream?symbols=NVDA,AAPL`);
const prices = new Map();

stream.addEventListener('ticker.updated', event => {
  const batch = JSON.parse(event.data);
  for (const trade of batch.data) prices.set(trade.symbol, trade);
  // Render prices.values() into your ticker component.
});

stream.addEventListener('status', event => {
  const status = JSON.parse(event.data);
  console.log('Production connected:', status.connected);
});

stream.onerror = () => console.log('Connection interrupted; EventSource reconnects automatically.');
// On component teardown: stream.close();
```

| Project needs | URL path |
| --- | --- |
| Only NVDA | `/api/v1/tickers/stream?symbols=NVDA` |
| A subset | `/api/v1/tickers/stream?symbols=NVDA,AAPL,AMD` |
| All production stocks | `/api/v1/tickers/stream` |
| Continuous test data | `/api/v1/tickers/test/stream` |
| Production and test symbols together | `/api/v1/tickers/stream?symbols=NVDA,FAKEPACA` |

Use one connection for a project's selected symbols. Different projects can subscribe independently to different sets. Each receives only its selected symbols. Stock names are trimmed and normalized to uppercase; repeated names are deduplicated.

A complete [frontend-only rolling ticker](examples/live-ticker.html) is included. Open the HTML file or serve it from any static host. It defaults to FAKEPACA, supports production symbol selection, and accepts a custom service URL. The deployed service must include the stream endpoints.

### Test with FAKEPACA

Connect to `/api/v1/tickers/test/stream` and listen for `ticker.updated`. In `status` events, use `testConnected` to check the test feed. FAKEPACA runs independently of production and is enabled by default; an explicit `Live__TestEnabled=false` overrides that default.

To check a deployed service without opening another Alpaca connection:

```powershell
pwsh -NoProfile -File tests/LiveSmoke.ps1 -BaseUrl https://trading-bot-v2-production-9674ff63.up.railway.app
```

Without `-BaseUrl`, the script starts a temporary local service using local Alpaca credentials. Avoid competing test-stream clients on the same Alpaca account.

### Receive price events

A connection first receives `status`, followed by an initial batch of its selected cached prices when available. The shared publisher then broadcasts changed market state about once per second; each observer receives the selected prices that changed since its previous event. No price event is sent for an empty batch.

An illustrative event:

```text
event: ticker.updated
data: {"id":"520439cf3c124a11abf62261fa0a476a","type":"ticker.updated","sentAt":"2026-12-04T20:59:43Z","data":[{"feed":"iex","symbol":"NVDA","price":140.47,"size":5,"timestamp":"2026-12-04T20:59:42.123Z"}]}
```

| Payload field | Meaning |
| --- | --- |
| `id` | Publication ID. Observers receiving the same broadcast share this ID, though their filtered `data` can differ. Initial connection snapshots have their own IDs. |
| `type` | `ticker.updated`. |
| `sentAt` | Publication time. |
| `data` | Selected latest trades that changed; update your local map by symbol. |
| `data[].feed` | `iex`, `sip`, or `test`. |
| `data[].symbol` | Stock symbol, or `FAKEPACA`. |
| `data[].price` | Trade price. |
| `data[].size` | Shares in that trade, not daily volume. |
| `data[].timestamp` | Trade time; use this to assess freshness. |

These are current trade prices, not completed bars or a record of every individual trade. A slow observer receives the latest complete market snapshot internally, so another symbol's update cannot erase its pending latest price. One slow observer does not block ingestion, bar storage, or other observers. Intermediate prices can be coalesced.

### Connection status and unsubscribe

`status` events are sent immediately, when upstream connection state changes, and about every 15 seconds while idle. Their payload is `{enabled,feed,connected,testEnabled,testConnected,symbols,timestamp}`. `connected` refers to the primary production feed; `testConnected` refers to FAKEPACA. An open HTTP connection does not guarantee fresh upstream data.

Use named listeners: `addEventListener('ticker.updated', ...)` and `addEventListener('status', ...)`. `onmessage` does not receive these named events. `EventSource` reconnects after an interrupted connection, using the server's three-second retry interval. Correct invalid URLs or symbols rather than retrying them indefinitely.

Call `stream.close()` to unsubscribe. The publisher removes the observer when the connection ends; nothing is stored in a subscription database. On reconnection, the observer receives current cached prices. There is no historical event replay or `Last-Event-ID` resume support.

If no prices arrive, inspect `/api/v1/stream/status`, the selected symbols, and each trade's timestamp. Production prices require an enabled feed that is producing trades. Cached prices can be old after market close or an upstream outage; cached data disappears on service restart.

## API reference

All routes are public GET endpoints with unrestricted browser-origin access. No consumer credentials or custom headers are required. JSON is used except for SSE streams, which return `text/event-stream`. Dates use ISO 8601 with an offset; symbol paths are trimmed and uppercased.

| Path | Result |
| --- | --- |
| `/health` | Process liveness. |
| `/api/v1/tickers` | Production symbols, test symbol, and history feeds. |
| `/api/v1/tickers/stream` | Subscribe to selected production/test prices. |
| `/api/v1/tickers/test/stream` | Subscribe only to FAKEPACA. |
| `/api/v1/stream/status` | Feed state and connected observer count. |
| `/api/v1/tickers/{symbol}/live` | Latest cached trade. |
| `/api/v1/tickers/{symbol}/bars` | Paginated stored five-minute bars. |
| `/api/v1/tickers/{symbol}/latest` | Latest stored completed five-minute bar. |

### Health and catalog

`GET /health` returns HTTP 200 with `{"status":"ok"}`. It checks process liveness, not Alpaca connectivity, stored data, or successful event delivery.

`GET /api/v1/tickers` returns HTTP 200:

```json
{
  "symbols": ["NVDA", "MU", "AMD", "AAPL", "SPCX", "AMZN", "TSLA", "MSFT", "META", "GOOGL", "AVGO", "SNDK", "DELL", "GOOG", "INTC", "INSM", "LLY", "ORCL", "LRCX", "GEV", "MRVL", "AMAT", "PLTR", "CRWV", "NBIS"],
  "testSymbol": "FAKEPACA",
  "historyFeeds": ["sip", "iex"]
}
```

The production watchlist is fixed, not automatically refreshed. FAKEPACA is supported only for live reads and event subscriptions, never historical routes.

### Event subscriptions

`GET /api/v1/tickers/stream?symbols=NVDA,AAPL`

`GET /api/v1/tickers/test/stream`

Both return HTTP 200 with `Content-Type: text/event-stream`, disabled response caching/buffering, and public browser CORS. They subscribe to the same publisher and have no application-imposed listener cap or rate limit.

The optional `symbols` query is a comma-separated catalog list. Names are trimmed, uppercased, and deduplicated; unknown names or empty entries inside a list return 400. Missing/blank `symbols` selects all production stocks on the normal route and FAKEPACA on the test route. The test route rejects production symbols. There is no feed query: production symbols use the primary feed and FAKEPACA uses its separate test feed.

Event types and payloads are specified in the subscription guide. Connections receive independent initial snapshots and subsequent shared publications filtered to their selected symbols. No POST registration or DELETE endpoint is needed; opening/closing the stream subscribes/unsubscribes.

### Stream status

`GET /api/v1/stream/status` returns HTTP 200. Illustrative response:

```json
{
  "enabled": true,
  "feed": "iex",
  "connected": true,
  "testEnabled": true,
  "testConnected": true,
  "listenerCount": 3,
  "intervalSeconds": 1
}
```

`enabled`, `feed`, and `connected` describe production ingestion. `testEnabled` and `testConnected` describe FAKEPACA. `listenerCount` counts active observers of this service instance across both subscription routes. `intervalSeconds` is the nominal broadcast interval. Connection status does not prove that bar writes are succeeding.

### Latest live trade

`GET /api/v1/tickers/{symbol}/live` returns HTTP 200:

```json
{
  "connected": true,
  "data": {
    "feed": "iex", "symbol": "NVDA", "price": 140.47,
    "size": 5, "timestamp": "2026-12-04T20:59:42.123Z"
  }
}
```

`data` has the same trade fields as a price event. `connected` describes the symbol's stream, not the freshness of its cached price. Cached data remains readable during reconnection and is lost on restart. Responses use `Cache-Control: no-store`.

Before a known symbol receives a trade, the route returns HTTP 404 with `{"error":"No live trade received for this symbol.","enabled":true}` (or `enabled:false` if that stream is disabled). Unknown symbols also return 404.

### Historical bars

`GET /api/v1/tickers/{symbol}/bars`

| Query | Default | Accepted values |
| --- | --- | --- |
| `feed` | `sip` | `sip` or `iex`, lowercase. Feeds are stored separately. |
| `from` | Unbounded | Inclusive lower timestamp bound, ISO 8601 with offset. |
| `to` | Unbounded | Exclusive upper timestamp bound, ISO 8601 with offset. |
| `limit` | `78` | Integer from 1 to 1,000 rows per page. |

When both bounds are supplied, `from` must precede `to`. Use `Z` for UTC; encode `+` as `%2B` in positive timezone offsets. An empty range does not trigger a download or backfill.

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

Rows are newest first. `timestamp` is the UTC-aligned start of the five-minute interval. OHLC fields are prices; `volume` is shares; `trade_count` is the number of trades; nullable `vwap` is the volume-weighted average price. Imported prices are raw/unadjusted. Missing source intervals are not fabricated, and the timeframe is always `5Min`.

**Pagination:** keep symbol/feed/from/limit unchanged and set `to` to the URL-encoded `nextTo`. Its exclusive bound avoids repeating the boundary bar. Stop at `nextTo:null`. A full final page can lead to one extra empty page. Empty history returns HTTP 200 with `data:[]` and `nextTo:null`. Reverse rows for charts that expect oldest-first order.

Completed live bars become eligible for storage about one minute after the interval closes, allowing for late corrections. Startup/reconnect intervals that were only partially observed are skipped. Outages or exhausted storage retries can leave gaps; recovery is not automatic. Listener count does not affect collection.

### Latest stored bar

`GET /api/v1/tickers/{symbol}/latest?feed=sip`

Supports the optional `feed` query above. Returns HTTP 200 with one bar object matching a historical `data[]` item, without the envelope. Returns 404 when no matching bar exists.

This is a completed five-minute bar, not a live trade. Its timestamp can be old after market close or an outage. Use `feed=iex` for bars collected by an IEX stream; the default `sip` does not combine feeds.

### Errors

| Status | Meaning |
| --- | --- |
| `400` | Invalid query values, unknown stream-filter symbols, or production symbols on the test subscription route. |
| `404` | Unknown symbol, unavailable latest bar/trade, or nonexistent route. |
| `503` | Historical storage is unavailable, missing configuration, or returned an invalid response. |

Validation/storage failures can use Problem Details JSON; binding failures and unknown routes can have different bodies. Errors do not expose upstream credentials or storage response bodies.
