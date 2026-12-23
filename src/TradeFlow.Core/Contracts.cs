using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace TradeFlow.Core;

public enum Side { Buy, Sell }
public enum OrderKind { Limit, Market }
public enum TimeInForce { GTC, IOC }
public enum Status { Open, PartiallyFilled, Filled, Cancelled, Expired }
public enum ResultCode
{
    Accepted, InvalidFormat, UnknownSymbol, InvalidQuantity, InvalidTimeInForce,
    InvalidPrice, DuplicateOrderId, OrderNotFound, OrderClosed, IdempotencyConflict
}
public enum EventKind { OrderAccepted, TradeExecuted, OrderRested, OrderExpired, OrderCancelled, CommandRejected }

[JsonDerivedType(typeof(PlaceOrder), "Place")]
[JsonDerivedType(typeof(CancelOrder), "Cancel")]
public abstract record Command(string Symbol, string OwnerId, string RequestId, string OrderId);
public sealed record CancelOrder(string Symbol, string OwnerId, string RequestId, string OrderId)
    : Command(Symbol, OwnerId, RequestId, OrderId);
public sealed record PlaceOrder(string Symbol, string OwnerId, string RequestId, string OrderId,
    Side Side, OrderKind Kind, TimeInForce Tif, long Quantity, long? PriceTicks)
    : Command(Symbol, OwnerId, RequestId, OrderId);

public sealed record Execution(string Symbol, long CommandSeq, int FillIndex,
    string MakerOrderId, string TakerOrderId, long PriceTicks, long Quantity);

public sealed record OrderSnapshot(PlaceOrder Source, long LeavesQty, long FilledQty = 0,
    long CancelledQty = 0, long ExpiredQty = 0, long Notional = 0)
{
    public decimal? AveragePrice => FilledQty == 0 ? null : (decimal)Notional / FilledQty;
    public Status Status => CancelledQty > 0 ? Status.Cancelled : ExpiredQty > 0 ? Status.Expired :
        LeavesQty == 0 ? Status.Filled : FilledQty > 0 ? Status.PartiallyFilled : Status.Open;

    internal OrderSnapshot Fill(Execution trade) => this with
    {
        FilledQty = FilledQty + trade.Quantity,
        LeavesQty = LeavesQty - trade.Quantity,
        Notional = Notional + trade.PriceTicks * trade.Quantity
    };
}

public sealed record BookEvent(string Symbol, long CommandSeq, int EventIndex, EventKind Kind,
    Command Command, OrderSnapshot? Order, Execution? Trade, string? Reason, int SchemaVersion = 1);
public sealed record Receipt(ResultCode ResultCode, long? CommandSeq, OrderSnapshot? Order,
    ImmutableArray<Execution> Executions, ImmutableArray<BookEvent> Events);
public sealed record Outcome(Receipt Receipt, bool Replayed = false)
{
    public ImmutableArray<BookEvent> NewEvents => Replayed ? [] : Receipt.Events;
}
