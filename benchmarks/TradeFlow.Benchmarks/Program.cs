using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using TradeFlow.Core;

BenchmarkSwitcher.FromAssembly(typeof(EngineBenchmarks).Assembly).Run(args);

[MemoryDiagnoser]
[JsonExporterAttribute.Full]
[SimpleJob(launchCount: 1, warmupCount: 6, iterationCount: 30, invocationCount: 1)]
public class EngineBenchmarks
{
    private TradeEngine[] engines = [];
    private Command command = null!;
    private const int SmallBatch = 128;
    private const int SweepBatch = 8;

    private static PlaceOrder Buy(long quantity) =>
        new("DEMO", "buyer", "buy", "B", Side.Buy, OrderKind.Limit, TimeInForce.GTC, quantity, 200);

    private void Prepare(int batch, int count, bool distinctPrices, Command input)
    {
        command = input;
        engines = new TradeEngine[batch];
        for (int k = 0; k < batch; k++)
        {
            TradeEngine engine = engines[k] = new();
            for (int i = 0; i < count; i++)
            {
                string id = $"S{i}";
                engine.Execute(new PlaceOrder("DEMO", "maker", id, id, Side.Sell, OrderKind.Limit,
                    TimeInForce.GTC, 1, distinctPrices ? 100 + i : 100));
            }
        }
    }

    [IterationSetup(Target = nameof(RestLimit))]
    public void Empty() => Prepare(SmallBatch, 0, false, Buy(1));

    [IterationSetup(Target = nameof(FillOne))]
    public void One() => Prepare(SmallBatch, 1, false, Buy(1));

    [IterationSetup(Target = nameof(Sweep100))]
    public void Sweep() => Prepare(SweepBatch, 100, true, Buy(100));

    [IterationSetup(Target = nameof(CancelMiddle10000))]
    public void Cancel() => Prepare(1, 10_000, false, new CancelOrder("DEMO", "maker", "cancel", "S5000"));

    private Outcome ExecuteBatch()
    {
        Outcome last = null!;
        foreach (TradeEngine engine in engines) last = engine.Execute(command);
        return last;
    }

    [Benchmark(OperationsPerInvoke = SmallBatch)]
    public Outcome RestLimit() => ExecuteBatch();

    [Benchmark(OperationsPerInvoke = SmallBatch)]
    public Outcome FillOne() => ExecuteBatch();

    [Benchmark(OperationsPerInvoke = SweepBatch)]
    public Outcome Sweep100() => ExecuteBatch();

    [Benchmark]
    public Outcome CancelMiddle10000() => ExecuteBatch();
}
