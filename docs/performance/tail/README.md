# Matched API latency at 100 fills/s

[Measured code c2dd57e](https://github.com/AmirHabibzadeh1377/TradeFlow/commit/c2dd57e) · [Previous soak](../soak/README.md) · [New run](stable.jsonl) · [SQL and host samples](TFstable70.jsonl)

The continuous 120-minute run completed 720,000 one-lot buys in 7,200.046 seconds. All 120 scheduled minutes passed P95 below 250 ms and P99 below 1 second. The worst minute had P95 of 160.36 ms across the P95 series and the largest minute P99 was 580.447 ms. This establishes performance for one run and workload on a shared Windows host.

| Metric | Previous | Repeat |
|---|---:|---:|
| Achieved fills/s | 99.9997 | 99.9994 |
| P50 ms | 11.983 | 12.736 |
| P95 ms | 83.372 | 34.068 |
| P99 ms | 13,819.175 | 79.571 |
| Maximum ms | 32,425.950 | 792.197 |
| Blocked dispatches at 128 outstanding | 13,186 | 0 |
| Peak outstanding | 128 | 78 |
| Cumulative request-key lookup ms | 182,213 | 2,125 |

Latency still starts at scheduled arrival. The new driver additionally measures time to dispatch (P99 14.561 ms) and HTTP duration through response decoding (P99 73.214 ms). Percentiles are computed independently. The driver verified unique contiguous fills, price, quantity and FIFO IDs for every seller. SQL confirmed 720,000 fills and units, zero leaves and 720,120 notified commands. Final projection equalled sequence 720,120 with zero unsent.

## What stalled

The [historical samples](../soak/final.jsonl) show just 16 more completions between 761,943 and 783,262 ms. By the latter sample about 2,275 scheduled buys were outstanding, including requests waiting to be issued. The single writer and capped client propagated that deficit to subsequent arrivals. The old run recorded an 11.225 s maximum memory allocation wait but lacked time-aligned wait counters. The initial trigger of that particular stall cannot be conclusively reconstructed.

The [20-minute control](control.jsonl) on the prior application reproduced shorter SQL stalls. [Writer wait deltas](TFcontrol68.jsonl) show synchronous statistics refresh in all four control minutes with P99 above 150 ms. Each row uses the largest adjacent statistics wait delta in that minute. Host snapshots are approximately two seconds apart. The monitor started after the first few seconds of the control.

| Minute | Control refresh wait ms | Control P99 ms | Repeat P99 ms |
|---|---:|---:|---:|
| 13 | 539 | 451.823 | 39.473 |
| 15 | 693 | 424.280 | 46.056 |
| 17 | 845 | 655.609 | 55.912 |
| 19 | 659 | 410.975 | 69.337 |

Moving automatic refresh to the background removed this wait (3,170 ms cumulative in control, zero in the full repeat). Plans may briefly use older statistics. The enlarged two-probe bitmap reduced SQL lookup time near minute 20 from 5,734 to 53 ms. Both probes must hit before checking SQL. SQL remains authoritative on possible duplicates and uncertain commits. The changes were measured together, so their individual contributions to P99 cannot be separated. Two interrupted trials (58 and 21 complete minutes) were excluded, with no stitching of results.

## Reproduction

Use the [previous topology and settings](../soak/README.md) with a fresh dedicated database on D, SQL Server 2025 LocalDB, SIMPLE recovery, .NET 10.0.3 Release, RabbitMQ and Redis, one ALT writer, BatchSize 16, MaxCommands 900000 and SnapshotInterval 1000. The repeat used Node 24.22.3 versus 24.24.0 previously. No external subscribers. After migrations run [async-stats.sql](../../../tools/async-stats.sql) as database owner if provisioned externally. To revert that setting use ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS_ASYNC OFF on the same database.

In a second terminal run [trace-soak.ps1](../../../tools/trace-soak.ps1) with PowerShell 7, the local integrated-auth server, database, new output path and API process ID. It records cumulative writer waits, memory and database file stalls until the API exits. Then run the driver from the repository root.

```powershell
pwsh -File tools/trace-soak.ps1 -Server '(localdb)\MSSQLLocalDB' -Database TradeFlow -OutputPath .artifacts/waits.jsonl -WorkerId $apiProcessId
# In the load terminal
node tools/soak.mjs 25080 .artifacts/repeat.jsonl 120 100
```
