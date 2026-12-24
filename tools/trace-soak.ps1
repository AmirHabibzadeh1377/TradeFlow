# Read-only local SQL diagnostics. Only use with a disposable test instance.
param([string]$Server, [string]$Database, [string]$OutputPath, [int]$WorkerId)
$ErrorActionPreference = 'Stop'
$config = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$config['Data Source'] = $Server
$config['Initial Catalog'] = $Database
$config['Integrated Security'] = $true
$conn = New-Object System.Data.SqlClient.SqlConnection($config.ConnectionString)
$file = [IO.File]::Open($OutputPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
$writer = New-Object IO.StreamWriter($file)
$writer.AutoFlush = $true
try {
    $conn.Open()
    $cmd = $conn.CreateCommand()
    $cmd.CommandText = @"
SET NOCOUNT ON;
DECLARE @id int=(SELECT TOP(1) request_session_id FROM sys.dm_tran_locks
 WHERE resource_database_id=DB_ID() AND resource_type='APPLICATION' AND resource_description LIKE '%ALT%');
SELECT
 (SELECT available_physical_memory_kb FROM sys.dm_os_sys_memory) freeKB,
 (SELECT physical_memory_in_use_kb FROM sys.dm_os_process_memory) sqlKB,
 (SELECT process_physical_memory_low FROM sys.dm_os_process_memory) lowMemory,
 (SELECT io_stall_write_ms FROM sys.dm_io_virtual_file_stats(DB_ID(),1)) dataWriteMs,
 (SELECT io_stall_write_ms FROM sys.dm_io_virtual_file_stats(DB_ID(),2)) logWriteMs,
 (SELECT io_stall_read_ms FROM sys.dm_io_virtual_file_stats(DB_ID(),1)) dataReadMs,
 (SELECT wait_type FROM sys.dm_exec_requests WHERE session_id=@id) currentWait,
 SUM(IIF(wait_type='WRITELOG',wait_time_ms,0)) writeLogMs,
 SUM(IIF(wait_type='MEMORY_ALLOCATION_EXT',wait_time_ms,0)) allocationMs,
 SUM(IIF(wait_type='WAIT_ON_SYNC_STATISTICS_REFRESH',wait_time_ms,0)) statsMs,
 SUM(IIF(wait_type LIKE 'PAGEIOLATCH%',wait_time_ms,0)) pageMs,
 SUM(IIF(wait_type LIKE 'LCK[_]%',wait_time_ms,0)) lockMs,
 SUM(IIF(wait_type LIKE 'SLEEP_B%',wait_time_ms,0)) bufferMs
FROM sys.dm_exec_session_wait_stats WHERE session_id=@id;
"@
    while ($worker = Get-Process -Id $WorkerId -ErrorAction SilentlyContinue) {
        $row = [ordered]@{utc=[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds();apiKB=[int]($worker.WorkingSet64/1024)}
        $reader = $cmd.ExecuteReader()
        try {
            if ($reader.Read()) {
                for ($i=0; $i -lt $reader.FieldCount; $i++) {
                    if (!$reader.IsDBNull($i)) { $row[$reader.GetName($i)]=$reader.GetValue($i) }
                }
            }
        } finally { $reader.Dispose() }
        $row.endUtc=[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
        $writer.WriteLine(($row | ConvertTo-Json -Compress))
        Start-Sleep -Seconds 2
    }
} finally { $writer.Dispose(); $conn.Dispose() }
