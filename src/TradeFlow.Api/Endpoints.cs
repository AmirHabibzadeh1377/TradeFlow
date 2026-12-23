using System.Text.Json;
using TradeFlow.Core;

namespace TradeFlow.Api;

public sealed record Input(string OrderId, string Side, string Kind, string Tif, long Quantity, long? PriceTicks)
{
    public required string OrderId { get; init; } = OrderId;
    public required long Quantity { get; init; } = Quantity;
}

internal static class Endpoints
{
    private static Market MarketFor(HttpContext ctx) => (Market)ctx.Items["market"]!;
    private static string Actor(HttpContext ctx) => (string)ctx.Items["actor"]!;
    private static string Key(HttpContext ctx) => ctx.Request.Headers["Idempotency-Key"].ToString();

    internal static IResult Error(HttpContext ctx, int status, string code, long? seq = null, string? trace = null)
    {
        Dictionary<string, object?> fields = new() { ["code"] = code, ["traceId"] = trace ?? ctx.TraceIdentifier };
        if (seq.HasValue) fields["commandSeq"] = seq;
        return Results.Problem(statusCode: status, title: code, extensions: fields);
    }

    private static bool Named<T>(string text, out T value) where T : struct, Enum =>
        Enum.TryParse(text, out value) && Enum.IsDefined(value) && value.ToString() == text;

    internal static async Task<IResult> Place(HttpContext ctx, string symbol)
    {
        if (!ctx.Request.HasJsonContentType()) return Error(ctx, 400, "InvalidFormat");
        Input? input;
        try { input = await ctx.Request.ReadFromJsonAsync<Input>(); }
        catch (JsonException) { return Error(ctx, 400, "InvalidFormat"); }
        catch (BadHttpRequestException) { return Error(ctx, 400, "InvalidFormat"); }
        if (input == null || !Named(input.Side, out Side side) || !Named(input.Kind, out OrderKind kind)
            || !Named(input.Tif, out TimeInForce tif)) return Error(ctx, 400, "InvalidFormat");
        return await Write(ctx, new PlaceOrder(symbol, Actor(ctx), Key(ctx), input.OrderId, side, kind,
            tif, input.Quantity, input.PriceTicks));
    }

    internal static Task<IResult> Cancel(HttpContext ctx, string symbol, string id) =>
        Write(ctx, new CancelOrder(symbol, Actor(ctx), Key(ctx), id));

    private static async Task<IResult> Write(HttpContext ctx, Command command)
    {
        if (!TradeEngine.WellFormed(command)) return Error(ctx, 400, "InvalidFormat");
        Task<Decision>? pending = MarketFor(ctx).Submit(command, ctx.TraceIdentifier);
        if (pending == null)
        {
            ctx.Response.Headers.RetryAfter = "1";
            return Error(ctx, 503, "QueueUnavailable");
        }
        // Client disconnection must not cancel an admitted command.
        Decision decision = await pending;
        if (decision.Receipt is not Receipt r) return Error(ctx, 503, decision.Error ?? "SymbolUnavailable");
        int status = r.ResultCode switch
        {
            ResultCode.Accepted => 200,
            ResultCode.InvalidFormat => 400,
            ResultCode.OrderNotFound or ResultCode.UnknownSymbol => 404,
            ResultCode.IdempotencyConflict or ResultCode.DuplicateOrderId or ResultCode.OrderClosed => 409,
            _ => 422
        };
        if (status != 200) return Error(ctx, status, r.ResultCode.ToString(), r.CommandSeq, decision.TraceId);
        return Results.Ok(new { r.ResultCode, r.CommandSeq, order = Summary(r.Order!), executions = r.Executions.Select(Fill.From) });
    }

    private static object Summary(OrderSnapshot o) => new
    {
        o.Source.OrderId, o.Status, originalQty = o.Source.Quantity, o.FilledQty, o.LeavesQty,
        o.CancelledQty, o.ExpiredQty, averagePriceTicks = o.AveragePrice
    };

