using static TradeFlow.Core.EventKind;
using static TradeFlow.Core.ResultCode;

namespace TradeFlow.Core.Tests;

public class ContractTests
{
    private readonly TradeEngine engine = new();
    private readonly PlaceOrder sell = new("DEMO", "a", "1", "S", Side.Sell, OrderKind.Limit, TimeInForce.GTC, 1, 100);
    private readonly PlaceOrder buy = new("DEMO", "b", "2", "B", Side.Buy, OrderKind.Market, TimeInForce.IOC, 2, null);

    private Receipt Run(Command command, ResultCode code, params EventKind[] kinds)
    {
        Outcome outcome = engine.Execute(command);
        Receipt r = outcome.Receipt;
        Assert.Equal(code, r.ResultCode);
        Assert.Equal(kinds, outcome.NewEvents.Select(e => e.Kind));
        Assert.Equal(Enumerable.Range(1, kinds.Length), r.Events.Select(e => e.EventIndex));
        Assert.All(r.Events, e =>
        {
            Assert.Equal(1, e.SchemaVersion);
            Assert.Equal(command.Symbol, e.Symbol);
            Assert.Equal(r.CommandSeq, e.CommandSeq);
        });
        engine.VerifyInvariants();
        return r;
    }

    [Fact]
    public void FormatErrorsDoNotReserveSequenceOrKey()
    {
        Assert.Null(Run(sell with { Kind = (OrderKind)99 }, InvalidFormat).CommandSeq);
        Assert.Null(Run(sell with { OwnerId = "a!" }, InvalidFormat).CommandSeq);
        Assert.Null(Run(sell with { OrderId = new string('x', 65) }, InvalidFormat).CommandSeq);
        Assert.Null(Run(sell with { Symbol = "demo" }, UnknownSymbol).CommandSeq);
        Assert.Equal(1, Run(sell, Accepted, OrderAccepted, OrderRested).CommandSeq);
    }

    [Fact]
    public void RejectedPricesAndSharedKeys()
    {
        Run(sell with { PriceTicks = null }, InvalidPrice, CommandRejected);
        Run(buy with { PriceTicks = 5 }, InvalidPrice, CommandRejected);
        Assert.Null(Run(new CancelOrder("DEMO", "a", "1", "S"), IdempotencyConflict).CommandSeq);
        Assert.Equal(3, Run(sell with { RequestId = "3" }, Accepted, OrderAccepted, OrderRested).CommandSeq);
    }

    [Fact]
    public void MarketStopsAtOwnOrderAfterFill()
    {
        Run(sell, Accepted, OrderAccepted, OrderRested);
        Run(sell with { OwnerId = "b", OrderId = "own" }, Accepted, OrderAccepted, OrderRested);
        Receipt r = Run(buy, Accepted, OrderAccepted, TradeExecuted, OrderCancelled);
        Assert.Equal("SelfTradePrevention", r.Events[^1].Reason);
        Assert.Equal(1, r.Order!.CancelledQty);
        Assert.Equal("own", Assert.Single(engine.OpenOrders).Source.OrderId);
    }

    [Theory, InlineData(true), InlineData(false)]
    public void CancelBeforeOrAfterTrade(bool first)
    {
        Receipt original = Run(sell, Accepted, OrderAccepted, OrderRested);
        CancelOrder cancel = new("DEMO", "a", "3", "S");
        Run(cancel with { OwnerId = "b" }, OrderNotFound, CommandRejected);
        if (first)
        {
            Run(cancel, Accepted, OrderCancelled);
            Run(buy, Accepted, OrderAccepted, OrderExpired);
        }
        else
        {
            Run(buy, Accepted, OrderAccepted, TradeExecuted, OrderExpired);
            Run(cancel, OrderClosed, CommandRejected);
        }
        Outcome replay = engine.Execute(sell);
        Assert.True(replay.Replayed);
        Assert.Empty(replay.NewEvents);
        Assert.Same(original, replay.Receipt);
        Assert.Equal(Status.Open, original.Order!.Status);
        Assert.Equal(1, original.Order.LeavesQty);
        Assert.Null(original.Order.AveragePrice);
        Assert.Empty(engine.OpenOrders);
    }
}
