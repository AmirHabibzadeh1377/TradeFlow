using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Microsoft.Data.SqlClient;
using TradeFlow.Core;

namespace TradeFlow.Api;

public sealed record Decision(Receipt? Receipt, string TraceId, string? Error = null);

public sealed class Market : IAsyncDisposable
{
    private static readonly Meter Meter = new("TradeFlow.Market");
    private static readonly Histogram<double> PrepareTime = Meter.CreateHistogram<double>("tradeflow.prepare", "ms");
    private static readonly Histogram<long> PrepareBytes = Meter.CreateHistogram<long>("tradeflow.prepare.allocations", "By");
    private sealed record Work(Command Command, string Trace, TaskCompletionSource<Decision> Completion);
    private readonly Channel<Work> queue;
    private readonly Task worker;
    private readonly SqlJournal journal;
    private readonly ILogger logger;
    private readonly string symbol;
    private readonly long maxCommands;
    private readonly int batchSize;
    private volatile Snapshot current = Snapshot.Empty;
    private TradeEngine engine = null!;
    private volatile bool available;
    internal object Timings => journal.Timings;
    public Snapshot Current => current;
    internal Exception? Failure { get; private set; }
    public bool Available => available;
    public int Waiting => queue.Reader.Count;
    private int peakWaiting;
    private long lastTicks;
    public int PeakWaiting => Volatile.Read(ref peakWaiting);
    public double LastServiceMs => TimeSpan.FromTicks(Interlocked.Read(ref lastTicks)).TotalMilliseconds;

    internal Market(string symbol, int capacity, SqlJournal journal, ILogger logger,
        Func<Task>? beforeExecute = null, long maxCommands = 100_000, int batchSize = 1)
    {
        this.symbol = symbol;
        this.maxCommands = maxCommands;
        this.batchSize = batchSize;
        this.journal = journal;
        this.logger = logger;
        queue = Channel.CreateBounded<Work>(new BoundedChannelOptions(capacity) { SingleReader = true });
        try
        {
            Restore();
            worker = Run(beforeExecute);
        }
        catch (Exception error)
        {
            Disable(error);
            worker = Task.CompletedTask;
        }
    }

    private void Restore()
    {
        available = false;
        (engine, current) = journal.Recover();
        available = true;
    }

    private void Disable(Exception error)
    {
        available = false;
        Failure = error;
        queue.Writer.TryComplete();
        journal.Dispose();
        logger.LogCritical(error, "Disabled {Symbol} at sequence {Seq}", symbol, current.Seq);
        while (queue.Reader.TryRead(out Work? pending))
            pending.Completion.TrySetResult(new(null, pending.Trace, "SymbolUnavailable"));
    }

    public Task<Decision>? Submit(Command command, string trace)
    {
        TaskCompletionSource<Decision> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.Writer.TryWrite(new(command, trace, completion))) return null;
        int depth = Waiting;
        int previous;
        while (depth > (previous = PeakWaiting) &&
               Interlocked.CompareExchange(ref peakWaiting, depth, previous) != previous) { }
        return completion.Task;
    }

    private Decision Process(Command command, string trace, ref Snapshot staged)
    {
        if (command.Symbol != symbol || !TradeEngine.WellFormed(command))
            return new(new(ResultCode.InvalidFormat, null, null, [], []), trace);
        if (journal.MayExist(command) && journal.Lookup(command) is Decision prior) return prior;
        if (staged.Seq >= maxCommands) return new(null, trace, "SessionLimit");

        // Only this worker can see the mutable engine. Readers retain the last committed projection.
        long start = Stopwatch.GetTimestamp();
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        Receipt receipt = engine.ExecuteNew(command).Receipt;
        Snapshot next = staged.Advance(receipt, engine);
        Level[] Top(Side side) => engine.TopLevels(symbol, side, 10)
            .Select(item => new Level(item.Price, item.Quantity)).ToArray();
        MarketFrame frame = new(symbol, next.Seq, Top(Side.Buy), Top(Side.Sell),
            receipt.Executions.Select(Fill.From).ToArray());
        PrepareBytes.Record(GC.GetAllocatedBytesForCurrentThread() - bytes);
        journal.RecordPrepare(Stopwatch.GetElapsedTime(start));
        PrepareTime.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        staged = journal.Append(engine, command, receipt, next, frame, trace);
        return new(receipt, trace);
    }

    private async Task Run(Func<Task>? beforeExecute)
    {
        while (await queue.Reader.WaitToReadAsync())
        {
            List<Work> batch = [];
            HashSet<(string, string)> keys = [];
            try
            {
                long started = Stopwatch.GetTimestamp();
                Snapshot staged = current;
                List<Decision> decisions = [];
                // A repeated key starts a fresh transaction, so lookup always sees its predecessor.
                while (batch.Count < batchSize && queue.Reader.TryPeek(out Work? next) &&
                    keys.Add((next.Command.OwnerId, next.Command.RequestId)) && queue.Reader.TryRead(out Work? work))
                {
                    batch.Add(work);
                    if (beforeExecute != null) await beforeExecute();
                    decisions.Add(Process(work.Command, work.Trace, ref staged));
                }
                journal.Commit();
                current = staged;
                Interlocked.Exchange(ref lastTicks, Stopwatch.GetElapsedTime(started).Ticks / batch.Count);
                for (int i = 0; i < batch.Count; i++) batch[i].Completion.SetResult(decisions[i]);
            }
            catch (Exception error)
            {
                available = false;
                try
                {
                    if (batch.Count == 0 || error is SqlException { Number: 51002 or 51003 }) throw;
                    logger.LogWarning(error, "Resolving uncertain write on {Symbol}", symbol);
                    Restore();
                    foreach (Work work in batch)
                    {
                        Decision? stored = journal.Lookup(work.Command);
                        work.Completion.SetResult(stored ?? new(null, work.Trace, "WriteNotCommitted"));
                    }
                }
                catch (Exception recoveryError)
                {
                    Disable(recoveryError);
                    foreach (Work work in batch)
                        work.Completion.TrySetResult(new(null, work.Trace, "SymbolUnavailable"));
                    return;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        await worker;
        journal.Dispose();
    }
}
