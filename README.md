# TradeFlow

M1 is a synchronous .NET 10 matching engine for a simulated continuous market.
See the [Persian design](docs/TradeFlow-Analysis-FA.md) and [acceptance cases](docs/fixtures/matching.json).

## Run

Install the .NET 10 SDK. From the repository root:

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

All history and request keys live in memory without eviction. Restart clears
state. No durable storage, networking, account balances or live trading.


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
aggregate in memory over order history. For local memory control a session
defaults to 100,000 sequenced commands per symbol, including business rejections.
After that, previous keys still work and fresh writes return 503 SessionLimit.
Restarting discards all state. SQL durability is planned for M3.

Override settings with e.g. `-- --Port=5081 --QueueCapacity=128 --MaxCommands=5000`
after the run command. The API tests use real Kestrel on ephemeral loopback ports.
