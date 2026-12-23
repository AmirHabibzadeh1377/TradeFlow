SET XACT_ABORT ON;
UPDATE dbo.Symbols SET LastCommandSeq=@seq
WHERE Symbol=@symbol AND LastCommandSeq=@seq-1 AND RulesVersion=1;
IF @@ROWCOUNT<>1 THROW 51002, 'Symbol sequence or rules conflict', 1;

INSERT dbo.Commands(Symbol,Seq,OwnerId,RequestId,InputJson,ReceiptJson,TraceId,EngineVersion)
VALUES(@symbol,@seq,@owner,@key,@input,@receipt,@trace,1);

-- Keep this small per-command set in one batch without creating and dropping a temp table.
DECLARE @delta TABLE (
    OrderId varchar(64) COLLATE Latin1_General_100_BIN2 PRIMARY KEY, OwnerId varchar(64),
    Side tinyint, Kind tinyint, Tif tinyint, PriceTicks bigint, OriginalQty bigint,
    Status tinyint, FilledQty bigint, LeavesQty bigint, CancelledQty bigint, ExpiredQty bigint,
    Notional bigint, AcceptedSeq bigint, Reason varchar(64)
);
INSERT @delta
SELECT * FROM OPENJSON(@changes) WITH (
    OrderId varchar(64) '$.Source.OrderId', OwnerId varchar(64) '$.Source.OwnerId',
    Side tinyint '$.Source.Side', Kind tinyint '$.Source.Kind', Tif tinyint '$.Source.Tif',
    PriceTicks bigint '$.Source.PriceTicks', OriginalQty bigint '$.Source.Quantity',
    Status tinyint, FilledQty bigint, LeavesQty bigint, CancelledQty bigint, ExpiredQty bigint,
    Notional bigint, AcceptedSeq bigint, Reason varchar(64)
);
UPDATE o SET Status=c.Status,FilledQty=c.FilledQty,LeavesQty=c.LeavesQty,
    CancelledQty=c.CancelledQty,ExpiredQty=c.ExpiredQty,Notional=c.Notional,Reason=c.Reason
FROM dbo.Orders o JOIN @delta c ON o.OrderId=c.OrderId
WHERE o.Symbol=@symbol AND c.AcceptedSeq<@seq;
IF @@ROWCOUNT<>(SELECT COUNT(*) FROM @delta WHERE AcceptedSeq<@seq)
    THROW 51003, 'Missing resting order', 1;

INSERT dbo.Orders(Symbol,OrderId,OwnerId,AcceptedSeq,Side,Kind,Tif,PriceTicks,Status,
    OriginalQty,FilledQty,LeavesQty,CancelledQty,ExpiredQty,Notional,Reason)
SELECT @symbol,OrderId,OwnerId,AcceptedSeq,Side,Kind,Tif,PriceTicks,Status,
    OriginalQty,FilledQty,LeavesQty,CancelledQty,ExpiredQty,Notional,Reason
FROM @delta WHERE AcceptedSeq=@seq;

INSERT dbo.Executions(Symbol,Seq,FillIndex,MakerOrderId,TakerOrderId,PriceTicks,Quantity)
SELECT @symbol,@seq,FillIndex,MakerOrderId,TakerOrderId,PriceTicks,Quantity
FROM OPENJSON(@receipt,'$.Executions') WITH (
    FillIndex int,MakerOrderId varchar(64),TakerOrderId varchar(64),PriceTicks bigint,Quantity bigint
);
INSERT dbo.Events(Symbol,Seq,EventIndex,Kind,SchemaVersion,Payload)
SELECT @symbol,@seq,JSON_VALUE(value,'$.EventIndex'),JSON_VALUE(value,'$.Kind'),
    JSON_VALUE(value,'$.SchemaVersion'),value FROM OPENJSON(@receipt,'$.Events');

INSERT dbo.Outbox(Symbol,Seq,Payload,PrivateUpdates) VALUES(@symbol,@seq,@frame,@private);
IF @snapshot IS NOT NULL
    INSERT dbo.Snapshots(Symbol,Seq,FormatVersion,Payload,PayloadHash)
    VALUES(@symbol,@seq,1,@snapshot,HASHBYTES('SHA2_256',@snapshot));
