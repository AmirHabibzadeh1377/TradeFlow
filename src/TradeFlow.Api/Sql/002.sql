-- Executed under the same migration lock as 001.
IF EXISTS (SELECT 1 FROM dbo.TradeFlowVersion WHERE Version=2) RETURN;

ALTER TABLE dbo.TradeFlowVersion ADD LiveId uniqueidentifier NOT NULL DEFAULT NEWID();
CREATE TABLE dbo.MarketViews(
    Symbol varchar(64) COLLATE Latin1_General_100_BIN2 PRIMARY KEY REFERENCES dbo.Symbols,
    Seq bigint NOT NULL, Frame nvarchar(max) NOT NULL CHECK(ISJSON(Frame)=1),
    Trades nvarchar(max) NOT NULL CHECK(ISJSON(Trades)=1)
);
INSERT dbo.MarketViews(Symbol,Seq,Frame,Trades)
SELECT Symbol,0,CONCAT('{"symbol":"',Symbol,'","seq":0,"bids":[],"asks":[],"trades":[]}'),'[]'
FROM dbo.Symbols;
ALTER TABLE dbo.Inbox ADD Notified bit NOT NULL DEFAULT 0;
ALTER TABLE dbo.Outbox ADD PrivateUpdates nvarchar(max) NULL;
CREATE INDEX IX_Outbox_Head ON dbo.Outbox(Symbol,Seq) WHERE Sent=0;
EXEC('CREATE INDEX IX_Inbox_Pending ON dbo.Inbox(Consumer,Symbol,Seq) WHERE Notified=0');
UPDATE dbo.TradeFlowVersion SET Version=2 WHERE Version=1;
