# TradeFlow

TradeFlow is a .NET 10 simulated continuous market with a single-writer matching
engine, a local HTTP API and a SQL Server journal.
See the [Persian design](docs/TradeFlow-Analysis-FA.md) and [acceptance cases](docs/fixtures/matching.json).

## Run

Install the .NET 10 SDK and SQL Server LocalDB (tested with SQL Server 2025).
For another SQL Server see the configuration below. From the repository root:

```sh
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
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
each completed command. Public trades retain the newest 100 fills. Book queries
aggregate in memory over order history. Only the API persists state. A standalone
TradeEngine used by the console example starts empty.

## M3 persistence

The default Windows connection uses integrated authentication against
`(localdb)\MSSQLLocalDB`. On first API startup the application creates a dedicated
`TradeFlow` database if absent and applies [migration 001](src/TradeFlow.Api/Sql/001.sql)
in a transaction protected by a migration lock. Further starts check the schema version.
For a different server provision an empty database with compatibility level 130+
and set `ConnectionStrings__TradeFlow` to its writable primary connection string
before running. The migration requires DDL permissions. Keep credentials outside Git.

Each symbol holds a SQL session lock. A second writer, incompatible version, sequence
gap or inconsistent replay disables that symbol (HTTP 503). Inspect the critical log,
resolve the cause and restart. Missing database connectivity at migration stops startup.
There is no automatic fallback to an empty book.

1. The writer looks up the typed command by symbol, owner and request key in SQL.
   An exact retry returns the saved receipt and original rejection trace if applicable.
2. The private engine computes the result and prepares an immutable read view.
   SQL conditionally advances the sequence and writes the command, receipt, changed
   orders, fills, events and one pending public market frame in one transaction.
3. Only a successful commit publishes the read view. An uncertain result blocks the
   queue while the worker reconnects, rebuilds state and checks the stored key.
   A missing receipt returns 503 WriteNotCommitted. Retry with the same key.
4. Every 1,000 sequenced commands the same transaction stores a versioned checkpoint.
   Recovery checks integrity and restores FIFO by acceptance sequence, then replays
   subsequent commands and checks receipts and fills. Without a checkpoint it starts
   at sequence 1. Replay never appends events or outbox rows.

Use `-- --Port=5081 --QueueCapacity=128 --SnapshotInterval=500 --MaxCommands=100000`
after the run command to override defaults. The default 100,000 command limit per
symbol includes rejections and now survives restart. At the limit existing keys still
work. Increase MaxCommands and restart to admit more. History and checkpoints grow
with use. The meter TradeFlow.Market reports preparation time and allocations
(`tradeflow.prepare`, `tradeflow.prepare.allocations`), excluding SQL and serialization.
Outbox rows remain pending until M4. Inbox is reserved for its consumer.

### Integration tests

The API tests use real Kestrel and SQL Server. Each test creates and drops its own
randomly named TradeFlowTest database. They never use the application database.
Set `TRADEFLOW_TEST_SERVER` to a dedicated test server connection string with
create/drop database permissions if LocalDB is unavailable. To run only the
in-memory engine tests use `dotnet test tests/TradeFlow.Core.Tests`.

The suite injects failures immediately before commit and after commit before
response, checks table counts, restarts the HTTP host, tests competing writers,
checks isolation during pending writes and detects inconsistent replay and checkpoints.
