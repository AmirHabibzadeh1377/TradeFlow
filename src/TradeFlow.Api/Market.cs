using System.Collections.Immutable;
using System.Threading.Channels;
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
                Executions = old.Executions.Add(fill)
            });
            trades = trades.Insert(0, fill);
            if (trades.Count > 100) trades = trades.RemoveAt(100);
        }
        entry = entry with
        {
            Order = order,
            Executions = entry.Executions.AddRange(receipt.Executions.Select(Fill.From)),
            Reason = receipt.Events[^1].Reason
        };
        return new(seq, orders.SetItem(id, entry), trades);
    }
}

public sealed record Decision(Receipt? Receipt, string TraceId);

public sealed class Market : IAsyncDisposable
{
    private sealed record Work(Command Command, string Trace, TaskCompletionSource<Decision> Completion);
    private readonly Channel<Work> queue;
    private readonly Task worker;
    private volatile Snapshot current = Snapshot.Empty;
    public Snapshot Current => current;
    public int Waiting => queue.Reader.Count;

    public Market(int capacity, int maxCommands, Func<Task>? beforeExecute = null)
    {
        queue = Channel.CreateBounded<Work>(new BoundedChannelOptions(capacity) { SingleReader = true });
        worker = Run(maxCommands, beforeExecute);
    }

    public Task<Decision>? Submit(Command command, string trace)
    {
        TaskCompletionSource<Decision> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return queue.Writer.TryWrite(new(command, trace, completion)) ? completion.Task : null;
    }

    private async Task Run(int maxCommands, Func<Task>? beforeExecute)
    {
        TradeEngine engine = new();
        Dictionary<long, string> errors = [];
        await foreach (Work work in queue.Reader.ReadAllAsync())
        {
            try
            {
                if (beforeExecute != null) await beforeExecute();
                // Preserve previous receipts even when the local session reaches its limit.
                if (current.Seq >= maxCommands && !engine.HasRequest(work.Command))
                {
                    work.Completion.SetResult(new(null, work.Trace));
                    continue;
                }
                Outcome outcome = engine.Execute(work.Command);
                Receipt receipt = outcome.Receipt;
                string trace = work.Trace;
                if (receipt.CommandSeq is long seq)
                {
                    if (!outcome.Replayed) current = current.Advance(receipt, engine);
                    if (receipt.ResultCode != ResultCode.Accepted)
                    {
                        errors.TryAdd(seq, trace);
                        trace = errors[seq];
                    }
                }
                work.Completion.SetResult(new(receipt, trace));
            }
            catch (Exception error)
            {
                // Never process another write on a possibly inconsistent engine.
                queue.Writer.TryComplete();
                work.Completion.SetException(error);
                while (queue.Reader.TryRead(out Work? pending)) pending.Completion.SetResult(new(null, pending.Trace));
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        await worker;
    }
}
