# Trading Bot v2

A C# market-data project with two intended uses: record one-minute stock price bars in Supabase and serve those bars to your personal websites through an HTTP API. The completed 2026 import is archived in a separate recovery tool.

## What works today

**This repository currently contains a console application, not a running HTTP API.** There is no API base URL, listening port, REST endpoint, or Swagger page yet. Historical Supabase writes are isolated in the archived recovery tool. The HTTP examples later in this document describe a proposed contract; they will not work against the current executable.

| Capability | Current status |
| --- | --- |
| List the 25 stock symbols plus a test symbol | Implemented |
| Connect and send credentials to Alpaca's test WebSocket | Implemented |
| Subscribe to `FAKEPACA` trades and print a sample | Implemented |
| Assemble fragmented WebSocket text messages | Implemented |
| Collect live one-minute stock bars continuously | Not implemented |
| Import historical bars into Supabase and verify counts | Completed; archived recovery tool only |
| Serve data to a website over HTTP | Not implemented |
| Backfill 2026 one-minute bars once | Completed; separated from the app |

## Quick start

Run these PowerShell commands from the repository root. Install a .NET 10 SDK first; the project targets `net10.0`.

```powershell
dotnet restore .\trading-bot-v2\trading-bot-v2.csproj
dotnet build .\trading-bot-v2\trading-bot-v2.csproj -warnaserror
dotnet run --project .\trading-bot-v2\trading-bot-v2.csproj -- --list-tickers
```

Listing symbols does not connect to Alpaca or load credentials. It prints 26 comma-separated symbols and exits.

### Configure the connection test

Store your own Alpaca credentials using the project's existing .NET user-secrets configuration:

```powershell
dotnet user-secrets set "Alpaca:Key" "YOUR_ALPACA_KEY_ID" --project .\trading-bot-v2\trading-bot-v2.csproj
dotnet user-secrets set "Alpaca:Secret" "YOUR_ALPACA_SECRET" --project .\trading-bot-v2\trading-bot-v2.csproj
dotnet run --project .\trading-bot-v2\trading-bot-v2.csproj
```

Replace the placeholders locally. The current `CredentialsManager` reads only .NET user secrets; environment variables and `appsettings.json` are not wired up. User secrets keep credentials outside the repository but are local development storage, not an encrypted production secret store.

The program connects to `wss://stream.data.alpaca.markets/v2/test`, validates the connection and authentication responses, subscribes to `FAKEPACA` trades, and exits after receiving the first matching trade. Setup times out after 15 seconds; the complete test is limited to 30 seconds. It does not run a continuous collector.

On a successful session, output resembles:

```text
Alpaca: connected and authenticated.
Subscription: [...subscription acknowledgement...]
First trade: [...trade data...]
```

These are console labels followed by raw upstream JSON, not responses from your own HTTP API. The program checks event types, rejects upstream errors, and only labels confirmed authentication as successful. Stop a waiting connection with Ctrl+C.

## Archived 2026 backfill

The 2026 SIP import is complete: 4,365,585 one-minute bars across all 25 stocks. `FAKEPACA` was excluded. The backfill is now a separate, disabled-by-default recovery tool under [tools/Backfill2026](tools/Backfill2026/README.md).

The main application has no backfill code or dependency on the tool. Passing the old `--backfill-2026` argument is rejected before credentials are read or any connection opens. Building the solution never executes imports. The standalone tool refuses to create new jobs, and existing completion markers prevent already completed symbols from being imported again.

See the tool's README only if recovery of an interrupted existing import is required. Keep the existing Supabase data and completion records intact; do not reapply the original schema migration.

Offline checks (fake HTTP only):

```powershell
dotnet build trading-bot-v2.sln -warnaserror
dotnet run --project tests/BackfillChecks/BackfillChecks.csproj
```

## Ticker catalog

