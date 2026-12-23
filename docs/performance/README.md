# M6 measurements

Measured source [900214b](https://github.com/AmirHabibzadeh1377/TradeFlow/commit/900214b403ef2efbd34e7d6fa53bd5c5d26f3e43).
Machine: Intel Core i7-1355U, 12 logical CPUs, Windows 11 x64. These are local,
single-machine samples. Other applications and Docker services were running.
The engine benchmark began after the HTTP run finished.

## Matching engine

Release, .NET SDK 10.0.103, .NET runtime 10.0.3, BenchmarkDotNet 0.15.8.
[Original BenchmarkDotNet JSON](BenchmarkDotNet.json) · [Derived rates](engine.json)

| Operation | Mean (µs) | Std. dev. (µs) | Commands/s¹ | Managed bytes/command |
|---|---:|---:|---:|---:|
| Rest one limit on an empty book | 1.319 | 0.493 | 757,920 | 1,294 |
| Buy one lot from a single maker | 1.473 | 0.808 | 678,898 | 1,022 |
| Buy 100 lots across 100 prices | 164.267 | 44.760 | 6,088 | 52,674 |
| Cancel S5000 from 10,000 orders at one price | 24.257 | 9.237 | 41,225 | 424 |

¹ Rates are 1,000,000,000 divided by mean nanoseconds per command. A sweep
counts as one command with 100 fills. The results describe isolated operations.
They exclude SQL, HTTP, projections and publication. They do not predict sustained
exchange capacity.

One process launch, six warmups and 30 measurement iterations per case.
IterationSetup builds fresh independent books before each timed batch. Batch
sizes are 128, 128, 8 and 1 respectively. Each engine receives one measured
command. MemoryDiagnoser measures managed allocation. BenchmarkDotNet flagged
short iterations in all four cases and a multimodal distribution for the sweep.
BenchmarkDotNet excluded three upper outliers for FillOne, one for Sweep100 and two for cancellation.
Short samples, especially cancellation, are sensitive to scheduling, CPU boost
and cache state. Use repeated runs on a quiet machine before comparing changes.

## API load

[Raw responses, timing samples and queue observations](api.json)

The Node 24.24.0 client used HTTP over loopback to Docker Desktop with
SQL Server 2022 Developer, .NET 10.0.16, RabbitMQ 4 and Redis 7.
Twenty sequential warmups preceded 500 timed requests on eight closed-loop
workers, all using the same demo identity with distinct request and order IDs.
Each request was a one-lot Market IOC buy on an empty ALT book. Expected result
was HTTP 200 with Expired status. No retries. This workload exercises durable
command processing without matching. Latency includes response body parsing.

| Metric | Result |
|---|---:|
| Run duration | 6.884 s |
| Throughput | 72.63 requests/s |
| p50 / p95 / p99 | 97.35 / 188.08 / 246.47 ms |
| HTTP, transport or receipt errors | 0 / 500 (0%) |
| Highest sampled waiting count | 7 |
| Highest observed at admission | 7 |
| Final committed / projected sequence | 520 / 520 |
| Remaining unpublished rows | 0 |

Nearest-rank percentiles cover all timed requests. A separate observer sampled
the queue every 20 ms plus HTTP turnaround. Admission high-water readings span
the worker lifetime including warmup. These counts exclude the executing command
and may miss brief spikes. After draining, the API container was restarted and
the operator endpoint again reported 520 committed and 520 projected.
This run did not measure saturation, a mixed order book or browser delivery latency.

## Reproduce

From the repository root, follow the [stack guide](../../README.md#quick-start)
using a fresh Compose project and an unused ALT symbol. The load driver writes
synthetic orders and refuses a nonempty ALT history. Port 5080 is the guide
default. The recorded test used an isolated project on port 15080.

```sh
node tools/load.mjs 5080 500 8
dotnet run -c Release --project benchmarks/TradeFlow.Benchmarks -- --filter "*"
node tools/engine-report.mjs BenchmarkDotNet.Artifacts/results/EngineBenchmarks-report-full.json .artifacts/engine.json
```

The driver writes .artifacts/load.json. Run the exporter immediately on the same
checkout as the benchmark so its recorded commit matches the measured code.
Use a separate fresh project for a new load run. Preserve existing volumes.
