using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace TradeFlow.Api;

internal sealed class ProjectionStore(LiveSettings settings)
{
    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;

    private async Task<T> Query<T>(string symbol, string sql, Func<SqlCommand, Task<T>> run,
        CancellationToken token, long seq = 0)
    {
        await using SqlConnection connection = new(settings.Sql);
        await connection.OpenAsync(token);
        using SqlCommand command = new(sql, connection);
        command.Parameters.Add("@symbol", SqlDbType.VarChar, 64).Value = symbol;
        command.Parameters.AddWithValue("@seq", seq);
        return await run(command);
    }

    public Task<long> Unsent(string symbol, CancellationToken token) =>
        Query(symbol, "SELECT COUNT_BIG(*) FROM dbo.Outbox WHERE Symbol=@symbol AND Sent=0",
            async cmd => (long)(await cmd.ExecuteScalarAsync(token))!, token);

    public Task<Pending?> Head(string symbol, CancellationToken token) =>
        Query<Pending?>(symbol, """
            SELECT Seq,Payload FROM (
                SELECT TOP(1) Seq,Payload,NextAttemptUtc FROM dbo.Outbox WITH (INDEX(IX_Outbox_Head))
                WHERE Symbol=@symbol AND Sent=0 ORDER BY Seq
            ) head WHERE NextAttemptUtc<=SYSUTCDATETIME()
            """, async cmd =>
        {
            using SqlDataReader row = await cmd.ExecuteReaderAsync(token);
            return await row.ReadAsync(token) ? new(row.GetInt64(0), row.GetString(1)) : null;
        }, token);

    // A confirmed message may disappear with a broker volume before the consumer commits.
    public async Task<bool> RepairTail(string symbol, CancellationToken token)
    {
        Pending? missing = await Query<Pending?>(symbol, """
            SELECT o.Seq,o.Payload FROM dbo.MarketViews v
            JOIN dbo.Outbox o ON o.Symbol=v.Symbol AND o.Seq=v.Seq+1
            WHERE v.Symbol=@symbol AND o.Sent=1
            """, async cmd =>
        {
            using SqlDataReader row = await cmd.ExecuteReaderAsync(token);
            return await row.ReadAsync(token) ? new(row.GetInt64(0), row.GetString(1)) : null;
        }, token);
        if (missing == null) return false;
        await Apply(symbol, missing.Seq, missing.Payload, token);
        return true;
    }

