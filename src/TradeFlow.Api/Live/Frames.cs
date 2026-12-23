using Microsoft.AspNetCore.SignalR;

namespace TradeFlow.Api;

public sealed record Level(long PriceTicks, long Quantity);
public sealed record MarketFrame(string Symbol, long Seq, Level[] Bids, Level[] Asks, Fill[] Trades);
public sealed record OrderUpdate(string OrderId, string Status, long FilledQty, long LeavesQty,
    long CancelledQty, long ExpiredQty, string? Reason);
internal sealed record PersonalUpdate(string OwnerId, OrderUpdate Order);

internal static class DemoIdentity
{
    internal static string? Resolve(string token) => token switch
    {
        "Bearer demo-a" => "a", "Bearer demo-b" => "b",
        "Bearer demo-c" => "c", "Bearer demo-d" => "d", _ => null
    };
}

public sealed class MarketHub : Hub
{
    public async Task Join(string symbol)
    {
        if (symbol is not ("DEMO" or "ALT")) throw new HubException("Unknown symbol");
        await Groups.AddToGroupAsync(Context.ConnectionId, symbol);
    }

    public Task Leave(string symbol) => Groups.RemoveFromGroupAsync(Context.ConnectionId, symbol);
}

public sealed class OrdersHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        string? owner = Context.GetHttpContext()?.Items["actor"] as string;
        if (owner == null)
        {
            Context.Abort();
            return;
        }
        await Groups.AddToGroupAsync(Context.ConnectionId, owner);
        await base.OnConnectedAsync();
    }
}

internal sealed record LiveSettings(string Sql, string Broker, string Redis, string Prefix, int BatchSize = 1)
{
    internal string Queue(string symbol) => $"{Prefix}.market.v1.{symbol}";
    internal string Key(string symbol, long seq) => $"{Prefix}:book:{symbol}:{seq}";
}

internal sealed record Projection(MarketFrame Frame, Fill[] Trades);
internal sealed record Pending(long Seq, string Payload);
internal sealed record Notification(MarketFrame Frame, PersonalUpdate[] Updates);
