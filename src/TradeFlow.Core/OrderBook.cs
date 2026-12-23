using static TradeFlow.Core.ResultCode;

namespace TradeFlow.Core;

internal sealed class PriceLevel
{
    internal LinkedList<OrderSnapshot> Queue { get; } = new();
    internal long Volume { get; set; }
}

internal sealed class OrderBook
{
    private readonly SortedDictionary<long, PriceLevel> bids = new(Comparer<long>.Create((x, y) => y.CompareTo(x)));
    private readonly SortedDictionary<long, PriceLevel> asks = new();
    private readonly Dictionary<string, (PriceLevel Level, LinkedListNode<OrderSnapshot> Node)> index = [];
    private readonly Dictionary<string, OrderSnapshot> history = [];
    private long sequence;
    // Durable workers keep only identity and ownership for archived orders.
    private readonly Dictionary<string, string> closed = [];
    internal void RememberClosed(string id, string owner) => closed.Add(id, owner);

    internal void Archive(string id)
    {
        if (history[id].LeavesQty != 0) return;
        RememberClosed(id, history[id].Source.OwnerId);
        history.Remove(id);
    }

    internal IEnumerable<OrderSnapshot> OpenOrders => index.Values.Select(entry => entry.Node.Value);
    private SortedDictionary<long, PriceLevel> Levels(Side side) => side == Side.Buy ? bids : asks;

    internal IEnumerable<(long Price, long Quantity)> TopLevels(Side side, int depth) =>
        Levels(side).Take(depth).Select(pair => (pair.Key, pair.Value.Volume));

    private ResultCode Validate(Command command)
    {
        if (command is PlaceOrder p)
        {
            if (p.Quantity is < 1 or > 1_000_000) return InvalidQuantity;
            if (p.Kind == OrderKind.Market && p.Tif != TimeInForce.IOC) return InvalidTimeInForce;
            if (p.Kind == OrderKind.Market ? p.PriceTicks != null : p.PriceTicks is null or < 1 or > 1_000_000_000)
                return InvalidPrice;
            return history.ContainsKey(p.OrderId) || closed.ContainsKey(p.OrderId) ? DuplicateOrderId : Accepted;
        }
        if (closed.TryGetValue(command.OrderId, out string? owner))
            return owner == command.OwnerId ? OrderClosed : OrderNotFound;
        if (!history.TryGetValue(command.OrderId, out OrderSnapshot? old) || old.Source.OwnerId != command.OwnerId)
            return OrderNotFound;
        return old.LeavesQty == 0 ? OrderClosed : Accepted;
    }

    internal Receipt Apply(Command command)
    {
        sequence++;
        List<BookEvent> events = [];
        List<Execution> trades = [];
        void Emit(EventKind kind, OrderSnapshot? order, Execution? trade = null, string? reason = null) =>
            events.Add(new(command.Symbol, sequence, events.Count + 1, kind, command, order, trade, reason));

        ResultCode code = Validate(command);
        if (code != Accepted)
        {
            Emit(EventKind.CommandRejected, null, reason: code.ToString());
            return new(code, sequence, null, [], [.. events]);
        }

        if (command is CancelOrder)
        {
            OrderSnapshot cancelled = Cancel(history[command.OrderId]);
            UpdateMaker(cancelled, cancelled.CancelledQty);
            Emit(EventKind.OrderCancelled, cancelled, reason: "OwnerRequest");
            return new(code, sequence, cancelled, [], [.. events]);
        }

        PlaceOrder p = (PlaceOrder)command;
        OrderSnapshot incoming = new(p, p.Quantity);
        Emit(EventKind.OrderAccepted, incoming);
        SortedDictionary<long, PriceLevel> opposite = p.Side == Side.Buy ? asks : bids;
        while (incoming.LeavesQty > 0 && opposite.Count > 0)
        {
            (long price, PriceLevel level) = opposite.First();
            if (p.Kind == OrderKind.Limit && (p.Side == Side.Buy ? price > p.PriceTicks : price < p.PriceTicks))
                break;
            OrderSnapshot maker = level.Queue.First!.Value;
            if (maker.Source.OwnerId == p.OwnerId)
            {
                incoming = Cancel(incoming);
                Emit(EventKind.OrderCancelled, incoming, reason: "SelfTradePrevention");
                break;
            }

            Execution trade = new(p.Symbol, sequence, trades.Count + 1, maker.Source.OrderId,
                p.OrderId, price, Math.Min(maker.LeavesQty, incoming.LeavesQty));
            trades.Add(trade);
            UpdateMaker(maker.Fill(trade), trade.Quantity);
            incoming = incoming.Fill(trade);
            Emit(EventKind.TradeExecuted, incoming, trade);
        }

        if (incoming.LeavesQty > 0 && p.Tif == TimeInForce.IOC)
        {
            incoming = incoming with { ExpiredQty = incoming.LeavesQty, LeavesQty = 0 };
            Emit(EventKind.OrderExpired, incoming);
        }
        else if (incoming.LeavesQty > 0)
        {
            Rest(incoming);
            Emit(EventKind.OrderRested, incoming);
        }
        history.Add(p.OrderId, incoming);
        return new(code, sequence, incoming, [.. trades], [.. events]);
    }

