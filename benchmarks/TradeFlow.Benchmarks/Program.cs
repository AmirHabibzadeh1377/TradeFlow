using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using TradeFlow.Core;

BenchmarkSwitcher.FromAssembly(typeof(EngineBenchmarks).Assembly).Run(args);

[MemoryDiagnoser]
[JsonExporterAttribute.Full]
[SimpleJob(launchCount: 1, warmupCount: 6, iterationCount: 30, invocationCount: 1)]
public class EngineBenchmarks
{
    private const int SmallBatch = 196_608;
    private const int SweepBatch = 3_072;
    private const int Books = 40, Depth = 10_000, Cancels = 8_000;
    private TradeEngine[] engines = [];
    private Command[] commands = [];

    private static PlaceOrder Buy(long quantity) =>
        new("DEMO", "buyer", "buy", "B", Side.Buy, OrderKind.Limit, TimeInForce.GTC, quantity, 200);

    private void Prepare(int batch, int count, bool distinctPrices, params Command[] inputs)
    {
        commands = inputs;
        var makers = new Command[count];
        for (int i = 0; i < count; i++)
        {
            string id = $"S{i}";
            makers[i] = new PlaceOrder("DEMO", "maker", id, id, Side.Sell, OrderKind.Limit,
                TimeInForce.GTC, 1, distinctPrices ? 100 + i : 100);
        }
        engines = new TradeEngine[batch];
        for (int k = 0; k < batch; k++)
        {
            TradeEngine engine = engines[k] = new();
            foreach (var maker in makers) engine.Execute(maker);
        }
    }

    [IterationSetup(Target = nameof(RestLimit))]
    public void Empty() => Prepare(SmallBatch, 0, false, Buy(1));

    [IterationSetup(Target = nameof(FillOne))]
    public void One() => Prepare(SmallBatch, 1, false, Buy(1));

    [IterationSetup(Target = nameof(Sweep100))]
    public void Sweep() => Prepare(SweepBatch, 100, true, Buy(100));

    [IterationSetup(Target = nameof(CancelMiddle10000))]
    public void Cancel()
    {
        Command[] inputs = new Command[Cancels];
        // Successive upper medians of the remaining FIFO: 5000, 4999, 5001, 4998, ...
        for (int i = 0; i < Cancels; i++)
        {
            int index = Depth / 2 + (i % 2 == 0 ? i / 2 : -(i + 1) / 2);
            inputs[i] = new CancelOrder("DEMO", "maker", $"cancel{i}", $"S{index}");
        }
        Prepare(Books, Depth, false, inputs);
    }

    private Outcome ExecuteBatch()
    {
        Outcome last = null!;
        foreach (TradeEngine engine in engines)
            foreach (Command command in commands)
                last = engine.Execute(command);
        return last;
    }

    [IterationCleanup]
    public void Check()
    {
        foreach (var engine in engines)
        {
            var order = engine.FindOrder("DEMO", commands[^1].OrderId);
            if (order == null || !engine.HasRequest(commands[^1]) ||
                (commands[^1] is CancelOrder ? order.CancelledQty != 1 :
                    commands[0] is PlaceOrder p && order.FilledQty != (engine.FindOrder("DEMO", "S0") == null ? 0 : p.Quantity)))
                throw new InvalidOperationException("Unexpected benchmark outcome");
        }
        engines = [];
    }

    [Benchmark(OperationsPerInvoke = SmallBatch)]
    public Outcome RestLimit() => ExecuteBatch();

    [Benchmark(OperationsPerInvoke = SmallBatch)]
    public Outcome FillOne() => ExecuteBatch();

    [Benchmark(OperationsPerInvoke = SweepBatch)]
    public Outcome Sweep100() => ExecuteBatch();

    [Benchmark(OperationsPerInvoke = Books * Cancels)]
    public Outcome CancelMiddle10000() => ExecuteBatch();
}
