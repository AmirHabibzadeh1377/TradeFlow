IF DB_ID('TradeFlow') IS NULL
BEGIN
    EXEC('CREATE DATABASE TradeFlow');
    EXEC('ALTER DATABASE TradeFlow SET AUTO_UPDATE_STATISTICS_ASYNC ON');
END;
GO
IF SUSER_ID('tradeflow_app') IS NULL
    CREATE LOGIN tradeflow_app WITH PASSWORD='$(APP_PASSWORD)';
GO
USE TradeFlow;
IF USER_ID('tradeflow_app') IS NULL
BEGIN
    CREATE USER tradeflow_app FOR LOGIN tradeflow_app;
    ALTER ROLE db_ddladmin ADD MEMBER tradeflow_app;
    ALTER ROLE db_datareader ADD MEMBER tradeflow_app;
    ALTER ROLE db_datawriter ADD MEMBER tradeflow_app;
    GRANT VIEW DEFINITION TO tradeflow_app;
END;
GO
