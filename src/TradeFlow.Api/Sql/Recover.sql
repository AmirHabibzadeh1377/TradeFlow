DECLARE @lock int;
EXEC @lock = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive',
    @LockOwner='Session', @LockTimeout=1000;
IF @lock<0 THROW 51004, 'Another writer owns this symbol', 1;

DECLARE @last bigint, @checkpoint bigint=0;
SELECT @last=LastCommandSeq FROM dbo.Symbols WHERE Symbol=@symbol AND RulesVersion=1;
IF @last IS NULL THROW 51005, 'Missing symbol or incompatible rules', 1;
IF (SELECT COUNT_BIG(*) FROM dbo.Commands WHERE Symbol=@symbol)<>@last OR
    EXISTS(SELECT 1 FROM dbo.Commands WHERE Symbol=@symbol AND (Seq>@last OR EngineVersion<>1))
    THROW 51006, 'Command gap or incompatible engine version', 1;
IF EXISTS(SELECT 1 FROM dbo.Events WHERE Symbol=@symbol AND SchemaVersion<>1)
    THROW 51007, 'Incompatible event schema', 1;
SELECT TOP(1) @checkpoint=Seq FROM dbo.Snapshots WHERE Symbol=@symbol ORDER BY Seq DESC;
IF EXISTS(SELECT 1 FROM dbo.Snapshots WHERE Symbol=@symbol AND Seq=@checkpoint
    AND PayloadHash<>HASHBYTES('SHA2_256',Payload))
    THROW 51008, 'Corrupt checkpoint', 1;
-- Version 1 receipts serialize these fields in declaration order. Identifiers are ASCII.
IF EXISTS (SELECT 1 FROM dbo.Commands c WHERE c.Symbol=@symbol AND c.Seq<=@checkpoint
    AND ISNULL(JSON_QUERY(c.ReceiptJson,'$.Executions'),N'') COLLATE Latin1_General_100_BIN2 <>
    COALESCE((SELECT e.Symbol,e.Seq AS CommandSeq,e.FillIndex,e.MakerOrderId,e.TakerOrderId,e.PriceTicks,e.Quantity
        FROM dbo.Executions e WHERE e.Symbol=c.Symbol AND e.Seq=c.Seq ORDER BY FillIndex FOR JSON PATH),N'[]'))
    THROW 51009, 'Checkpoint execution mismatch', 1;
IF (SELECT COUNT_BIG(*) FROM dbo.Outbox WHERE Symbol=@symbol)<>@last
    THROW 51010, 'Missing outbox history', 1;
SELECT @last,@checkpoint,FormatVersion,Payload
FROM (VALUES(1)) dummy(n) LEFT JOIN dbo.Snapshots ON Symbol=@symbol AND Seq=@checkpoint;

-- Orders still live at the checkpoint may have closed during the replay tail.
SELECT OrderId,OwnerId FROM dbo.Orders WHERE Symbol=@symbol AND AcceptedSeq<=@checkpoint;

SELECT c.Seq,c.InputJson,c.ReceiptJson,c.OwnerId,c.RequestId,
    COALESCE((SELECT e.Symbol,e.Seq AS CommandSeq,e.FillIndex,e.MakerOrderId,e.TakerOrderId,e.PriceTicks,e.Quantity
     FROM dbo.Executions e WHERE e.Symbol=c.Symbol AND e.Seq=c.Seq ORDER BY FillIndex FOR JSON PATH), N'[]')
FROM dbo.Commands c WHERE c.Symbol=@symbol AND c.Seq>@checkpoint ORDER BY c.Seq;

-- Rebuild the worker's bounded negative lookup filter under the writer lock.
SELECT OwnerId,RequestId FROM dbo.Commands WHERE Symbol=@symbol;
