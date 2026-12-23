# Two-hour matched API soak

**720,000 unique fills in 7,200.023 seconds (99.9997/s). The throughput target was reached on average. The latency target failed.** 109 of 120 minutes met P95 below 250 ms, 112 met P99 below 1 s. The full-run P99 was 13.82 s. Do not promise 100/s with a one-second tail bound.

[Measured source c9cbb5b](https://github.com/AmirHabibzadeh1377/TradeFlow/commit/c9cbb5b) · [Raw JSONL](final.jsonl) · [Driver](../../../tools/soak.mjs) · [Earlier matched test](../matched/README.md)

| Metric | Previous 10 min | Current 120 min |
|---|---:|---:|
| Target fills/s | 25 | 100 |
| Completed buys | 15,000 | 720,000 |
| P50 ms | 31.86 | 11.983 |
| P95 ms | 136.19 | 83.372 |
| P99 ms | 383.35 | 13,819.175 |
| Max ms | 1,106.25 | 32,425.950 |
| Dispatches waiting for a client slot | 0 | 13,186 |
| Peak sampled projection gap | 45 | 195 |
| Final unsent | 0 | 0 |

The new run used a fourfold offered rate, 12 times the duration and different storage. These numbers cannot isolate the effect of code changes. Windows, .NET 10.0.3 Release, Node 24.24.0, SQL Server 2025 LocalDB Express on D (12 GiB data, 512 MiB log preallocated, SIMPLE recovery, normal durable commits), RabbitMQ 4 and Redis 7 in Docker. The earlier run used containerized SQL Server 2022 and .NET 10.0.16. There were no external feed subscribers.

## Controls and failures

On the same LocalDB host, [bf1bee6 baseline](localbase.json) achieved 24.85/s for 20 s at 25 offered. At 100/s all 6,000 buy receipts were checked but the projection was still at 5,801 of 6,533 after the 60 s drain deadline. The driver saves only completed stages. The [intermediate pilot](localpilot.json) with batching achieved 25/s and 99.98/s over 20 and 60 s respectively and drained. Its 100/s P95 was 121.75 ms and P99 481.3 ms. Both short tests used one maker per stage and smaller initial files.

An earlier long attempt timed out after 22 complete minutes during host sleep transitions. All 135,232 committed commands eventually projected. A subsequent startup exposed an invalid SQL index hint on notification updates. After correcting the syntax and verifying the filtered index, we restarted on a fresh database. Only the continuous two-hour run contributes to the current column.

## Workload and interpretation

120 sell limits from account b rested FIFO at 100 ticks, 6,000 units each. Account a sent one-lot Market IOC buys against ALT every 10 ms, with 128 concurrent requests maximum and no retries. The clock excludes maker submission. Latency starts at the scheduled time and includes any client backlog. Nearest-rank percentiles use all timed buys. Minute buckets follow scheduled arrival. The JSONL records cumulative cap hits, approximate two-second queue samples, minute summaries, aggregate results and seller verification. Ops fields are sampled non-atomically.

- Minutes 13–15 had P95 of 20.66, 30.53 and 9.77 seconds. Backlog cleared by minute 16. Minute 80 reached 4.11 seconds. The driver caught up after bursts, so mean throughput hides stalls.
- The writer session recorded 394.75 s of WRITELOG waits (max 241 ms) and 106.43 s of MEMORY_ALLOCATION_EXT waits (max 11.225 s). The largest allocation wait was already present at minute 21. These cumulative counters cannot attribute every stall to a specific cause. Further validation needs time-correlated host and SQL memory traces on a dedicated machine.
- A filtered index bounds the pending notification search. Batched projection updates reuse the public JSON and retain one Inbox entry per sequence. Command retries and ownership checks survive eviction. History pages use indexed SQL reads with a shared symbol lock for consistency, so large reads can delay writes.

## Integrity and storage

All 720,000 HTTP fills matched the expected sequence, quantity and price, with no gaps, duplicates or failed checks. All 120 maker histories matched FIFO trade IDs. SQL confirmed 720,000 units on each side, zero leaves, 72,000,000 tick-units of notional, 720,120 notified commands, projected sequence 720,120 and zero unsent. After process restart readiness took about 58 seconds. The sequence and projection still matched and the first seller plus first and last buyer histories were checked again.

SQL used 5,822 MiB. Across 720 checkpoints, payloads ranged from 33,972 to 111,438 bytes. API working set samples at roughly 126k, 317k, 500k and 720k commands were 116, 132, 159 and 240 MiB. Archived owner IDs still consume memory. Full recovery still verifies historical execution data. Neither storage nor recovery time is constant.

## Reproduce

Use an isolated empty database and fresh ALT book following the [persistence guide](../../../README.md#m3-persistence). Start the API with writable SQL, live delivery, working RabbitMQ and Redis, port 25080, BatchSize=16, SnapshotInterval=1000 and MaxCommands=900000. Defaults are 1 and 100000 for batch size and session limit respectively. Keep the host awake. Choose a new output file on a volume with sufficient space.

```sh
node tools/soak.mjs 25080 .artifacts/soak.jsonl 120 100
```

The driver fails on an invalid receipt, timeout, missing sequence, incomplete drain or inconsistent maker history. A successful process exit validates correctness. Evaluate latency and rate separately.
