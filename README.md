# TradeFlow

A Persian, real-time trading simulator built with Angular and .NET 10.
Run two browser tabs to see price-time priority, partial fills and cancellations.
All instruments and identities are synthetic. No broker account or money is involved.

[Performance data](docs/performance/README.md) · [Desktop](docs/screenshots/dashboard.png) · [Mobile](docs/screenshots/mobile.png) · [Persian design](docs/TradeFlow-Analysis-FA.md) · [CI](.github/workflows/ci.yml)

![TradeFlow dashboard with live quotes and open orders](docs/screenshots/dashboard.png)

## What to look for

A buyer asks for 12 lots at a limit of 102. Two sellers at 100 fill in arrival order, then a third seller at 101 fills the last three lots. The buyer pays an average of 100.25. Resubmitting the same request returns those three fills without creating another trade.

* [Run the C# example](#sweep) or [try a partial fill in two tabs](#two-window-demo).
* Follow the [request key check](src/TradeFlow.Core/TradeEngine.cs) and [price-level queues](src/TradeFlow.Core/OrderBook.cs). The example uses an in-memory engine. The API persists request results in SQL Server.
* Inspect the [two-hour API run](docs/performance/soak/README.md). The driver verified 720,000 one-lot fills across 120 resting orders. The projection caught up and the outbox drained. At roughly 100 fills/s, scheduled-to-response P95 was 83 ms and P99 was 13.82 s, above the one-second target. These measurements include client backlog and exclude live feed subscribers.

## Quick start

Use a clean checkout on an x64 machine with Git, PowerShell 7.2+, Node 24.15+ (24.x) with
npm, .NET 10 SDK and Docker Compose v2+ running Linux containers. The stack
uses SQL Server 2022 Developer for development and testing. Running it sets
ACCEPT_EULA=Y for that container. Review the [SQL Server license](https://go.microsoft.com/fwlink/?linkid=857698) first.

From the repository root:

```powershell
pwsh -File tools/stack.ps1
```

Open [the dashboard](http://127.0.0.1:5080/) and follow the
[two-window demo](#two-window-demo). The script builds the Angular assets and
.NET Release publish output on the host. Docker builds the runtime image from
that output and starts the API with the UI, SQL Server, RabbitMQ and Redis.
For a machine with npm installed as a JS file, pass `-NpmCli` with its absolute path.
Run `pwsh -File tools/stack.ps1 -Stop` to stop without removing data.

Only loopback ports are published: 5080 (app), 14339 (SQL), 5679 (AMQP) and
6398 (Redis). Override with TF_PORT, TF_SQL_PORT, TF_AMQP_PORT and TF_REDIS_PORT.
The script generates two local passwords in the ignored .tradeflow.local file.
Keep it private and retain it with the SQL volume. Alternatively supply both
TF_SQL_PASSWORD and TF_APP_PASSWORD before first startup. The API uses a
dedicated database login for migrations and data access. This setup is for
local use with disposable credentials. Never expose demo accounts on a public host.

## How it works

```mermaid
flowchart LR
  UI[Angular] -->|HTTP| API[ASP.NET Core]
  API --> Q[Bounded per-symbol channel]
  Q --> E[Single writer and matching engine]
  E --> SQL[(SQL Server journal and outbox)]
  SQL --> R[RabbitMQ]
  R --> V[Inbox and read model]
  V --> Cache[(Redis depth)]
  V --> H[SignalR]
  H --> UI
```

* Price then arrival sequence determines priority. Fills use the resting price.
  An incoming order stops at a self-cross. The same request key returns the original receipt.
* SQL commits command results and public frames together. After a fault the writer
  reconstructs committed state before admitting more work.
* The relay publishes in order. Inbox deduplication and gap recovery make retries
  safe. Redis is optional for correctness.
* GET /health checks symbol readiness. GET /api/v1/symbols/DEMO/ops with
  `Authorization: Bearer demo-operator` exposes queue depth, service time and
  publication lag. This identity cannot submit orders.
* The default deployment is one application instance with bounded per-symbol
  command history, no multi-process SignalR backplane and no archival job.
  Database files, retained outbox rows and snapshots grow with use.

## Verification

GitHub Actions builds the frontend and backend on push and pull request. It starts
an isolated SQL Server, broker and cache, runs .NET, feed and Playwright tests,
then checks the container with a short HTTP workload. Manual runs also measure
the engine. See the run artifacts for test results, screenshots and measurements.
The [performance guide](docs/performance/README.md) includes the raw sample,
hardware, inputs and limitations.

## Native development and tests

The following is an alternative to the full stack. First stop the containerized
app to free port 5080. The native API uses a separate LocalDB database.

Install the .NET 10 SDK and SQL Server LocalDB (tested with SQL Server 2025).
The full suite also uses Docker Compose for RabbitMQ and Redis, Node 24.15+ (24.x) and npm.
Browser tests use Windows, Chrome, sqlcmd and the default LocalDB instance. For another SQL Server see the configuration below.
From the repository root:

```sh
docker compose up -d --wait
npm --prefix web ci
npm --prefix web run build
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
node --test client/market-feed.test.mjs
npm --prefix web test
dotnet run --project src/TradeFlow.Api -c Release --no-build
```

The xUnit suite includes 18 named fixtures, deterministic re-execution, contract tests
and 10 seeded runs of 1,000 commands against an independent stable-sort model.

## Sweep

From a C# console project referencing src/TradeFlow.Core:

```csharp
using System;
using TradeFlow.Core;

TradeEngine engine = new();
void Ask(string owner, string id, long qty, long price) =>
    engine.Execute(new PlaceOrder("DEMO", owner, id, id, Side.Sell,
        OrderKind.Limit, TimeInForce.GTC, qty, price));

Ask("a", "S1", 5, 100);
Ask("b", "S2", 4, 100);
Ask("c", "S3", 6, 101);
PlaceOrder buy = new("DEMO", "d", "r4", "B1", Side.Buy,
    OrderKind.Limit, TimeInForce.GTC, 12, 102);
Receipt receipt = engine.Execute(buy).Receipt;
foreach (Execution fill in receipt.Executions)
    Console.WriteLine($"{fill.MakerOrderId}: {fill.Quantity} @ {fill.PriceTicks}");
Console.WriteLine(receipt.Order!.AveragePrice); // 100.25
Console.WriteLine(engine.Execute(buy).NewEvents.Length); // 0
```

S1 fills 5 at 100, S2 fills 4 at 100 and S3 fills 3 at 101.
Three lots remain on S3. Historical receipts retain their original executions.
Consume Outcome.NewEvents for fresh effects only.

## Design and limits

Serialize all access to an engine. DEMO and ALT have independent sequences.
Maker price and FIFO within each price determine fills. Self-cross cancels
the incoming remainder. Limit supports GTC and IOC. Market requires IOC.

Sorted price levels cost O(log L) for insertion or removal over L levels.
An indexed cancellation unlinks a node in expected O(1), plus tree removal
if empty. Matching F makers costs O((F+1) log(L+2)) including best-level
lookups. OpenOrders copies O(N) active orders. VerifyInvariants scans history
and open levels and runs automatically in Debug.

## M2 local HTTP demo

Run `dotnet run --project src/TradeFlow.Api -c Release --no-build` after building.
Open [TradeFlow.http](TradeFlow.http) and execute requests in order against
`http://127.0.0.1:5080`. Use DEMO or ALT. Public book and trades require no token.
Private endpoints accept the local demo tokens demo-a through demo-d as Bearer
credentials. These are public test identities. Keep the process on loopback.
Send an Idempotency-Key for every POST. Retry with the identical body and key
after a timeout. Disconnecting after admission does not withdraw a command.

Each symbol has its own single reader and 1,024 waiting slots. Full queues
return 503 with Retry-After in seconds. Readers see immutable snapshots after
each commit. Public trades retain the newest 100 fills. Book reads aggregate open
orders in the working set. Private order pages and fill details query SQL by owner. Only the API persists state. A standalone
TradeEngine used by the console example starts empty.

## M3 persistence

The default Windows connection uses integrated authentication against
`(localdb)\MSSQLLocalDB`. On first API startup the application creates a dedicated
`TradeFlow` database if absent and applies [001](src/TradeFlow.Api/Sql/001.sql) [002](src/TradeFlow.Api/Sql/002.sql) and [003](src/TradeFlow.Api/Sql/003.sql)
in a transaction protected by a migration lock. Further starts check the schema version.
For a different server provision an empty database with compatibility level 130+
and set `ConnectionStrings__TradeFlow` to its writable primary connection string
before running. The migration requires DDL permissions. Keep credentials outside Git.

Each symbol holds a SQL session lock. A second writer, incompatible version, sequence
gap or inconsistent replay disables that symbol (HTTP 503). Inspect the critical log,
resolve the cause and restart. Missing database connectivity at migration stops startup.
There is no automatic fallback to an empty book.

New LocalDB and Compose databases refresh SQL statistics asynchronously.
Existing databases retain their settings. A database owner can run
[async-stats.sql](tools/async-stats.sql) against the dedicated application database.
See the [P99 investigation and two-hour results](docs/performance/tail/README.md).

1. The single writer rebuilds a fixed 2 MiB presence bitmap per symbol from
   SQL at recovery and sets bits after commit. A clear bit rules out a prior
   owner/request pair. Two set bits require a SQL lookup, including hash
   collisions. Uncertain commits always check SQL after recovery.
   An exact retry returns the saved receipt and original rejection trace if applicable.
2. The private engine computes the result and prepares an immutable read view.
   SQL conditionally advances the sequence and writes the command, receipt, changed
   orders, fills, events and one pending public market frame in one transaction.
3. Only a successful commit publishes the read view. An uncertain result blocks the
   queue while the worker reconnects, rebuilds state and checks the stored key.
   A missing receipt returns 503 WriteNotCommitted. Retry with the same key.
4. Every 1,000 sequenced commands the same transaction stores a versioned checkpoint.
   Recovery checks retained outbox coverage and compares checkpoint-era fills with
   their receipts. It restores FIFO by acceptance sequence, then replays
   subsequent commands and checks receipts and fills. Without a checkpoint it starts
   at sequence 1. Replay never appends events or outbox rows.

Format 3 checkpoints retain open orders, orders accepted in the last 32 commands
and the 100 most recent public fills. Existing format 1 checkpoints remain readable.
Closed IDs and owners are reconstructed from Orders to preserve duplicate rejection
and cancellation permissions. This map grows with the session. Historical fills
stay in SQL. Older servers cannot open format 3, so upgrade all readers before
writing new checkpoints. A rollback requires a compatible reader or database restore.

BatchSize defaults to 1. Set it to 2–32 to share a durable transaction among
queued commands of one symbol. No artificial collection delay is added.
A repeated key starts another group. A failed group can require retry of every
member. No receipt is returned before commit. The same setting lets the relay
publish a contiguous prefix as a JSON array of public frames. Consumers accept
single frames and arrays. Upgrade the consumer before enabling batches.
The HTTP and SignalR contracts remain per order and per frame.

See the [two-hour soak](docs/performance/soak/README.md) for measured settings and limitations.

Use `-- --Port=5081 --QueueCapacity=128 --SnapshotInterval=500 --MaxCommands=100000`
after the run command to override defaults. The default 100,000 command limit per
symbol includes rejections and now survives restart. At the limit existing keys still
work. Increase MaxCommands and restart to admit more. History and checkpoints grow
with use. The meter TradeFlow.Market reports preparation time and allocations
(`tradeflow.prepare`, `tradeflow.prepare.allocations`), excluding SQL and serialization.
The M4 relay continues from unsent outbox rows on startup.

### Integration tests

The API tests use real Kestrel and SQL Server. Each test creates and drops its own
randomly named TradeFlowTest database. They never use the application database.
Set `TRADEFLOW_TEST_SERVER` to a dedicated test server connection string with
create/drop database permissions if LocalDB is unavailable. To run only the
in-memory engine tests use `dotnet test tests/TradeFlow.Core.Tests`.

The suite injects failures immediately before commit and after commit before
response, checks table counts, restarts the HTTP host, tests competing writers,
checks isolation during pending writes and detects inconsistent replay and checkpoints.

## M4 live delivery

Run `docker compose up -d --wait` before starting the API. Compose binds RabbitMQ
to 127.0.0.1:5679 and Redis to 127.0.0.1:6398. The broker uses a named volume.
Use `docker compose stop` to pause the two services. Keep the volume while SQL has
confirmed messages awaiting consumption. Override endpoints using `Live__Broker`
(AMQP URI) and `Live__Redis` (StackExchange.Redis configuration). Each database
gets a persistent namespace. If overriding `Live__Prefix`, keep it unique and
stable. `Live__Enabled=false` pauses delivery while writes accumulate.

* One relay per writable symbol publishes persistent public frames in sequence
  to a durable queue. It marks Sent only after the broker confirms a routed
  publish. A failed publish keeps the head pending. Retrying can duplicate a delivery.
* The consumer verifies the payload against SQL, advances MarketViews and inserts
  the market-v1 Inbox key in a single transaction before acknowledging RabbitMQ.
  A sequence gap is filled in order using retained outbox rows. Keep this history
  until a retention and rebuild policy is in place.
* On an empty broker queue the consumer checks for a confirmed but unapplied
  next frame and repairs it from SQL. This works even without another order.
* MarketViews stores the top ten levels and up to 100 newest fills. Redis caches
  depth only, keyed by namespace, symbol and sequence for two minutes. Missing, unordered, crossed or malformed depth
  triggers a read from SQL and repairs the cache. For deeper books or projection lag HTTP uses
  the committed in-process snapshot to preserve read-after-write behavior.
* Pending notifications survive restart. A crash between broadcast and marking
  Notified can repeat up to 16 frames. A single broadcaster marks only
  a successfully sent prefix. A matching confirmed delivery updates Sent and
  the projection in the same SQL transaction before acknowledgement. Deduplicate public frames by symbol and sequence,
  private updates by symbol, sequence and order ID. This implementation targets
  one local API process. It has no distributed SignalR backplane.

### Client contract

Connect to `/hubs/market`, subscribe to `MarketFrame`, then invoke `Join("DEMO")`
or `Join("ALT")`. Each frame contains symbol, seq, bids, asks and trades for that
command. The two sides replace the previous top ten levels, including on rejected
commands. The snapshot endpoint returns up to 100 trades newest first. The client
helper buffers while joining, reloads on gaps and rejoins after reconnect.

```js
import { marketFeed } from "./client/market-feed.mjs";
// Supply the SignalR JS client, render(state) and stale(error) from the UI.
const hub = new signalR.HubConnectionBuilder()
  .withUrl("/hubs/market").withAutomaticReconnect().build();
const feed = marketFeed(hub, "DEMO", async symbol => {
  const response = await fetch("/api/v1/symbols/" + symbol + "/snapshot");
  if (!response.ok) throw Error("Snapshot unavailable");
  return response.json();
}, render, stale);
await feed.start();
```

Connect separately to `/hubs/orders` with an accessTokenFactory returning a demo
token such as `demo-a`. The server chooses the owner group. OrderUpdated carries
symbol, seq and that owner's order status and quantities. Refresh private orders
over HTTP after reconnect. Historical M3 frames contain no private updates.

LiveTests uses isolated queue names and real services. It checks group isolation,
duplicate and out-of-order delivery, broker unavailability, cache deletion and
the ten-level limit. ProjectionTests covers M3 upgrades and transaction rollback.

## M5 dashboard

Open [TradeFlow](http://127.0.0.1:5080/) after starting the API. Angular builds
into the API project under `wwwroot/trading`. Assets, including Vazirmatn, are
served from the same origin. Rebuild the web project before publishing the API.
Generated assets are ignored in Git. For a fresh clone use the commands above.

### Two-window demo

1. Open two tabs and select the same empty symbol. Pick trader A and trader B
   using the header. Each tab keeps its own session. An observer can only view
   the public order book and tape.
2. As A place a GTC sell for five lots at 100. As B send a market buy for three.
   Market orders always use IOC. Two lots remain at 100.
3. Expand A's sequence number to see fill IDs, prices and quantities. Cancel the
   remainder. Check both tabs for the same final sequence and empty ask side.

The demo accounts are freely selectable local test identities. Use synthetic data
only. A stale connection blocks new orders. After reconnect, the feed rejoins the
symbol and refreshes the snapshot and personal orders. A missing command response
keeps the original request body, key and cancel target in tab session storage.
Retry from that tab after a reload. Closing the tab ends the session.

### Browser acceptance

Run `npm --prefix web test` after both Release builds with Compose running.
Playwright starts its own API on a free port, creates a temporary LocalDB database
and isolated queues, then removes them. The suite restarts only that test API.
It exercises partial fills, cancellation, observer isolation, a lost HTTP receipt
after commit, same-key retry, FIFO, mobile layouts, expiry and self-trade prevention.
Screenshots are written under `web/test-results`.
