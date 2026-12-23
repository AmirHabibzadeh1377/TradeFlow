-- Run against the disposable matched.mjs database after notifications drain.
SET NOCOUNT ON;
IF EXISTS (
    SELECT 1 FROM dbo.Executions e
    JOIN dbo.Orders m ON m.Symbol=e.Symbol AND m.OrderId=e.MakerOrderId
    JOIN dbo.Orders t ON t.Symbol=e.Symbol AND t.OrderId=e.TakerOrderId
    WHERE m.OwnerId<>'b' OR t.OwnerId<>'a' OR m.AcceptedSeq>=t.AcceptedSeq
       OR t.AcceptedSeq<>e.Seq OR e.PriceTicks<>100 OR e.Quantity<>1 OR e.FillIndex<>1
       OR LEFT(t.OrderId,LEN(m.OrderId)+1)<>m.OrderId+'_'
) THROW 51200,'Invalid matched pair',1;

IF EXISTS (
    SELECT 1 FROM dbo.Orders o
    LEFT JOIN (SELECT Symbol,MakerOrderId,SUM(Quantity) qty FROM dbo.Executions
        GROUP BY Symbol,MakerOrderId) m ON m.Symbol=o.Symbol AND m.MakerOrderId=o.OrderId
    WHERE o.FilledQty<>o.OriginalQty OR o.Notional<>100*o.FilledQty
       OR (o.OwnerId='b' AND ISNULL(m.qty,0)<>o.FilledQty)
       OR (o.OwnerId='a' AND NOT EXISTS (SELECT 1 FROM dbo.Executions e
           WHERE e.Symbol=o.Symbol AND e.Seq=o.AcceptedSeq AND e.TakerOrderId=o.OrderId))
) THROW 51201,'Unbalanced orders',1;

SELECT s.Symbol,s.LastCommandSeq AS commands,v.Seq AS projected,
    (SELECT COUNT(*) FROM dbo.Orders WHERE Symbol=s.Symbol) AS orders,
    (SELECT COUNT(*) FROM dbo.Executions WHERE Symbol=s.Symbol) AS fills,
    (SELECT COUNT(*) FROM dbo.Inbox WHERE Symbol=s.Symbol AND Notified=1) AS notified,
    (SELECT COUNT(*) FROM dbo.Outbox WHERE Symbol=s.Symbol AND Sent=0) AS pending,
    (SELECT MAX(Seq) FROM dbo.Snapshots WHERE Symbol=s.Symbol) AS lastCheckpoint
FROM dbo.Symbols s JOIN dbo.MarketViews v ON v.Symbol=s.Symbol;
