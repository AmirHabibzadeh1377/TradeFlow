-- Run on the isolated SQL test instance after the ALT queue drains, before restart.
-- Counters cover the session/instance lifetime, including startup and warmup.
SET NOCOUNT ON;
SELECT w.wait_type,w.waiting_tasks_count,w.wait_time_ms FROM sys.dm_exec_session_wait_stats w WHERE w.session_id IN
(SELECT request_session_id FROM sys.dm_tran_locks WHERE resource_type='APPLICATION' AND resource_description LIKE '%ALT%')
AND w.wait_time_ms>0 ORDER BY w.wait_time_ms DESC;
SELECT TOP (14) s.execution_count AS calls, s.total_worker_time/1000 AS cpu_ms,s.total_elapsed_time/1000 AS elapsed_ms,s.total_logical_reads AS reads,LEFT(REPLACE(REPLACE(SUBSTRING(q.text,s.statement_start_offset/2+1,90),CHAR(13),' '),CHAR(10),' '),75) AS statement_text
FROM sys.dm_exec_query_stats s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) q
WHERE (q.text LIKE '%UPDATE dbo.Symbols%' OR q.text LIKE '%dbo.Inbox%' OR q.text LIKE '%dbo.Outbox%') AND s.execution_count>5
ORDER BY s.total_worker_time DESC;
SELECT num_of_writes,io_stall_write_ms FROM sys.dm_io_virtual_file_stats(DB_ID('TradeFlow'),2);
