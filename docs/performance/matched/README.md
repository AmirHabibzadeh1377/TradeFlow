# Matched API stress and soak

## Method

Docker Desktop on Windows, SQL Server 2022 Developer, RabbitMQ 4, Redis 7, .NET 10.0.16 Release, Node 24.24.0, loopback HTTP. Shared host, no external subscribers. We compared [ec316cf](https://github.com/AmirHabibzadeh1377/TradeFlow/commit/ec316cf) with [66457a0](https://github.com/AmirHabibzadeh1377/TradeFlow/commit/66457a0493df134267c99c01153c16df7639ee3d). Each completed staircase started on a separate fresh stack. The driver gained progress and error context logging before the soak. An intermediate build with only the trade window change timed out during warmup on a reused stack at DEMO sequence 16. Cause unconfirmed. It produced no complete stage and was excluded.

For each stage account b rests one Limit GTC sell at 100 ticks equal to the entire stage size. Account a submits one-lot Market IOC buys. Every scheduled buy must produce one unique execution at 100 with contiguous sequence numbers, a filled receipt and the matching trade ID. We also check the seller's aggregate quantity, status and fill count. The maker placement and a 30-fill warmup are excluded from measured rates. The previous empty-book expiration benchmark measures a different workload.

The driver targets fixed arrival times with up to 128 outstanding requests. Latency starts at scheduled dispatch, including driver backlog. Percentiles use nearest rank. Throughput divides fills by the longer of planned duration and time to last response. No retries. Peak lag is the largest sampled difference between committed and projected sequence (~500 ms polling). Each stage waits for projection and outbox convergence before proceeding. Delay to drain downstream is outside the HTTP rate. A capped run cannot establish sustainable throughput.

## Stress

One 15-second stage per rate, 2,625 timed fills per build. All checked receipts passed. Each cell shows baseline → optimized.

| Offered buys/s | Achieved fills/s | P95 ms | P99 ms | Peak lag | Dispatches blocked by cap |
|---:|---:|---:|---:|---:|---:|
| 15 | 15 → 15 | 55.81 → 54.54 | 77.45 → 77.27 | 4 → 3 | 0 → 0 |
| 30 | 30 → 29.96 | 70.48 → 457.22 | 99.31 → 532.25 | 9 → 17 | 0 → 0 |
| 50 | 47.86 → 49.98 | 2948.16 → 134.45 | 3060.08 → 225.15 | 229 → 37 | 147 → 0 |
| 80 | 67.32 → 70.39 | 3714.74 → 1953.73 | 3754.54 → 2010.93 | 623 → 395 | 974 → 439 |

The 50/s burst improved substantially. At 80/s the driver hit its cap and the projection fell behind. The 30/s regression coincided with cumulative writer commit time rising from 4.01 to 6.42 s for 450 buys. At 50/s commit time fell from 10.72 to 7.06 s. Storage variability and one staircase per build limit attribution.

SQL statement counters show two specific costs. Reusing the server's serialized public fills with ordered STRING_AGG and skipping empty frames reduced window CPU from 12,165 to 7,863 ms across the run (2,660 vs 2,655 calls). Directing the ordered outbox lookup to the existing filtered IX_Outbox_Head reduced logical reads per cached call from 545,708 / 785 to 10,537 / 2,494. These DMV counts cover cached plans at collection time and may reset on recompile. No durability, broker acknowledgement or checkpoint settings changed.

[Baseline samples](base.json) · [Optimized samples](fixed.json) · [Baseline SQL](base.txt) · [Optimized SQL](fixed.txt)

## Soak

**25 matched buys/s sustained over 600 seconds**, 15,000 timed fills, zero failed checks, no retries or blocked dispatches. This is a demonstrated operating point on one symbol, not a maximum. We chose aggregate P95 below 250 ms, P99 below 1 s, zero errors and no persistent backlog before starting the soak. [Samples and minute percentiles](soak.json) include a separate warmup on fresh DEMO after the optimized ALT run.

P50 31.86 ms, P95 136.19 ms, P99 383.35 ms, maximum 1,106.25 ms. Peak concurrent requests 28, server peak waiting 26, sampled peak waiting 24 and peak projection lag 45. Ops reads local sequence before SQL projection, so isolated negative lag samples reflect non-atomic sampling. All queues drained. Commit took 175.78 s in aggregate vs 65.01 s executing SQL. Occasional storage delays remain a risk.

| Minute | P95 ms | P99 ms | Max sampled waiting | Max sampled lag |
|---:|---:|---:|---:|---:|
|1|161.45|352.68|8|18|
|2|63.86|184.62|3|8|
|3|130.93|229.36|5|8|
|4|52.31|121.36|3|5|
|5|70.65|113.93|3|6|
|6|133.86|296.85|7|11|
|7|58.81|220.11|4|10|
|8|50.10|109.02|6|5|
|9|475.36|980.22|24|45|
|10|54.89|157.31|6|5|

Minute 9 breached the P95 target in isolation and recovered by minute 10. The trial does not establish a per-minute guarantee. App container memory samples at DEMO sequences 1,681 / 5,672 / 11,111 were 122.6 / 135.6 / 191.5 MiB. The in-memory order history grows. The default 100,000 command session limit allows roughly 67 minutes at 25 commands/s from empty, less with other writes. This test does not establish multi-hour performance, multi-fill sweeps or subscriber fan-out capacity.

SQL verified maker and taker identities, quantities, prices and notionals. On restart both symbols recovered and all seller execution IDs were checked again, including warmup.

| Symbol | Commands = orders = projected = notified | Fills | Unsent | Last checkpoint |
|---|---:|---:|---:|---:|
|ALT|2660|2655|0|2000|
|DEMO|15032|15030|0|15000|

## Reproduce

Use the [stack guide](../../../README.md#quick-start) with an isolated Compose project and unused ports. These commands create synthetic orders. Set TF_PORT to 25080. Run from repository root with a fresh stack for each build. Copy the driver into the baseline checkout and run only the first command there.

```sh
node tools/matched.mjs 25080 ALT .artifacts/stress.json 10x3 15x15 30x15 50x15 80x15
# Capture tools/profile.sql on the isolated SQL instance here.
node tools/matched.mjs 25080 DEMO .artifacts/soak.json 10x3 25x600
# After drain, run tools/verify-matched.sql in TradeFlow, restart the app and wait for readiness.
node tools/check-matched.mjs 25080 .artifacts/stress.json .artifacts/soak.json
```
