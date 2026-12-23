using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TradeFlow.Core;

namespace TradeFlow.Api.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly TestDatabase db = new();
    private readonly PlaceOrder sell = new("DEMO", "a", "s", "S", Side.Sell, OrderKind.Limit, TimeInForce.GTC, 5, 100);
    private readonly PlaceOrder buy = new("DEMO", "b", "b", "B", Side.Buy, OrderKind.Market, TimeInForce.IOC, 3, null);

    public PersistenceTests()
    {
        try { Database.Migrate(db.Settings); }
        catch { db.Dispose(); throw; }
    }
    public void Dispose() => db.Dispose();

    private Market Start(int interval = 1000, Action<FaultPoint>? fault = null, string symbol = "DEMO") =>
        new(symbol, 1024, new SqlJournal(db.Settings, symbol, interval, fault), NullLogger.Instance);

    private static Task<Decision> Run(Market market, Command input) =>
        market.Submit(input, Guid.NewGuid().ToString())!.WaitAsync(TimeSpan.FromSeconds(15));

    [Fact]
    public async Task LateOutboxFailureRollsBackMatchingAndAllowsRetry()
    {
        await using Market market = Start();
        await Run(market, sell);
        db.Change("ALTER TABLE dbo.Outbox ADD CONSTRAINT BlockSecond CHECK (Seq <> 2)");
        Assert.Equal("WriteNotCommitted", (await Run(market, buy)).Error);
        Assert.Equal(1, market.Current.Seq);
        Assert.Equal(5, market.Current.Orders["S"].Order.LeavesQty);
        Assert.Equal(1, db.Count("Commands"));
        Assert.Equal(1, db.Count("Orders"));
        Assert.Equal(0, db.Count("Executions"));
        Assert.Equal(2, db.Count("Events"));
        Assert.Equal(1, db.Count("Outbox"));
        db.Change("ALTER TABLE dbo.Outbox DROP CONSTRAINT BlockSecond");
        Assert.Equal(2, (await Run(market, buy)).Receipt!.CommandSeq);
        Assert.Equal(1, db.Count("Executions"));
    }

    [Fact]
    public async Task OutboxLevelsMatchCommittedSnapshotAcrossRecovery()
    {
        async Task Check(Market market, Command command)
        {
            long seq = (await Run(market, command)).Receipt!.CommandSeq!.Value;
            string payload = db.Scalar($"SELECT Payload FROM dbo.Outbox WHERE Symbol='DEMO' AND Seq={seq}");
            MarketFrame frame = JsonSerializer.Deserialize<MarketFrame>(payload, JsonSerializerOptions.Web)!;
            Assert.Equal(seq, frame.Seq);
            Assert.Equal(market.Current.Levels(Side.Buy, 10), frame.Bids);
            Assert.Equal(market.Current.Levels(Side.Sell, 10), frame.Asks);
        }

        await using (Market market = Start(1))
        {
            await Check(market, sell);
            await Check(market, sell with { RequestId = "s2", OrderId = "S2" });
            await Check(market, buy);
            await Check(market, buy with { RequestId = "b2", OrderId = "B2", Quantity = 0 });
        }
        await using Market restored = Start();
        await Check(restored, new CancelOrder("DEMO", "a", "cancel", "S"));
        await Check(restored, buy with { RequestId = "b3", OrderId = "B3", Quantity = 10,
            Kind = OrderKind.Limit, Tif = TimeInForce.GTC, PriceTicks = 101 });
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task FaultOnMatchingCommand(bool after)
    {
        int hits = 0;
        FaultPoint target = after ? FaultPoint.AfterCommit : FaultPoint.BeforeCommit;
        await using (Market market = Start(fault: point =>
        {
            if (point == target && ++hits == 2) throw new IOException("Simulated disconnect");
        }))
        {
            await Run(market, sell);
            Decision result = await Run(market, buy);
            Assert.True(market.Available, market.Failure?.ToString());
            Assert.Equal(2, hits);
            Assert.Equal(after ? 2 : 1, market.Current.Seq);
            Assert.Equal(after ? 2 : 5, market.Current.Orders["S"].Order.LeavesQty);
            Assert.Equal(after ? 1 : 0, db.Count("Executions"));
            Assert.Equal(after ? 2 : 1, db.Count("Commands"));
            Assert.Equal(after ? 2 : 1, db.Count("Orders"));
            Assert.Equal(after ? 4 : 2, db.Count("Events"));
            Assert.Equal(after ? 2 : 1, db.Count("Outbox"));
            if (after) Assert.Single(result.Receipt!.Executions);
            else Assert.Equal("WriteNotCommitted", result.Error);
            Decision retry = await Run(market, buy);
            Assert.Equal(2, retry.Receipt!.CommandSeq);
            Assert.Equal(after ? 2 : 3, hits);
        }
        await using Market reopened = Start();
        Assert.True(reopened.Available);
        Assert.Single((await Run(reopened, buy)).Receipt!.Executions);
        Assert.Equal(1, db.Count("Executions"));
        Assert.Equal(2, db.Count("Outbox"));
        Assert.Equal("DEMO:2:1", reopened.Current.Trades.Single().TradeId);
        string frame = db.Scalar("SELECT Payload FROM dbo.Outbox WHERE Seq=2");
        Assert.DoesNotContain("OwnerId", frame, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OrderId", frame, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, JsonDocument.Parse(frame).RootElement.GetProperty("asks")[0].GetProperty("quantity").GetInt32());
    }

    [Fact]
    public async Task CheckpointPreservesPriorityCaseSensitiveKeysAndHistoricalResponses()
    {
        string previous;
        Decision rejected;
        await using (Market market = Start(3))
        {
            previous = JsonSerializer.Serialize((await Run(market, sell)).Receipt);
            await Run(market, sell with { RequestId = "S", OrderId = "s" });
            rejected = await Run(market, buy with { RequestId = "invalid", Quantity = 0 });
            await Run(market, buy);
        }
        Database.Migrate(db.Settings);
        Assert.Equal(1, db.Count("Snapshots"));
        await using Market restored = Start(3);
        Assert.True(restored.Available);
        Assert.Equal(4, restored.Current.Seq);
        Assert.Equal(previous, JsonSerializer.Serialize((await Run(restored, sell)).Receipt));
        Assert.Equal(rejected.TraceId, (await Run(restored, buy with { RequestId = "invalid", Quantity = 0 })).TraceId);
        Assert.Equal(ResultCode.IdempotencyConflict, (await Run(restored, sell with { Quantity = 6 })).Receipt!.ResultCode);
        Assert.Equal(4, db.Count("Outbox"));
        Decision next = await Run(restored, buy with { OrderId = "B2", RequestId = "b2" });
        Assert.Equal(new[] { "S", "s" }, next.Receipt!.Executions.Select(e => e.MakerOrderId));
        await Run(restored, new CancelOrder("DEMO", "a", "cancel", "s"));
        Assert.Equal("Cancelled", restored.Current.Orders["s"].Order.Status.ToString());
        Assert.Equal("OwnerRequest", db.Scalar("SELECT Reason FROM dbo.Orders WHERE OrderId='s'"));
    }

    [Fact]
    public async Task SingleWriterAndSequenceConflict()
    {
        await using Market first = Start();
        Assert.True(first.Available);
        await using Market blocked = Start();
        Assert.False(blocked.Available);
        await using Market alt = Start(symbol: "ALT");
        Assert.True(alt.Available);
        db.Change("UPDATE dbo.Symbols SET LastCommandSeq=5 WHERE Symbol='DEMO'");
        Assert.Equal("SymbolUnavailable", (await Run(first, sell)).Error);
        Assert.False(first.Available);
        Assert.Equal(0, db.Count("Commands"));
        Assert.Equal(0, db.Count("Outbox"));
    }

    [Theory]
    [InlineData("UPDATE dbo.Commands SET EngineVersion=99")]
    [InlineData("UPDATE dbo.Symbols SET LastCommandSeq=7 WHERE Symbol='DEMO'")]
    [InlineData("UPDATE dbo.Executions SET Quantity=1")]
    [InlineData("UPDATE dbo.Events SET SchemaVersion=99")]
    public async Task CorruptJournalFailsClosed(string change)
    {
        await using (Market market = Start())
        {
            await Run(market, sell);
            await Run(market, buy);
        }
        db.Change(change);
        await using Market restored = Start();
        Assert.False(restored.Available);
        Assert.Null(restored.Submit(buy, "request"));
        Assert.Equal(2, db.Count("Outbox"));
    }

    [Fact]
    public async Task PrivateWorkingStateStaysInvisibleUntilCommit()
    {
        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new();
        await using Market market = Start(fault: point =>
        {
            if (point != FaultPoint.BeforeCommit) return;
            waiting.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        });
        Task<Decision> pending = Run(market, sell);
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(pending.IsCompleted);
            Assert.Empty(market.Current.Orders);
            Assert.Equal(0, market.Current.Seq);
        }
        finally { release.Set(); }
        Assert.Equal(1, (await pending).Receipt!.CommandSeq);
        Assert.Equal(1, market.Current.Seq);
    }

    [Theory]
    [InlineData("UPDATE dbo.Snapshots SET FormatVersion=2")]
    [InlineData("UPDATE dbo.Snapshots SET Payload=N'{}'")]
    [InlineData("UPDATE dbo.Snapshots SET Payload=JSON_MODIFY(Payload,'$.Orders.S.Order.Notional',-1) WHERE Seq=2; UPDATE dbo.Snapshots SET PayloadHash=HASHBYTES('SHA2_256',Payload)")]
    [InlineData("DELETE FROM dbo.Executions")]
    [InlineData("DELETE FROM dbo.Outbox")]
    public async Task InvalidCheckpointDisablesOnlyAffectedSymbol(string change)
    {
        await using (Market market = Start(1))
        {
            await Run(market, sell);
            await Run(market, buy);
        }
        db.Change(change);
        await using Market broken = Start();
        await using Market healthy = Start(symbol: "ALT");
        Assert.False(broken.Available);
        Assert.True(healthy.Available);
    }

    [Fact]
    public async Task ArchivedOrdersKeepOwnershipRetryAndHistoryAcrossRestart()
    {
        await using (Market market = Start(10))
        {
            await Run(market, sell);
            await Run(market, buy);
            await Run(market, buy with { RequestId = "two", OrderId = "B2" });
            for (int i = 0; i < 37; i++)
                await Run(market, buy with { RequestId = $"r{i}", OrderId = $"O{i}" });
            Assert.Equal(32, market.Current.Orders.Count);
            Assert.False(market.Current.Orders.ContainsKey("S"));
        }
        await using Market restored = Start(10);
        Assert.True(restored.Available);
        Assert.Equal(1, (await Run(restored, sell)).Receipt!.CommandSeq);
        Assert.Equal(ResultCode.DuplicateOrderId, (await Run(restored, sell with { RequestId = "again" })).Receipt!.ResultCode);
        Assert.Equal(ResultCode.OrderClosed, (await Run(restored, new CancelOrder("DEMO", "a", "closed", "S"))).Receipt!.ResultCode);
        Assert.Equal(ResultCode.OrderNotFound, (await Run(restored, new CancelOrder("DEMO", "b", "foreign", "S"))).Receipt!.ResultCode);
        OrderHistory history = new(new LiveSettings(db.Settings, "", "", ""));
        Assert.Empty(await history.Read("DEMO", "b", "S", null, 1, default));
        Entry archived = Assert.Single(await history.Read("DEMO", "a", null, 2, 1, default));
        Assert.Equal(Status.Filled, archived.Order.Status);
        Assert.Equal(new[] { "DEMO:2:1", "DEMO:3:1" }, archived.Executions.Select(e => e.TradeId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BatchResolvesEachKeyAtTheCommitBoundary(bool committed)
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int failures = 0;
        void Fault(FaultPoint point)
        {
            if (point == (committed ? FaultPoint.AfterCommit : FaultPoint.BeforeCommit) && failures++ == 0)
                throw new IOException("Uncertain group write");
        }
        await using Market market = new("DEMO", 16, new SqlJournal(db.Settings, "DEMO", 2, Fault),
            NullLogger.Instance, () => release.Task, batchSize: 8);
        Task<Decision> first = Run(market, sell);
        Task<Decision> second = Run(market, buy);
        release.SetResult();
        Decision[] results = await Task.WhenAll(first, second);
        Assert.Equal(committed ? 2 : 0, market.Current.Seq);
        Assert.Equal(committed ? 1 : 0, db.Count("Executions"));
        if (!committed) Assert.All(results, r => Assert.Equal("WriteNotCommitted", r.Error));
        Assert.Equal(1, (await Run(market, sell)).Receipt!.CommandSeq);
        Assert.Equal(2, (await Run(market, buy)).Receipt!.CommandSeq);
        Assert.Equal(1, db.Count("Executions"));
    }

    [Fact]
    public async Task BudgetStillAllowsPersistentRetries()
    {
        await using Market market = new("DEMO", 2, new SqlJournal(db.Settings, "DEMO", 10),
            NullLogger.Instance, maxCommands: 1);
        await Run(market, sell);
        Assert.Equal("SessionLimit", (await Run(market, buy)).Error);
        Assert.Equal(1, (await Run(market, sell)).Receipt!.CommandSeq);
    }
}
