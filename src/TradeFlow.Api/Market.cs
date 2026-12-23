using System.Collections.Immutable;
using TradeFlow.Core;

namespace TradeFlow.Api;

public sealed record Fill(string TradeId, long PriceTicks, long Quantity)
{
    public static Fill From(Execution e) => new($"{e.Symbol}:{e.CommandSeq}:{e.FillIndex}", e.PriceTicks, e.Quantity);
}

public sealed record Entry(long AcceptedSeq, OrderSnapshot Order, ImmutableList<Fill> Executions, string? Reason);

public sealed record Snapshot(long Seq, ImmutableDictionary<string, Entry> Orders, ImmutableList<Fill> Trades)
{
    public static Snapshot Empty { get; } = new(0, ImmutableDictionary<string, Entry>.Empty, []);

    public IEnumerable<Level> Levels(Side side, int depth) => Orders.Values.Select(e => e.Order)
        .Where(o => o.LeavesQty > 0 && o.Source.Side == side)
        .GroupBy(o => o.Source.PriceTicks!.Value)
        .OrderBy(g => side == Side.Buy ? -g.Key : g.Key)
        .Take(depth).Select(g => new Level(g.Key, g.Sum(o => o.LeavesQty)));

    internal Snapshot Compact(TradeEngine engine)
    {
        var retained = Orders.ToBuilder();
        foreach (var (id, entry) in Orders)
        {
            if (entry.Order.LeavesQty > 0 || entry.AcceptedSeq > Seq - 32) continue;
            engine.Archive(entry.Order.Source.Symbol, id);
            retained.Remove(id);
        }
        return this with { Orders = retained.ToImmutable() };
    }

    public Snapshot Advance(Receipt receipt, TradeEngine engine)
    {
        long seq = receipt.CommandSeq!.Value;
        if (receipt.Order is not OrderSnapshot order) return this with { Seq = seq };
        string id = order.Source.OrderId;
        Entry entry = Orders.GetValueOrDefault(id) ?? new Entry(seq, order, [], null);
        var orders = Orders;
        var trades = Trades;
        foreach (Execution execution in receipt.Executions)
        {
            Fill fill = Fill.From(execution);
            string maker = execution.MakerOrderId;
            Entry old = orders[maker];
            orders = orders.SetItem(maker, old with
            {
                Order = engine.FindOrder(execution.Symbol, maker)!,
                Executions = []
            });
            trades = trades.Insert(0, fill);
            if (trades.Count > 100) trades = trades.RemoveAt(100);
        }
        entry = entry with
        {
            Order = order,
            Executions = [],
            Reason = receipt.Events[^1].Reason
        };
        return new(seq, orders.SetItem(id, entry), trades);
    }
}
