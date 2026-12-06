# Trading Bot v2

## Overview

Trading Bot v2 shares live stock prices with websites and other projects. Each project can choose one stock, a group of stocks, or all 25 supported stocks and receive updates automatically as prices change.

The service also saves five-minute price summaries so projects can display charts and look back at earlier trading activity. It continues collecting this information even when nobody is watching.

FAKEPACA is a separate test ticker that produces sample prices, including when the stock market is closed. It lets you build and test a live display without waiting for real trading activity. Test prices are kept separate from the stock-price history.

## User guide

### 1. Choose what to receive

The service broadcasts updates through Server-Sent Events (SSE). A frontend-only app subscribes with the browser's built-in `EventSource` API. No backend, account, API key, secret, or registration request is needed.

Use the [service base address](https://trading-bot-v2-production-9674ff63.up.railway.app) with one of the paths below. The complete example in the next step includes this address.

| Data | Subscription path |
| --- | --- |
| FAKEPACA test prices | `/api/v1/tickers/test/stream` |
| One stock | `/api/v1/tickers/stream?symbols=NVDA` |
| Selected stocks | `/api/v1/tickers/stream?symbols=NVDA,AAPL,AMD` |
| All production stocks | `/api/v1/tickers/stream` |
| Stocks and test data together | `/api/v1/tickers/stream?symbols=NVDA,FAKEPACA` |

Each project receives only its selected symbols. Use one connection for the symbols a page needs. All routes permit browser requests from any origin, and the application imposes no listener cap or subscription rate limit.

### 2. Build a FAKEPACA ticker in JavaScript

Run this in your frontend's JavaScript entry point after the page has loaded. It creates a scrolling ticker, displays incoming prices and trade times, and reports the test feed's connection status.

```javascript
const api = 'https://trading-bot-v2-production-9674ff63.up.railway.app';
const panel = document.createElement('section');
const viewport = document.createElement('div');
const track = document.createElement('div');
const status = document.createElement('p');

viewport.style.cssText = 'overflow:hidden;background:#101827;color:white;border-radius:8px';
track.style.display = 'flex';
status.setAttribute('role', 'status');
status.textContent = 'Connecting to FAKEPACA…';

// Identical copies let the ticker scroll continuously without a visible jump.
const labels = [0, 1].map(copy => {
  const label = document.createElement('span');
  label.style.cssText = 'flex:0 0 100%;box-sizing:border-box;padding:16px;white-space:nowrap;text-align:center';
  label.textContent = 'Waiting for a price…';
  if (copy === 1) label.setAttribute('aria-hidden', 'true');
  track.append(label);
  return label;
});
viewport.append(track);
panel.append(viewport, status);
document.body.append(panel);

const animation = window.matchMedia('(prefers-reduced-motion: reduce)').matches
  ? null
  : track.animate(
      [{ transform: 'translateX(0)' }, { transform: 'translateX(-100%)' }],
      { duration: 18000, iterations: Infinity }
    );

const prices = new Map();
const stream = new EventSource(`${api}/api/v1/tickers/test/stream`);

stream.addEventListener('ticker.updated', event => {
  for (const trade of JSON.parse(event.data).data) prices.set(trade.symbol, trade);
  const text = [...prices.values()].map(trade =>
    `${trade.symbol} $${trade.price.toFixed(2)} · ${new Date(trade.timestamp).toLocaleTimeString()}`
  ).join('     •     ');
  labels.forEach(label => { label.textContent = text; });
});

stream.addEventListener('status', event => {
  status.textContent = JSON.parse(event.data).testConnected
    ? 'Receiving FAKEPACA test prices'
    : 'Waiting for the test feed to reconnect…';
});

stream.onerror = () => {
  status.textContent = stream.readyState === EventSource.CLOSED
    ? 'Stream unavailable. Check the service URL and deployment.'
    : 'Connection interrupted. Reconnecting…';
};

function disconnect() {
  stream.close();
  animation?.cancel();
  status.textContent = 'Disconnected';
}
window.addEventListener('pagehide', disconnect, { once: true });
// In a component-based app, also call disconnect() when the component unmounts.
```

Keep the `Map` when displaying several stocks: a batch contains changed symbols, so replacing the entire display with each batch could remove unchanged prices. Updating text inside existing ticker elements also avoids restarting the scrolling animation on each event.

A complete [standalone ticker example](examples/live-ticker.html) is available with service-address and symbol controls.

### 3. Switch to production prices

Change the `EventSource` URL to your chosen filter:

```javascript
const stream = new EventSource(`${api}/api/v1/tickers/stream?symbols=NVDA,AAPL`);
```

Use `connected` from the `status` event for production-feed status; the FAKEPACA example uses `testConnected`. The price-handling code works for either route.

Production updates require the service's production feed to be enabled and receiving trades. FAKEPACA runs separately and is enabled by default, including outside market hours. Inspect trade timestamps: a connected feed can still have an old cached price when no new trades arrive.

### 4. Handle connection changes

- Listen for the named `ticker.updated` and `status` events with `addEventListener`. `onmessage` does not receive these named events.
- A new connection receives connection status and any available cached prices, followed by changed selected prices about once per second. Rapid trades can be combined into the latest price; this is not a record of every individual trade.
- `EventSource` reconnects automatically after an interrupted connection, using the server's three-second retry interval. A reconnect receives current cached prices, not a replay of missed events.
- `status` events report upstream changes and keep idle connections alive. An open browser connection does not by itself prove that fresh prices are arriving.
- Call `stream.close()` when the page or component no longer needs updates. Closing the connection unsubscribes that listener.

### Troubleshooting

| Problem | What to check |
| --- | --- |
| Stream returns 404 | Check the service URL and whether the deployed version includes the stream routes. |
| Stream returns 400 | Check symbol names against `/api/v1/tickers`; the test route accepts only FAKEPACA. |
| Stream opens but no test price appears | Check `testEnabled` and `testConnected` at `/api/v1/stream/status`. |
| No production updates | Check `enabled`, `connected`, selected symbols, and whether the market feed is producing trades. |
| Displayed price looks old | Inspect the trade's `timestamp`; live cache values can remain available during outages or after market close. |

## API reference

All endpoints use GET and are public, with unrestricted browser-origin access. No credentials or custom request headers are required. Responses are JSON except event streams, which use `text/event-stream`. Dates use ISO 8601 with an offset. Symbol paths and filters are trimmed and normalized to uppercase.

The JavaScript examples below use the `api` base-address constant from the user guide.

| Path | Purpose |
| --- | --- |
| `/health` | Check whether the HTTP service is running. |
| `/api/v1/tickers` | List supported stocks, the test symbol, and history feeds. |
| `/api/v1/tickers/stream` | Subscribe to live prices for chosen symbols. |
| `/api/v1/tickers/test/stream` | Subscribe to FAKEPACA test prices. |
| `/api/v1/stream/status` | Read feed state and the active listener count. |
| `/api/v1/tickers/{symbol}/live` | Read one symbol's latest cached trade. |
| `/api/v1/tickers/{symbol}/bars` | Read paginated five-minute price history. |
| `/api/v1/tickers/{symbol}/latest` | Read the latest stored completed five-minute bar. |

### Health

`GET /health` returns HTTP 200:

```json
{"status":"ok"}
```

This checks the running HTTP process, not feed connectivity, stored history, or event delivery.

### Supported symbols

`GET /api/v1/tickers` returns HTTP 200:

```json
{
  "symbols": ["NVDA", "MU", "AMD", "AAPL", "SPCX", "AMZN", "TSLA", "MSFT", "META", "GOOGL", "AVGO", "SNDK", "DELL", "GOOG", "INTC", "INSM", "LLY", "ORCL", "LRCX", "GEV", "MRVL", "AMAT", "PLTR", "CRWV", "NBIS"],
  "testSymbol": "FAKEPACA",
  "historyFeeds": ["sip", "iex"]
}
```

The stock list is fixed and does not refresh automatically. FAKEPACA is available for live reads and subscriptions, never historical routes.

### Live subscriptions

`GET /api/v1/tickers/stream?symbols=NVDA,AAPL`

`GET /api/v1/tickers/test/stream`

Both return HTTP 200 with `Content-Type: text/event-stream` and disabled response caching/buffering. Use `EventSource`, not a JSON `fetch`, to consume the continuing response.

| Query | Default | Rules |
| --- | --- | --- |
| `symbols` | All production stocks on the normal route; FAKEPACA on the test route | Comma-separated catalog symbols. Names are trimmed, uppercased, and deduplicated. Unknown symbols and empty entries inside a list return 400. Missing/blank input uses the default. The test route rejects production symbols. |

The normal route can explicitly include FAKEPACA. There is no `feed` query: production symbols use the service's primary feed; FAKEPACA uses its separate test feed.

#### Price event: `ticker.updated`

The event's `data` is JSON in this shape (illustrative values):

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
| `id` | Publication identifier. The same broadcast shares an ID across listeners, though each listener's filtered data can differ. Initial snapshots have their own IDs. |
| `type` | `ticker.updated`. |
| `sentAt` | Publication creation time. |
| `data` | Selected latest trades that changed since the listener's previous event. |
| `data[].feed` | `iex`, `sip`, or `test`. |
| `data[].symbol` | Stock symbol or FAKEPACA. |
| `data[].price` | Trade price. |
| `data[].size` | Shares in this trade, not cumulative volume. |
| `data[].timestamp` | Time of the trade, for freshness checks. |

Available cached prices are sent on connection. Later updates arrive about once per second when selected prices change; empty batches are not sent. Slow listeners receive the latest state without blocking other listeners. Intermediate prices can be combined. There is no historical event replay or `Last-Event-ID` resume support. Live cache values reset when the service restarts.

#### Connection event: `status`

Its JSON contains:

| Field | Meaning |
| --- | --- |
| `enabled`, `feed`, `connected` | Primary production-feed configuration and connection state. |
| `testEnabled`, `testConnected` | FAKEPACA test-feed configuration and connection state. |
| `symbols` | This connection's normalized symbol filter. |
| `timestamp` | Status publication time. |

Status is sent at connection, when upstream connection state changes, and periodically while idle. The server requests a three-second reconnect interval. Opening and closing the stream subscribes and unsubscribes; there are no registration or deletion endpoints, listener caps, or subscription rate limits.

### Service feed status

`GET /api/v1/stream/status` returns HTTP 200. Example:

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

Feed fields have the meanings given above. `listenerCount` is the number of active subscriptions on this service instance, across both stream routes. `intervalSeconds` is the nominal broadcast interval. Connection status does not establish that historical writes are succeeding.

### Latest live trade

`GET /api/v1/tickers/{symbol}/live`

```javascript
const response = await fetch(`${api}/api/v1/tickers/FAKEPACA/live`);
if (!response.ok) throw new Error(`HTTP ${response.status}`);
const { connected, data } = await response.json();
```

HTTP 200 response:

```json
{
  "connected": true,
  "data": {
    "feed": "test", "symbol": "FAKEPACA", "price": 140.47,
    "size": 5, "timestamp": "2026-12-04T20:59:42.123Z"
  }
}
```

`data` uses the same trade fields as a price event. `connected` describes the symbol's upstream stream, not its cached price's freshness. Cached trades remain readable during reconnection. Responses use `Cache-Control: no-store`.

Before a known symbol receives a trade, the route returns HTTP 404 with `{"error":"No live trade received for this symbol.","enabled":true}` (or `enabled:false` if its feed is disabled). Unknown symbols also return 404.

### Historical five-minute bars

`GET /api/v1/tickers/{symbol}/bars`

| Query | Default | Rules |
| --- | --- | --- |
| `feed` | `sip` | `sip` or `iex`, lowercase; stored separately. |
| `from` | Unbounded | Inclusive lower timestamp bound, ISO 8601 with an offset. |
| `to` | Unbounded | Exclusive upper timestamp bound, ISO 8601 with an offset. |
| `limit` | `78` | Integer from 1 to 1,000 rows per page. |

When both bounds are supplied, `from` must precede `to`. Use `Z` for UTC; encode `+` as `%2B` in positive timezone offsets. An empty range does not trigger a download or backfill.

Example request:

```javascript
const query = new URLSearchParams({
  feed: 'sip', from: '2026-12-04T14:30:00Z', to: '2026-12-04T21:00:00Z', limit: '1'
});
const response = await fetch(`${api}/api/v1/tickers/NVDA/bars?${query}`);
if (!response.ok) throw new Error(`HTTP ${response.status}`);
const page = await response.json();
```

HTTP 200 response, with illustrative prices:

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

Rows are newest first. `timestamp` is the UTC-aligned interval start. `open`, `high`, `low`, and `close` are prices; `volume` is shares; `trade_count` is the number of trades; nullable `vwap` is the volume-weighted average price. Imported prices are raw/unadjusted. Missing source intervals are not fabricated, and the timeframe is always `5Min`.

**Pagination:** keep symbol/feed/from/limit unchanged and set `to` to `nextTo` using `URLSearchParams` to encode it. The exclusive upper bound avoids duplicate boundary rows. Stop at `nextTo:null`. A full final page can lead to one extra empty page. Empty history returns HTTP 200 with `data:[]` and `nextTo:null`. Reverse rows for charts that need oldest-first order.

Live bars become eligible for storage about one minute after each interval closes. Partially observed startup/reconnect intervals are skipped; outages or exhausted storage retries can leave gaps. Gaps are not recovered automatically. Collection continues regardless of listener count.

### Latest stored bar

`GET /api/v1/tickers/{symbol}/latest?feed=sip`

Supports the optional `feed` query above. HTTP 200 returns one bar object matching a historical `data[]` item, without the surrounding envelope. No matching bar returns 404.

This is a completed five-minute bar rather than a live trade. Its timestamp can be old after market close or an outage. Use `feed=iex` for bars collected by an IEX production stream; the default `sip` does not combine feeds.

### Errors

| Status | Meaning |
| --- | --- |
| `400` | Invalid query values, unknown filter symbols, or production symbols on the test route. |
| `404` | Unknown symbol, unavailable latest bar/trade, or nonexistent route. |
| `503` | Historical storage is unavailable, missing configuration, or returned an invalid response. |

Validation/storage failures can use Problem Details JSON; binding failures and unknown routes can have different bodies. Error responses do not expose upstream credentials or storage response bodies.
