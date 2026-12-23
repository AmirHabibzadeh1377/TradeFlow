using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using TradeFlow.Core;

namespace TradeFlow.Api;

internal sealed class OrderHistory(LiveSettings settings)
{
    internal async Task<List<Entry>> Read(string symbol, string owner, string? id, long? before,
        int limit, CancellationToken token)
    {
        await using SqlConnection connection = new(settings.Sql);
        await connection.OpenAsync(token);
        // Keep order quantities and both sides of their fills at one committed sequence.
        using SqlCommand cmd = new("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @seq bigint;
            SELECT @seq=LastCommandSeq FROM dbo.Symbols WITH(HOLDLOCK) WHERE Symbol=@symbol;
            WITH page AS (
                SELECT TOP(@limit) * FROM dbo.Orders
                WHERE Symbol=@symbol AND OwnerId=@owner AND AcceptedSeq<@before
                    AND (@id IS NULL OR OrderId=@id)
                ORDER BY AcceptedSeq DESC
            )
            SELECT p.AcceptedSeq,p.OrderId,p.Side,p.Kind,p.Tif,p.OriginalQty,p.PriceTicks,
                   p.LeavesQty,p.FilledQty,p.CancelledQty,p.ExpiredQty,p.Notional,p.Reason,
                   (SELECT CONCAT(@symbol,':',f.Seq,':',f.FillIndex) TradeId,f.PriceTicks,f.Quantity
                    FROM (
                        SELECT Seq,FillIndex,PriceTicks,Quantity FROM dbo.Executions
                        WHERE Symbol=@symbol AND MakerOrderId=p.OrderId
                        UNION ALL
                        SELECT Seq,FillIndex,PriceTicks,Quantity FROM dbo.Executions
                        WHERE Symbol=@symbol AND Seq=p.AcceptedSeq AND TakerOrderId=p.OrderId
                    ) f ORDER BY f.Seq,f.FillIndex FOR JSON PATH)
            FROM page p ORDER BY p.AcceptedSeq DESC OPTION(RECOMPILE);
            COMMIT;
            """, connection);
        cmd.Parameters.Add("@symbol", SqlDbType.VarChar, 64).Value = symbol;
        cmd.Parameters.Add("@owner", SqlDbType.VarChar, 64).Value = owner;
        cmd.Parameters.Add("@id", SqlDbType.VarChar, 64).Value = (object?)id ?? DBNull.Value;
        cmd.Parameters.AddWithValue("@before", before ?? long.MaxValue);
        cmd.Parameters.AddWithValue("@limit", limit);
        List<Entry> result = [];
        using SqlDataReader row = await cmd.ExecuteReaderAsync(token);
        while (await row.ReadAsync(token))
        {
            PlaceOrder source = new(symbol, owner, "", row.GetString(1), (Side)row.GetByte(2),
                (OrderKind)row.GetByte(3), (TimeInForce)row.GetByte(4), row.GetInt64(5),
                row.IsDBNull(6) ? null : row.GetInt64(6));
            OrderSnapshot order = new(source, row.GetInt64(7), row.GetInt64(8), row.GetInt64(9),
                row.GetInt64(10), row.GetInt64(11));
            result.Add(new(row.GetInt64(0), order, row.IsDBNull(13) ? [] :
                JsonSerializer.Deserialize<System.Collections.Immutable.ImmutableList<Fill>>(row.GetString(13))!,
                row.IsDBNull(12) ? null : row.GetString(12)));
        }
        await row.NextResultAsync(token);
        return result;
    }
}