    private static OrderSnapshot Cancel(OrderSnapshot order) =>
        order with { CancelledQty = order.LeavesQty, LeavesQty = 0 };

    private void Rest(OrderSnapshot order)
    {
        long price = order.Source.PriceTicks!.Value;
        SortedDictionary<long, PriceLevel> levels = Levels(order.Source.Side);
        if (!levels.TryGetValue(price, out PriceLevel? level)) levels.Add(price, level = new());
        level.Volume += order.LeavesQty;
        index.Add(order.Source.OrderId, (level, level.Queue.AddLast(order)));
    }

    private void UpdateMaker(OrderSnapshot order, long consumed)
    {
        PlaceOrder source = order.Source;
        var (level, node) = index[source.OrderId];
        history[source.OrderId] = node.Value = order;
        level.Volume -= consumed;
        if (order.LeavesQty != 0) return;
        index.Remove(source.OrderId);
        level.Queue.Remove(node);
        if (level.Queue.Count == 0) Levels(source.Side).Remove(source.PriceTicks!.Value);
    }

    internal OrderSnapshot? Find(string id) => history.GetValueOrDefault(id);

    internal void Restore(long seq, IEnumerable<OrderSnapshot> byPriority)
    {
        sequence = seq;
        foreach (OrderSnapshot order in byPriority)
        {
            if (!TradeEngine.WellFormed(order.Source) || Validate(order.Source) != Accepted ||
                order.LeavesQty < 0 || order.CancelledQty < 0 || order.ExpiredQty < 0 ||
                order.FilledQty is < 0 or > 1_000_000 ||
                order.Notional < order.FilledQty || order.Notional > order.FilledQty * 1_000_000_000L ||
                (order.LeavesQty > 0 && (order.Source.Tif != TimeInForce.GTC ||
                    order.CancelledQty != 0 || order.ExpiredQty != 0)))
                throw new InvalidDataException("Invalid restored order");
            history.Add(order.Source.OrderId, order);
            if (order.LeavesQty > 0) Rest(order);
        }
        Verify();
    }

    internal void Verify()
    {
        if (asks.Count > 0 && bids.Count > 0 && bids.First().Key >= asks.First().Key)
            throw new InvalidOperationException("Crossed book");
        int count = 0;
        foreach (Side side in Enum.GetValues<Side>())
        foreach ((long price, PriceLevel level) in Levels(side))
        {
            if (level.Volume <= 0 || level.Volume != level.Queue.Sum(o => o.LeavesQty))
                throw new InvalidOperationException("Level volume mismatch");
            for (var node = level.Queue.First; node != null; node = node.Next)
            {
                OrderSnapshot o = node.Value;
                var entry = index[o.Source.OrderId];
                if (entry.Node != node || entry.Level != level || o.Source.PriceTicks != price ||
                    o.Source.Side != side || o.LeavesQty <= 0 || history[o.Source.OrderId] != o)
                    throw new InvalidOperationException("Invalid queue entry");
                count++;
            }
        }
        if (index.Count != count || history.Values.Any(o =>
            o.Source.Quantity != (decimal)o.LeavesQty + o.FilledQty + o.CancelledQty + o.ExpiredQty ||
            (o.LeavesQty > 0) != index.ContainsKey(o.Source.OrderId)))
            throw new InvalidOperationException("Invalid order accounting");
    }
}
