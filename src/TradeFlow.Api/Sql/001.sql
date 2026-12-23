SET XACT_ABORT ON;
DECLARE @lock int;
EXEC @lock = sys.sp_getapplock @Resource='TradeFlow:migrate', @LockMode='Exclusive',
    @LockOwner='Transaction', @LockTimeout=15000;
IF @lock < 0 THROW 51000, 'Migration lock unavailable', 1;

IF OBJECT_ID('dbo.TradeFlowVersion') IS NOT NULL
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.TradeFlowVersion WHERE Version IN (1,2))
        THROW 51001, 'Unsupported schema version', 1;
    RETURN;
END;

CREATE TABLE dbo.TradeFlowVersion(Version int PRIMARY KEY);
CREATE TABLE dbo.Symbols(
    Symbol varchar(64) COLLATE Latin1_General_100_BIN2 PRIMARY KEY,
    LastCommandSeq bigint NOT NULL CHECK(LastCommandSeq>=0),
    RulesVersion int NOT NULL
);
INSERT dbo.Symbols VALUES ('DEMO',0,1),('ALT',0,1);

CREATE TABLE dbo.Commands(
    Symbol varchar(64) COLLATE Latin1_General_100_BIN2 REFERENCES dbo.Symbols,
    Seq bigint NOT NULL CHECK(Seq>0),
    OwnerId varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    RequestId varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    InputJson nvarchar(max) NOT NULL CHECK(ISJSON(InputJson)=1),
    ReceiptJson nvarchar(max) NOT NULL CHECK(ISJSON(ReceiptJson)=1),
    TraceId nvarchar(256) NOT NULL,
    EngineVersion int NOT NULL,
    PRIMARY KEY(Symbol,Seq), UNIQUE(Symbol,OwnerId,RequestId)
);
CREATE TABLE dbo.Orders(
    Symbol varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    OrderId varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    OwnerId varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    AcceptedSeq bigint NOT NULL,
    Side tinyint NOT NULL, Kind tinyint NOT NULL, Tif tinyint NOT NULL,
    PriceTicks bigint NULL CHECK(PriceTicks>0), Status tinyint NOT NULL,
    OriginalQty bigint NOT NULL CHECK(OriginalQty>0),
    FilledQty bigint NOT NULL CHECK(FilledQty>=0),
    LeavesQty bigint NOT NULL CHECK(LeavesQty>=0),
    CancelledQty bigint NOT NULL CHECK(CancelledQty>=0),
    ExpiredQty bigint NOT NULL CHECK(ExpiredQty>=0),
    Notional bigint NOT NULL, Reason varchar(64) NULL,
    PRIMARY KEY(Symbol,OrderId), FOREIGN KEY(Symbol,AcceptedSeq) REFERENCES dbo.Commands,
    CHECK(OriginalQty=FilledQty+LeavesQty+CancelledQty+ExpiredQty)
);
CREATE INDEX IX_Orders_Owner ON dbo.Orders(Symbol,OwnerId,AcceptedSeq DESC);
CREATE TABLE dbo.Executions(
    Symbol varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Seq bigint NOT NULL, FillIndex int NOT NULL CHECK(FillIndex>0),
    MakerOrderId varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    TakerOrderId varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    PriceTicks bigint NOT NULL CHECK(PriceTicks>0), Quantity bigint NOT NULL CHECK(Quantity>0),
    PRIMARY KEY(Symbol,Seq,FillIndex), FOREIGN KEY(Symbol,Seq) REFERENCES dbo.Commands,
    FOREIGN KEY(Symbol,MakerOrderId) REFERENCES dbo.Orders,
    FOREIGN KEY(Symbol,TakerOrderId) REFERENCES dbo.Orders
);
CREATE TABLE dbo.Events(
    Symbol varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Seq bigint NOT NULL, EventIndex int NOT NULL CHECK(EventIndex>0),
    Kind int NOT NULL, SchemaVersion int NOT NULL, Payload nvarchar(max) NOT NULL,
    PRIMARY KEY(Symbol,Seq,EventIndex), FOREIGN KEY(Symbol,Seq) REFERENCES dbo.Commands
);
CREATE TABLE dbo.Outbox(
    Symbol varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL, Seq bigint NOT NULL,
    Payload nvarchar(max) NOT NULL, Sent bit NOT NULL DEFAULT 0,
    Attempts int NOT NULL DEFAULT 0, NextAttemptUtc datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),
    PRIMARY KEY(Symbol,Seq), FOREIGN KEY(Symbol,Seq) REFERENCES dbo.Commands
);
CREATE INDEX IX_Outbox_Due ON dbo.Outbox(Sent,NextAttemptUtc);
CREATE TABLE dbo.Inbox(
    Consumer varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Symbol varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL, Seq bigint NOT NULL,
    PRIMARY KEY(Consumer,Symbol,Seq)
);
CREATE TABLE dbo.Snapshots(
    Symbol varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL, Seq bigint NOT NULL,
    FormatVersion int NOT NULL, Payload nvarchar(max) NOT NULL, PayloadHash binary(32) NOT NULL,
    PRIMARY KEY(Symbol,Seq), FOREIGN KEY(Symbol,Seq) REFERENCES dbo.Commands
);
INSERT dbo.TradeFlowVersion(Version) VALUES(1);