    public Task Mark(string symbol, long seq, bool sent, CancellationToken token) =>
        Query(symbol, """
            UPDATE dbo.Outbox SET Sent=@sent,Attempts=Attempts+1,
                NextAttemptUtc=DATEADD(second,1,SYSUTCDATETIME())
            WHERE Symbol=@symbol AND Seq=@seq AND Sent=0
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("@sent", sent);
            return cmd.ExecuteNonQueryAsync(token);
        }, token, seq);

    public Task<Projection> Read(string symbol, CancellationToken token) =>
        Query(symbol, "SELECT Frame,Trades FROM dbo.MarketViews WHERE Symbol=@symbol", async cmd =>
        {
            using SqlDataReader row = await cmd.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token)) throw new InvalidDataException("Missing SQL market view");
            return new Projection(JsonSerializer.Deserialize<MarketFrame>(row.GetString(0), Web)!,
                JsonSerializer.Deserialize<Fill[]>(row.GetString(1), Web)!);
        }, token);

    // Advance one sequence per transaction. A later delivery repairs missing earlier
    // frames from the immutable outbox, without executing any trading command.
    public async Task Apply(string symbol, long seq, string payload, CancellationToken token, bool confirmed = false)
    {
        if (seq <= 0) throw new InvalidDataException("Invalid sequence");
        bool more;
        do
        {
            more = await Query(symbol, """
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                DECLARE @last bigint, @prior nvarchar(max), @frame nvarchar(max), @next bigint;
                SELECT @last=Seq,@prior=Trades FROM dbo.MarketViews WITH(UPDLOCK,HOLDLOCK)
                    WHERE Symbol=@symbol;
                IF @last IS NULL THROW 51100,'Missing projection',1;
                IF @confirmed=1
                    UPDATE dbo.Outbox SET Sent=1,Attempts=Attempts+1
                    WHERE Symbol=@symbol AND Seq=@seq AND Sent=0
                        AND Payload COLLATE Latin1_General_100_BIN2=@body;
                IF EXISTS(SELECT 1 FROM dbo.Inbox WHERE Consumer='market-v1' AND Symbol=@symbol AND Seq=@seq)
                BEGIN
                    COMMIT;
                    SELECT 0;
                    RETURN;
                END;
                IF NOT EXISTS(SELECT 1 FROM dbo.Outbox WHERE Symbol=@symbol AND Seq=@seq
                    AND Payload COLLATE Latin1_General_100_BIN2=@body)
                    THROW 51101,'Unknown market delivery',1;
                SET @next=@last+1;
                SELECT @frame=Payload FROM dbo.Outbox WHERE Symbol=@symbol AND Seq=@next;
                IF @frame IS NULL OR @next>@seq THROW 51102,'Missing market frame',1;
                -- Both inputs contain server-serialized public Fill objects. Preserve
                -- their JSON, reversing only the incoming fills (newest first).
                DECLARE @trades nvarchar(max)=@prior;
                IF JSON_QUERY(@frame,'$.trades')<>N'[]'
                    SELECT @trades=N'['+STRING_AGG(value,N',') WITHIN GROUP (ORDER BY pos)+N']'
                    FROM (
                        SELECT TOP(100) pos,value FROM (
                            SELECT -1-CONVERT(int,[key]) AS pos,value FROM OPENJSON(@frame,'$.trades')
                            UNION ALL SELECT CONVERT(int,[key]),value FROM OPENJSON(@prior)
                        ) f ORDER BY pos
                    ) recent;
                UPDATE dbo.MarketViews SET Seq=@next,Frame=@frame,Trades=COALESCE(@trades,'[]')
                    WHERE Symbol=@symbol;
                INSERT dbo.Inbox(Consumer,Symbol,Seq) VALUES('market-v1',@symbol,@next);
                COMMIT;
                SELECT IIF(@next<@seq,1,0);
                """, async cmd =>
            {
                cmd.Parameters.AddWithValue("@confirmed", confirmed);
                cmd.Parameters.Add("@body", SqlDbType.NVarChar, -1).Value = payload;
                return (int)(await cmd.ExecuteScalarAsync(token))! == 1;
            }, token, seq);
        } while (more);
    }

    public Task<List<Notification>> Notifications(string symbol, CancellationToken token, long after = 0, int limit = 16) =>
        Query<List<Notification>>(symbol, """
            SELECT TOP(@limit) o.Payload,o.PrivateUpdates FROM dbo.Inbox i
            JOIN dbo.Outbox o ON i.Symbol=o.Symbol AND i.Seq=o.Seq
            WHERE i.Consumer='market-v1' AND i.Symbol=@symbol AND i.Notified=0 AND i.Seq>@seq ORDER BY i.Seq
            """, async cmd =>
        {
            cmd.Parameters.AddWithValue("@limit", limit);
            using SqlDataReader row = await cmd.ExecuteReaderAsync(token);
            List<Notification> batch = [];
            while (await row.ReadAsync(token))
                batch.Add(new(JsonSerializer.Deserialize<MarketFrame>(row.GetString(0), Web)!,
                    row.IsDBNull(1) ? [] : JsonSerializer.Deserialize<PersonalUpdate[]>(row.GetString(1))!));
            return batch;
        }, token, after);

    public Task Notified(string symbol, long seq, CancellationToken token) =>
        Query(symbol, """
            UPDATE dbo.Inbox SET Notified=1 WHERE Consumer='market-v1' AND Symbol=@symbol AND Seq<=@seq AND Notified=0
            """, cmd => cmd.ExecuteNonQueryAsync(token), token, seq);
}
