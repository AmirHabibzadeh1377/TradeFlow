IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.Executions') AND name='IX_Executions_Maker')
    CREATE INDEX IX_Executions_Maker ON dbo.Executions(Symbol,MakerOrderId,Seq,FillIndex)
        INCLUDE(PriceTicks,Quantity);
