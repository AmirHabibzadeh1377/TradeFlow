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

[Latest raw samples](api.json) · [Restart checks](api-runs/restart.json)

Windows 11 x64, i7-1355U, Node 24.24.0, Docker Desktop on loopback port
15080, .NET 10.0.16, SQL Server 2022 Developer, RabbitMQ 4 and Redis 7.
Each run used a fresh ALT book, 20 sequential warmups and 500 timed requests
on eight closed-loop workers. One demo actor submitted unique one-lot Market
IOC buys without retries. The empty book yields Expired orders, so these runs
exercise durable writes without matching. Latency includes response parsing.
Percentiles use nearest ranks. The last row is the published run.

| Source and samples | Seconds | Requests/s | p50 ms | p95 ms | p99 ms | Peak sampled unsent |
|---|---:|---:|---:|---:|---:|---:|
| [900214b](api-runs/900214b.json) | 6.88 | 72.63 | 97.35 | 188.08 | 246.47 | 122 |
| [900214b](api-runs/900214b-g.json) | 9.68 | 51.67 | 140.11 | 259.70 | 356.90 | 162 |
| [7debdb3](api-runs/7debdb3-a.json) | 11.30 | 44.24 | 169.01 | 299.33 | 357.60 | 218 |
| [33c397e](api-runs/33c397e-b.json) | 8.71 | 57.42 | 135.71 | 213.36 | 226.10 | 224 |
| [04ae03f](api-runs/04ae03f-c.json) | 10.21 | 48.95 | 157.69 | 270.63 | 303.83 | 188 |
| [04ae03f](api-runs/04ae03f-d.json) | 11.46 | 43.64 | 175.00 | 281.28 | 332.18 | 149 |
| [421495b](api-runs/421495b-e.json) | 12.07 | 41.44 | 155.52 | 392.39 | 510.43 | 127 |
| [421495b](api.json) | 11.62 | 43.04 | 175.40 | 253.45 | 284.06 | 117 |

All runs had 0/500 errors, HTTP 200 and each command sequence from 21 to
520 exactly once. Observed waiting depth peaked at seven, both in the
monitor and at admission, excluding the executing command. The observer
waited 20 ms between HTTP polls. Peak unpublished rows are separate from
the worker queue and may miss spikes. Every run drained to 520 committed,
520 projected and zero unsent. Restart checks on the new runs confirmed the
same state after restarting only the app.

### Interpretation

The first 900214b row is the archived report. The second is a control rerun
of that API and driver after the other runs, with current static web assets
for the readiness check. The API endpoints exercised do not load the dashboard.
7debdb3 was main at the start of this review. 33c397e replaced two full
order-history scans per outbox frame with the book's ordered price totals,
materialized changed orders once and replaced per-command temporary table
DDL with a keyed SQL table variable. Two 04ae03f trials tested a server-side
transaction wrapper. It showed no consistent advantage and was reverted.
421495b retains the late-rollback regression test. Its src and tools trees
are identical to 33c397e.

| Metric | Median of three retained-code runs | vs archived | vs old API rerun | vs starting main |
|---|---:|---:|---:|---:|
| Requests/s | 43.04 | -40.7% | -16.7% | -2.7% |
| p50 ms | 155.52 | +59.8% | +11.0% | -8.0% |
| p95 ms | 253.45 | +34.8% | -2.4% | -15.3% |
| p99 ms | 284.06 | +15.3% | -20.4% | -20.6% |

Each metric is the median of the three run-level values (33c397e and both
421495b runs). Percentages use unrounded values. Throughput ranged from
41.44 to 57.42 requests/s and p99 from 226.10 to 510.43 ms. The archived
72.63 requests/s was not reproduced even on the old API (51.67 requests/s).
The current samples do not establish a throughput improvement or isolate
the cause of the gap. Tail latencies varied substantially. Other applications
and containers were active. The app acknowledged writes before publication
caught up. In the last run 405 of 520 commands were projected at the first
post-load check, with convergence observed 2.48 s after the timed requests.

The driver now checks exact status and sequence ranges. The first operator
read after monitoring stops is recorded as atCompletion. settledMs measures
time from the last timed response through observed convergence, including
monitor shutdown and 250 ms polling intervals. It is excluded from throughput.
These are shared-host observations, not estimates of saturation, mixed-book
performance or browser delivery latency.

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
driver writes synthetic orders and saves .artifacts/load.json. The recorded
runs used port 15080. Preserve existing volumes.
