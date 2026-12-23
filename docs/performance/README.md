# M6 measurements

## Matching engine

[Measured source 3f1ee93](https://github.com/AmirHabibzadeh1377/TradeFlow/commit/3f1ee937f1eaff2fda870737ee7542bc34eb5d56) · [Full BenchmarkDotNet data](BenchmarkDotNet.json) · [Derived results](engine.json) · [Console summary and outlier hints](summary.txt)

Windows 11 x64, Intel Core i7-1355U (12 logical CPUs), .NET SDK 10.0.103,
runtime 10.0.3, Release, BenchmarkDotNet 0.15.8. The local run used logical
CPU 4 (mask 16), blocking workstation GC, a hexadecimal Gen 0 setting of
0x10000000 (256 MiB) and disabled tiered compilation for the benchmark child.
The application does not inherit these settings.

| Operation | Mean µs | 99.9% CI ± µs | Median µs | SD µs | Commands/s | Managed B/command |
|---|---:|---:|---:|---:|---:|---:|
| Rest limit | 1.995 | 0.134 | 1.951 | 0.197 | 501,189 | 1,288 |
| Fill one | 2.313 | 0.076 | 2.311 | 0.111 | 432,363 | 1,016 |
| Sweep 100 | 150.338 | 2.947 | 149.406 | 4.131 | 6,652 | 52,585 |
| Cancel middle | 1.907 | 0.081 | 1.902 | 0.119 | 524,514 | 756 |

Rates are 1e9 divided by mean ns per command. A sweep counts once for 100 fills.
The interval describes the estimated mean across batches. These figures exclude
SQL, HTTP and publication, and do not estimate individual request percentiles.

### Sampling checks

| Operation | Commands/iteration | Shortest actual ms | Retained/actual | MValue |
|---|---:|---:|---:|---:|
| Rest limit | 98,304 | 161.18 | 29/30 | 2.33 |
| Fill one | 98,304 | 205.96 | 29/30 | 2 |
| Sweep 100 | 3,584 | 520.02 | 27/30 | 2.25 |
| Cancel middle | 160,000 | 250.23 | 29/30 | 2.14 |

One process launch per case, six warmups and 30 measured iterations. Minimum
duration includes every actual workload iteration before BenchmarkDotNet's
default outlier handling. The full JSON preserves those samples. No short
iteration or multimodality warnings were emitted in this run. Scheduling,
power management and GC still affect these single-machine observations.

Setup builds independent engines with immutable inputs before timing. Cleanup
checks request keys and resulting order quantities after timing. Rest uses an
empty book, FillOne has one maker and Sweep100 has 100 one-lot asks priced
100 through 199. The cancellation batch uses 20 books starting with 10,000
one-lot orders at one price. Each receives 8,000 unique cancellations at the
current upper midpoint (S5000, S4999, S5001, ...). Pre-cancel depth ranges
from 10,000 to 2,001. Results include index and receipt cache growth.
The old single cancellation at exactly 10,000 and the previous small batches
have different cache and allocation behavior. Do not interpret changes as
engine speedups or regressions.

### Calibration history

All four cases ran together at each stage. The first large batches cleared
the 100 ms recommendation but [rest and fill](calibration/batches.json)
were bimodal. With smaller working sets and CPU affinity,
[sweep and cancellation](calibration/affinity.json) had multiple modes.
The explicit blocking GC job and larger Gen 0 budget left a warning on
[sweep](calibration/gc.json). The reported run lengthened that batch.
The tables above use only the last complete run. The earlier summaries
document variability and the measured commits.

## API load

Historical HTTP sample from [900214b](https://github.com/AmirHabibzadeh1377/TradeFlow/commit/900214b403ef2efbd34e7d6fa53bd5c5d26f3e43).
The API load test was separate and was not repeated for this engine report.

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

From the repository root, run the engine alone. The export directory must exist.
Use a valid affinity mask for the host if logical CPU 4 is unavailable. The
manual CI job leaves affinity to the runner.

```sh
dotnet run -c Release --project benchmarks/TradeFlow.Benchmarks -- --filter "*" --affinity 16 --envVars DOTNET_TieredCompilation:0 DOTNET_GCgen0size:10000000
node tools/engine-report.mjs BenchmarkDotNet.Artifacts/results/EngineBenchmarks-report-full.json BenchmarkDotNet.Artifacts/engine.json
```

Export immediately from the measured checkout. Inspect the console diagnostics
and raw samples before publishing. For the separate HTTP test follow the
[stack guide](../../README.md#quick-start) with a fresh Compose project and
run `node tools/load.mjs 5080 500 8` against an unused ALT symbol. The
driver writes synthetic orders and saves .artifacts/load.json. The historical
run used port 15080. Preserve existing volumes.
