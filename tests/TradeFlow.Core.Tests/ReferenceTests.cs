using Xunit.Sdk;

namespace TradeFlow.Core.Tests;

public class ReferenceTests
{
    private sealed class Row(PlaceOrder order)
    {
        public PlaceOrder Order { get; } = order;
        public long Left { get; set; } = order.Quantity;
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5)]
    [InlineData(6), InlineData(7), InlineData(8), InlineData(9), InlineData(10)]
    public void MixedCommands(int seed)
    {
        Random random = new(seed);
        TradeEngine engine = new();
        List<Row> rows = [];
        List<Command> prefix = [];
        for (int step = 1; step <= 1000; step++)
        {
            string id = $"o{step}";
            if (rows.Count > 0 && random.Next(5) == 0)
            {
                PlaceOrder target = rows[random.Next(rows.Count)].Order;
                prefix.Add(new CancelOrder("DEMO", target.OwnerId, id, target.OrderId));
            }
            else
            {
                bool market = random.Next(8) == 0;
                prefix.Add(new PlaceOrder("DEMO", $"a{random.Next(6)}", id, id,
                    (Side)random.Next(2), market ? OrderKind.Market : OrderKind.Limit,
                    market || random.Next(5) == 0 ? TimeInForce.IOC : TimeInForce.GTC,
                    random.Next(1, 21), market ? null : random.Next(90, 111)));
            }

            try
            {
                Receipt actual = engine.Execute(prefix[^1]).Receipt;
                Assert.Equal(ResultCode.Accepted, actual.ResultCode);
                Assert.Equal(step, actual.CommandSeq);
                List<Execution> expected = Simulate(rows, prefix[^1], step);
                Assert.Equal<Execution>(expected, actual.Executions);
                Assert.Equal(rows.Select(r => (r.Order, r.Left)).OrderBy(x => x.Order.OrderId),
                    engine.OpenOrders.Select(o => (o.Source, o.LeavesQty)).OrderBy(x => x.Source.OrderId));
                engine.VerifyInvariants();
            }
            catch (Exception error)
            {
                throw new XunitException($"Seed {seed}, first failing step {step}: {error}\nPrefix:\n{string.Join<Command>("\n", prefix)}");
            }
        }
    }

    private static List<Execution> Simulate(List<Row> rows, Command command, int step)
    {
        List<Execution> fills = [];
        if (command is CancelOrder)
        {
            rows.RemoveAll(r => r.Order.OrderId == command.OrderId);
            return fills;
        }
        PlaceOrder p = (PlaceOrder)command;
        Row incoming = new(p);
        // Stable sorting preserves arrival order at equal prices.
        bool buy = p.Side == Side.Buy;
        Row[] candidates = rows.Where(r => r.Order.Side != p.Side)
            .Where(r => p.PriceTicks == null || (buy ? r.Order.PriceTicks <= p.PriceTicks : r.Order.PriceTicks >= p.PriceTicks))
            .OrderBy(r => buy ? r.Order.PriceTicks : -r.Order.PriceTicks).ToArray();
        foreach (Row maker in candidates)
        {
            if (incoming.Left == 0) break;
            if (maker.Order.OwnerId == p.OwnerId) return fills;
            long amount = Math.Min(incoming.Left, maker.Left);
            incoming.Left -= amount;
            maker.Left -= amount;
            fills.Add(new(p.Symbol, step, fills.Count + 1, maker.Order.OrderId, p.OrderId,
                maker.Order.PriceTicks!.Value, amount));
            if (maker.Left == 0) rows.Remove(maker);
        }
        if (incoming.Left > 0 && p.Tif == TimeInForce.GTC) rows.Add(incoming);
        return fills;
    }
}
