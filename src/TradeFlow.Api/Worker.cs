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
        Func<Task>? beforeExecute = null, long maxCommands = 100_000)
    {
        this.symbol = symbol;
        this.maxCommands = maxCommands;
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

    private Decision Process(Command command, string trace)
    {
        if (command.Symbol != symbol || !TradeEngine.WellFormed(command))
            return new(new(ResultCode.InvalidFormat, null, null, [], []), trace);
        if (journal.MayExist(command) && journal.Lookup(command) is Decision prior) return prior;
        if (current.Seq >= maxCommands) return new(null, trace, "SessionLimit");

        // Only this worker can see the mutable engine. Readers retain the last committed projection.
        long start = Stopwatch.GetTimestamp();
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        Receipt receipt = engine.ExecuteNew(command).Receipt;
        Snapshot next = current.Advance(receipt, engine);
        Level[] Top(Side side) => engine.TopLevels(symbol, side, 10)
            .Select(item => new Level(item.Price, item.Quantity)).ToArray();
        MarketFrame frame = new(symbol, next.Seq, Top(Side.Buy), Top(Side.Sell),
            receipt.Executions.Select(Fill.From).ToArray());
        PrepareBytes.Record(GC.GetAllocatedBytesForCurrentThread() - bytes);
        journal.RecordPrepare(Stopwatch.GetElapsedTime(start));
        PrepareTime.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        journal.Append(command, receipt, next, frame, trace);
        current = next;
        return new(receipt, trace);
    }

    private async Task Run(Func<Task>? beforeExecute)
    {
        await foreach (Work work in queue.Reader.ReadAllAsync())
        {
            try
            {
                if (beforeExecute != null) await beforeExecute();
                long started = Stopwatch.GetTimestamp();
                Decision result = Process(work.Command, work.Trace);
                Interlocked.Exchange(ref lastTicks, Stopwatch.GetElapsedTime(started).Ticks);
                work.Completion.SetResult(result);
            }
            catch (Exception error)
            {
                available = false;
                try
                {
                    if (error is SqlException { Number: 51002 or 51003 }) throw;
                    logger.LogWarning(error, "Resolving uncertain write on {Symbol}", symbol);
                    Restore();
                    Decision? stored = journal.Lookup(work.Command);
                    work.Completion.SetResult(stored ?? new(null, work.Trace, "WriteNotCommitted"));
                }
                catch (Exception recoveryError)
                {
                    Disable(recoveryError);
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
