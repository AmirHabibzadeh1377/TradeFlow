namespace TradeFlow.Core.Tests;

public class EngineTests
{
    [Fact]
    public void Sweep()
    {
        TradeEngine engine = new();
        foreach ((string id, long qty, long price) in new[] { ("S1", 5L, 100L), ("S2", 4L, 100L), ("S3", 6L, 101L) })
            engine.Execute(new PlaceOrder("DEMO", id, id, id, Side.Sell, OrderKind.Limit, TimeInForce.GTC, qty, price));

        PlaceOrder buy = new("DEMO", "d", "r4", "B1", Side.Buy, OrderKind.Limit, TimeInForce.GTC, 12, 102);
        Receipt receipt = engine.Execute(buy).Receipt;
        Assert.Equal(100.25m, receipt.Order!.AveragePrice);
        Assert.Equal(1203, receipt.Order.Notional);
        Assert.Equal(3, Assert.Single(engine.OpenOrders).LeavesQty);
        Assert.Same(receipt, engine.Execute(buy).Receipt);
    }
}