    private static object Personal(Entry e) => new
    {
        e.AcceptedSeq, order = Summary(e.Order), e.Order.Source.Side, e.Order.Source.Kind,
        e.Order.Source.Tif, e.Order.Source.PriceTicks, e.Executions, e.Reason
    };

    internal static async Task<IResult> One(HttpContext ctx, string symbol, string id, OrderHistory history)
    {
        if (!TradeEngine.Valid(id)) return Error(ctx, 400, "InvalidFormat");
        Entry? entry = (await history.Read(symbol, Actor(ctx), id, null, 1, ctx.RequestAborted)).SingleOrDefault();
        return entry?.Order.Source.OwnerId == Actor(ctx)
            ? Results.Ok(Personal(entry)) : Error(ctx, 404, "OrderNotFound");
    }

    internal static async Task<IResult> List(HttpContext ctx, string symbol, long? beforeSeq, int? limit, OrderHistory history)
    {
        if (limit is < 1 or > 100 || beforeSeq is <= 0) return Error(ctx, 400, "InvalidPage");
        string owner = Actor(ctx);
        return Results.Ok((await history.Read(symbol, owner, null, beforeSeq, limit ?? 20,
            ctx.RequestAborted)).Select(Personal));
    }

    internal static async Task<IResult> Operations(HttpContext ctx, string symbol, ProjectionStore store)
    {
        if (ctx.Request.Headers.Authorization.ToString() != "Bearer demo-operator")
            return Error(ctx, 401, "Unauthorized");
        Market market = MarketFor(ctx);
        long seq = market.Current.Seq;
        int waiting = market.Waiting;
        long unsent = await store.Unsent(symbol, ctx.RequestAborted);
        long projected = (await store.Read(symbol, ctx.RequestAborted)).Frame.Seq;
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { symbol, seq, waiting, market.PeakWaiting, market.LastServiceMs,
            unsent, projected, market.Timings, runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription });
    }

    internal static IResult PublicSnapshot(HttpContext ctx, string symbol)
    {
        Snapshot view = MarketFor(ctx).Current;
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { symbol, seq = view.Seq, bids = view.Levels(Side.Buy, 10),
            asks = view.Levels(Side.Sell, 10), trades = view.Trades });
    }

    internal static async Task<IResult> Trades(HttpContext ctx, string symbol, int? limit, ProjectionStore store)
    {
        if (limit is < 1 or > 100) return Error(ctx, 400, "InvalidPage");
        Snapshot committed = MarketFor(ctx).Current;
        Projection view = await store.Read(symbol, ctx.RequestAborted);
        // Keep read-after-write semantics while the broker catches up.
        IEnumerable<Fill> trades = view.Frame.Seq == committed.Seq ? view.Trades : committed.Trades;
        return Results.Ok(trades.Take(limit ?? 20));
    }

    internal static async Task<IResult> Book(HttpContext ctx, string symbol, int? depth,
        ProjectionStore store, DepthCache cache)
    {
        if (depth is < 1 or > 50) return Error(ctx, 400, "InvalidDepth");
        Snapshot view = MarketFor(ctx).Current;
        int count = depth ?? 10;
        if (count <= 10)
        {
            Depth? cached = await cache.Get(symbol, view.Seq);
            if (cached == null)
            {
                Projection projection = await store.Read(symbol, ctx.RequestAborted);
                if (projection.Frame.Seq == view.Seq) cached = await cache.Put(projection.Frame);
            }
            if (cached != null)
                return Results.Ok(new { asOfSeq = cached.Seq, bids = cached.Bids.Take(count), asks = cached.Asks.Take(count) });
        }
        return Results.Ok(new { asOfSeq = view.Seq, bids = view.Levels(Side.Buy, count), asks = view.Levels(Side.Sell, count) });
    }
}
