# M6 measurements

[P99 investigation and repeat soak](tail/README.md) includes the SQL wait samples and the comparison with the previous run.

[Two-hour matched soak](soak/README.md) measures 720,000 fills at a target of 100/s, including tail latency and recovery.

[Matched API stress and 10-minute soak](matched/README.md) covers real one-lot fills, SQL profiles and restart verification.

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

[Raw run 10](api.json) · [All measured commits and restart checks](profiles/summary.json) · [Previous comparison](#previous-api-load-report)

The median of three final runs was **67.86 requests/s**, up 57.6% from the
previous 43.04 median. It remains 6.6% below the historical single 72.63 sample.
On this Windows 11 i7-1355U host, Node 24.24.0 drove .NET 10.0.16 over loopback
on port 15080. Each isolated Docker Compose project used SQL Server 2022
Developer, RabbitMQ 4 and Redis 7. We sent 20 sequential warmups and 500
timed one-lot Market IOC buys with unique keys, one demo owner, eight
closed-loop workers, no retries and an empty ALT book. This measures durable
expiry and publication, not matching throughput. Latency includes response parsing.

| Median per metric | Previous report | Profiled baseline | Final | vs previous | vs baseline |
|---|---:|---:|---:|---:|---:|
| Requests/s | 43.04 | 41.41 | 67.86 | +57.6% | +63.8% |
| p50 ms | 155.52 | 176.95 | 112.76 | -27.5% | -36.3% |
| p95 ms | 253.45 | 318.12 | 152.05 | -40.0% | -52.2% |
| p99 ms | 284.06 | 415.94 | 244.16 | -14.0% | -41.3% |

### Diagnosis

The single writer serializes one durable transaction per command. In baseline
run 1, SQL execution and commit consumed 9.67 of 11.37 seconds. Engine and
view preparation took 59 ms total. In run 2 the test paused only RabbitMQ
and polled for sequence 520 before restarting it. SQL execution still took
5.23 s, versus 5.18 and 5.46 s in runs 1 and 3. This control does not
implicate synchronous broker delivery as the main wait. Its drain time
includes broker startup and is excluded from all medians.

* The baseline's busiest captured SQL statement by CPU was the order delta
  staging insert (386 ms across 520 calls in run 3). We now parse directly
  into the required writes, skip empty update/fill paths and reuse a prepared
  SQL command. A bounded key bitmap avoids SQL misses. A possible hit still
  reads the original receipt. Median SQL execution fell from 5,455 to 1,958 ms
  per 500 commands. This is the combined effect observed for the write path,
  not a CPU saving attributable to that one statement.
* Broker-confirmed messages now share the projection commit on matching
  delivery. One broadcaster checkpoints successful sends in groups of up to
  16, polling again after 50 ms for partial groups. A crash can repeat the
  pending prefix. Inbox deduplication and post-commit acknowledgement remain.
  Notification updates fell from 520 in run 3 to 34, 33 and 33. Median log
  file writes at inspection fell from 2,153 to 1,219 (-43.4%).
* Durable commit remains sensitive to storage. Runs 9 and 10 used identical
  binaries and inputs apart from unique keys. Commit rose from 4,465 to
  9,645 ms, accounting for 97% of the 5,333 ms increase in elapsed time.
  The writer's SQL flush and WRITELOG waits rose in parallel. The last
  baseline rerun also slowed. No delayed durability or command grouping
  was enabled. The original historical sample lacks phase counters, so
  neither its exact host conditions nor a specific physical device cause
  can be established. Shared-host timing and three runs per version limit
  inference. The final range was 39.36–67.92 requests/s.

### Measurements in execution order

Runs 1, 3 and 11 used the original path with counters (b355dd4). Run 4
changed only the journal path (2d3d8da). Runs 5–7 added combined confirmation
and notification batches (07cdc56). Runs 8–10 used the final bounded
checkpoint cursor (600806e). We used per-run nearest-rank percentiles and
compared medians of runs 1/3/11 and 8/9/10, without dropping slow runs.

All 5,500 timed responses were HTTP 200 with the expected Expired receipt.
Every run returned sequences 21–520 exactly once and reached 520 committed,
520 projected and zero unsent before and after an app restart. Peak worker
waiting depth was seven. Drain is time to observe convergence after the last
timed response, including observer shutdown and polling. It excludes any
subsequent time to finish client notifications.

| Run | Variant | Requests/s | p50 ms | p95 ms | p99 ms | Drain ms | Evidence |
|---|---|---:|---:|---:|---:|---:|---|
| [1](profiles/1.json) | Baseline | 43.96 | 165.3 | 285.1 | 415.9 | 5789 | [SQL](profiles/1.txt) |
| [2](profiles/2.json) | Broker paused | 35.70 | 216.2 | 331.3 | 409.5 | 34335 | [SQL](profiles/2.txt) |
| [3](profiles/3.json) | Baseline | 41.41 | 177.0 | 318.1 | 406.8 | 2198 | [SQL](profiles/3.txt) |
| [4](profiles/4.json) | SQL only | 42.51 | 185.1 | 325.6 | 432.6 | 5738 | [SQL](profiles/4.txt) |
| [5](profiles/5.json) | Relay v1 | 33.84 | 217.8 | 398.6 | 471.6 | 2253 | [SQL](profiles/5.txt) |
| [6](profiles/6.json) | Relay v1 | 80.61 | 98.7 | 133.7 | 197.9 | 809 | [SQL](profiles/6.txt) |
| [7](profiles/7.json) | Relay v1 | 35.76 | 207.3 | 368.9 | 526.6 | 1208 | [SQL](profiles/7.txt) |
| [8](profiles/8.json) | Final | 67.92 | 112.8 | 149.5 | 244.2 | 1373 | [SQL](profiles/8.txt) |
| [9](profiles/9.json) | Final | 67.86 | 112.4 | 152.0 | 197.2 | 1376 | [SQL](profiles/9.txt) |
| [10](api.json) | Final | 39.36 | 193.4 | 293.2 | 360.0 | 1187 | [SQL](profiles/10.txt) |
| [11](profiles/11.json) | Baseline | 29.40 | 258.8 | 433.2 | 516.2 | 4106 | [SQL](profiles/11.txt) |

### Phase timings and SQL evidence

Elapsed through Commit are milliseconds for the 500 timed requests. Worker
counters are cumulative per symbol since process start. Subtract the warmed
sample from atCompletion. They exclude queue waits. Execute includes client
and server time. Writes and Stall (ms) are cumulative database log-file
counts at inspection. Flush and WRITELOG (ms) are cumulative ALT writer
session waits. SQL counters include startup, warmup and drain, may overlap
and must not be added to client times. The first two runs only captured
waits and file statistics. Other SQL files include a top-14 query sample.

| Run | Variant | Elapsed | Lookup | Prepare | Encode | Begin | Execute | Commit | Writes | Stall | Flush | WRITELOG | Evidence |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| [1](profiles/1.json) | Baseline | 11373 | 788 | 59 | 159 | 629 | 5181 | 4494 | 2233 | 5598 | 3259 | 690 | [SQL](profiles/1.txt) |
| [2](profiles/2.json) | Broker paused | 14006 | 753 | 46 | 138 | 640 | 5232 | 7141 | 2197 | 11130 | 4426 | 2258 | [SQL](profiles/2.txt) |
| [3](profiles/3.json) | Baseline | 12073 | 853 | 59 | 162 | 670 | 5455 | 4800 | 2121 | 2262 | 3218 | 930 | [SQL](profiles/3.txt) |
| [4](profiles/4.json) | SQL only | 11761 | 0 | 68 | 192 | 850 | 2401 | 8191 | 2197 | 6642 | 5223 | 2334 | [SQL](profiles/4.txt) |
| [5](profiles/5.json) | Relay v1 | 14777 | 0 | 57 | 165 | 863 | 2595 | 11014 | 1609 | 7548 | 7845 | 2839 | [SQL](profiles/5.txt) |
| [6](profiles/6.json) | Relay v1 | 6202 | 0 | 41 | 123 | 578 | 1624 | 3782 | 1602 | 1455 | 2664 | 606 | [SQL](profiles/6.txt) |
| [7](profiles/7.json) | Relay v1 | 13982 | 0 | 62 | 138 | 814 | 2492 | 10343 | 1575 | 9706 | 6313 | 3730 | [SQL](profiles/7.txt) |
| [8](profiles/8.json) | Final | 7362 | 0 | 63 | 152 | 659 | 1958 | 4456 | 1219 | 1287 | 3149 | 756 | [SQL](profiles/8.txt) |
| [9](profiles/9.json) | Final | 7369 | 0 | 54 | 223 | 645 | 1882 | 4465 | 1227 | 1236 | 3152 | 698 | [SQL](profiles/9.txt) |
| [10](api.json) | Final | 12702 | 37 | 51 | 134 | 659 | 2096 | 9645 | 1217 | 6940 | 5748 | 3566 | [SQL](profiles/10.txt) |
| [11](profiles/11.json) | Baseline | 17008 | 920 | 48 | 192 | 709 | 5708 | 9363 | 2153 | 9031 | 6734 | 2581 | [SQL](profiles/11.txt) |

Use the [reproduction steps](#reproduce) below on a fresh isolated stack.
Run [profile.sql](../../tools/profile.sql) as a diagnostic administrator in
that isolated SQL instance immediately after drain, before restarting the app.
No additional application permissions are needed. Check ALT /ops after
restart. Validate the timings with `node tools/load-report.mjs .artifacts/load.json`.

## Previous API load report


[Previous raw samples](api-runs/421495b-f.json) · [Restart checks](api-runs/restart.json)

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
| [421495b](api-runs/421495b-f.json) | 11.62 | 43.04 | 175.40 | 253.45 | 284.06 | 117 |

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