The fixed list in [TickerCatalog.cs](trading-bot-v2/TickerCatalog.cs) is based on [Gainbot's 2026 year-to-date ranking by dollar trading volume](https://gainbot.ai/market-movers/ytd/active), as of November 25, 2026 close. It is a dated snapshot, not a completed full-year ranking or a ranking by shares traded. It does not update automatically.

```text
NVDA, MU, AMD, AAPL, SPCX, AMZN, TSLA, MSFT, META, GOOGL,
AVGO, SNDK, DELL, GOOG, INTC, INSM, LLY, ORCL, LRCX, GEV,
MRVL, AMAT, PLTR, CRWV, NBIS, FAKEPACA
```

| C# member | Contents |
| --- | --- |
| `TickerCatalog.Stocks` | The 25 stock symbols, in ranking order |
| `TickerCatalog.TestSymbol` | `FAKEPACA` |
| `TickerCatalog.All` | All 26 symbols, with `FAKEPACA` last |

`FAKEPACA` is a synthetic test symbol. Keep it on Alpaca's test feed and separate from real stock subscriptions and stored production prices. The existing program subscribes only to this test symbol; adding stocks to the catalog does not subscribe to them. See [Alpaca's test-stream documentation](https://docs.alpaca.markets/us/docs/streaming-market-data).

## Current C# interface

The connection classes are in the global namespace. These methods can be used from C# code in this project; they are not network endpoints that JavaScript can call.

| Member | Behavior |
| --- | --- |
| `new AlpacaConnectionManager()` | Creates a manager with its own WebSocket; the endpoint is currently fixed to the test stream |
| `ConnectAsync(CancellationToken = default)` | Opens the connection and validates server authentication before returning |
| `SubscribeToTradesAsync(string tickerSymbol, CancellationToken = default)` | Sends a trade subscription for one symbol; returns without reading the acknowledgement |
| `ReceiveMessageAsync(CancellationToken = default)` | Receives one complete text message and returns its raw UTF-8 text |
| `Dispose()` | Releases the socket; does not perform a graceful closing handshake |

The abstract `ConnectionManager` contract includes connection, reception, and disposal. `SubscribeToTradesAsync` belongs specifically to `AlpacaConnectionManager`.

For example, this connection test adds a timeout and checks authentication before subscribing:

```csharp
using System.Text.Json;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
using var connection = new AlpacaConnectionManager();
await connection.ConnectAsync(timeout.Token);

// ConnectAsync has already consumed and validated the setup responses.

await connection.SubscribeToTradesAsync(TickerCatalog.TestSymbol, timeout.Token);
Console.WriteLine(await connection.ReceiveMessageAsync(timeout.Token));
Console.WriteLine(await connection.ReceiveMessageAsync(timeout.Token));
```

Use this as an alternative entry-point example, rather than appending it after the existing sample. Messages contain JSON arrays; a single message may contain multiple events. A receiving application must distinguish subscription acknowledgements, errors, and data. Do not start overlapping receive operations on the same manager.

Missing or blank credentials raise an InvalidOperationException when first accessed. A remote close, non-text message, or socket failure can raise `WebSocketException`. Cancellation can raise `OperationCanceledException`. The current program has no reconnection or retry policy.

## Intended end-to-end data flow

```text
Alpaca live feed -> background collector -> Supabase one-minute bars
                                                   |
                                              your HTTP API
                                                   |
                                         your personal websites

Alpaca test feed -> FAKEPACA connection checks (separate)
```

The collector will subscribe to minute bars, retain OHLC prices, volume, trade count, and volume-weighted average price, and update an existing bar when a correction arrives. Storage should identify a bar by feed, symbol, and minute start time. Your API will read stored data so website requests do not open their own Alpaca connections.

Your websites will not need Alpaca or privileged Supabase credentials. You do not plan to issue API keys to consumers. Hosting access restrictions still need to be chosen when the HTTP server is built: a publicly reachable URL can be requested by others even if only your projects use it. CORS controls browser access and is not authentication.

The archived recovery tool documents the existing Supabase settings and schema. A live collector and website-facing read API remain to be implemented.

## Proposed HTTP API — not implemented

This section is a concrete integration target for the next implementation, not an assertion that these routes exist. The base URL, deployment, access controls, CORS settings, and response contract must be implemented before a website can use these examples.

For illustration, assume a future local server at `http://localhost:5000` with read-only JSON endpoints:

| Method and path | Proposed response |
| --- | --- |
| `GET /api/v1/tickers` | Configured feed, 25 production symbols, and a separate test symbol |
| `GET /api/v1/tickers/{symbol}/latest` | Latest stored completed one-minute bar for one stock |
| `GET /api/v1/tickers/{symbol}/bars` | Stored bars for one stock, newest first |

Proposed history query parameters:

| Parameter | Format | Proposed rule |
| --- | --- | --- |
| `from` | ISO 8601 timestamp with UTC offset | Optional inclusive lower bound |
| `to` | ISO 8601 timestamp with UTC offset | Optional exclusive upper bound; greater than `from` |
| `limit` | Integer | Default 390; minimum 1, maximum 1,000 |

Symbols would be case-insensitive, normalized to uppercase, and checked against the configured production watchlist. `FAKEPACA` would remain a connection-test symbol rather than a production price endpoint. History would cover only collected data; no backfill is assumed. The first version would use bounded responses, with no pagination token promised.

### Proposed requests and response shape

These commands are examples for the future server:

```powershell
curl.exe "http://localhost:5000/api/v1/tickers"
curl.exe "http://localhost:5000/api/v1/tickers/NVDA/latest"
curl.exe "http://localhost:5000/api/v1/tickers/NVDA/bars?from=2026-12-04T14:30:00Z&to=2026-12-04T21:00:00Z&limit=390"
```

Proposed catalog response:

```json
{
  "feed": "iex",
  "symbols": ["NVDA", "MU", "AMD", "AAPL", "SPCX", "AMZN", "TSLA", "MSFT", "META", "GOOGL", "AVGO", "SNDK", "DELL", "GOOG", "INTC", "INSM", "LLY", "ORCL", "LRCX", "GEV", "MRVL", "AMAT", "PLTR", "CRWV", "NBIS"],
  "testSymbol": "FAKEPACA"
}
```

Proposed latest-bar response, using illustrative prices:

```json
{
  "feed": "iex",
  "symbol": "NVDA",
  "timestamp": "2026-12-04T20:59:00Z",
  "open": 140.25,
  "high": 140.60,
  "low": 140.10,
  "close": 140.45,
  "volume": 12345,
  "tradeCount": 78,
  "vwap": 140.36
}
```

`timestamp` identifies the minute's start in UTC. OHLC and VWAP are prices; volume is shares and trade count is the number of trades. History would return an array of these objects. A latest bar would be the latest stored completed minute, not a live quote; its timestamp must remain visible so a website can identify old data after market close or a collection outage. Feed labels distinguish prices from different market-data sources.

### Proposed website integration

After the HTTP routes exist, host this example on one of your websites and replace the base URL with your deployed API URL. The API will need to allow that website's exact origin for cross-origin browser requests.

```html
<div id="stock-ticker" role="status">Loading NVDA…</div>
<script type="module">
  const apiBase = "https://YOUR-API-HOST";
  const symbol = "NVDA";
  const output = document.querySelector("#stock-ticker");

  async function refresh() {
    try {
      const response = await fetch(
        `${apiBase}/api/v1/tickers/${encodeURIComponent(symbol)}/latest`,
        { signal: AbortSignal.timeout(10000), cache: "no-store" }
      );
      if (response.status === 404) {
        output.textContent = `${symbol}: no recorded bar available`;
        return;
      }
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      const bar = await response.json();
      const time = new Date(bar.timestamp).toLocaleString();
      output.textContent = `${bar.symbol}: $${Number(bar.close).toFixed(2)} · ${time} · ${bar.feed}`;
    } catch (error) {
      output.textContent = `${symbol}: price unavailable`;
      console.error("Ticker refresh failed", error);
    }
  }

  async function poll() {
    await refresh();
    setTimeout(poll, 60000);
  }
  poll();
</script>
```

This proposes refreshing once per minute with a request timeout and no overlapping polling requests. It does not create a scrolling widget or a streaming connection. Serve the page over HTTP/HTTPS rather than opening a local HTML file, and use an HTTPS API URL for an HTTPS website. Keep provider and database secrets out of browser code.

### Proposed error handling

| HTTP status | Intended meaning | Client action |
| --- | --- | --- |
| `200` | Request succeeded; history may be an empty array | Display the returned data and timestamps |
| `400` | Invalid symbol format, time range, or limit | Fix the request |
| `404` | Unknown production symbol or no latest stored bar | Display an unavailable state |
| `503` | Storage is unconfigured or unavailable | Retry later; do not display a fabricated price |

These are future HTTP statuses, distinct from numeric error codes inside Alpaca WebSocket messages. A future server should return structured errors without exposing credentials or upstream response bodies.

## Troubleshooting the current app

| Symptom | What to check |
| --- | --- |
| `--list-tickers` works but normal startup fails | Configure both Alpaca user secrets for this exact project |
| Alpaca setup or subscription is rejected | Check credentials and the reported setup stage; upstream errors stop the sample |
| Authentication fails | Check the key ID and secret pair and the upstream error message |
| Connection limit error | Stop another process using the same Alpaca stream |
| Real tickers produce no data | The endpoint is fixed to the test stream; live subscriptions are not implemented |
| The executable stops after one trade | This is the current sample's expected behavior |
| `curl` reports connection refused | No HTTP server exists in this version |
| Old backfill argument is rejected | Expected: backfill is isolated from this application; the completed database is preserved |

## Source map

| File | Responsibility |
| --- | --- |
| [Program.cs](trading-bot-v2/Program.cs) | CLI selection and connection-test sequence |
| [TickerCatalog.cs](trading-bot-v2/TickerCatalog.cs) | Fixed production watchlist and test symbol |
| [AlpacaConnectionManager.cs](trading-bot-v2/AlpacaConnectionManager.cs) | Test-stream connection, authentication send, subscription send, and message reception |
| [ConnectionManager.cs](trading-bot-v2/ConnectionManager.cs) | Abstract connection contract |
| [CredentialsManager.cs](trading-bot-v2/CredentialsManager.cs) | Local user-secret loading |
| [BackfillCommand.cs](tools/Backfill2026/BackfillCommand.cs) | One-time historical import, retries, verification, and completion checkpoints |

XML IntelliSense documentation is generated beside the compiled assembly by `GenerateDocumentationFile`. The README and existing source documentation describe the current interface; the proposed HTTP section should be updated alongside the server implementation.
