-- Run once as database owner on an existing, dedicated TradeFlow database.
-- Keep automatic statistics enabled and move refreshes off the writer path.
IF DB_ID() <= 4 OR OBJECT_ID('dbo.TradeFlowVersion') IS NULL
    THROW 51220, 'Select the TradeFlow application database.', 1;
IF NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id=DB_ID() AND is_auto_update_stats_on=1)
    THROW 51221, 'Automatic statistics updates are disabled. Review this database manually.', 1;
ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS_ASYNC ON;
SELECT name,is_auto_update_stats_on,is_auto_update_stats_async_on FROM sys.databases WHERE database_id=DB_ID();
