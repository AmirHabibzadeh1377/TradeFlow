using System.Data;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using TradeFlow.Core;

namespace TradeFlow.Api;

internal enum FaultPoint { BeforeCommit, AfterCommit }

internal sealed class SqlJournal(string settings, string symbol, int interval,
    Action<FaultPoint>? inject = null) : IDisposable
{
    private long lookup, prepare, encode, begin, execute, commit, commits;
    private static double Ms(ref long counter) => TimeSpan.FromTicks(Interlocked.Read(ref counter)).TotalMilliseconds;
    internal object Timings => new
    {
        lookupMs = Ms(ref lookup), prepareMs = Ms(ref prepare), encodeMs = Ms(ref encode),
        beginMs = Ms(ref begin), executeMs = Ms(ref execute), commitMs = Ms(ref commit),
        commits = Interlocked.Read(ref commits)
    };
    internal void RecordPrepare(TimeSpan duration) => Interlocked.Add(ref prepare, duration.Ticks);

    private static readonly string AppendSql = Database.Script("Append");
    // Single writer. A collision costs one SQL read, never a false duplicate.
    // Two independent probes keep false positives low in long sessions.
    // The filter is rebuilt from committed keys under the writer lock.
    private const int Width = 1 << 23;
    private readonly System.Collections.BitArray seen = new(2 * Width);
    private static (int A, int B) Slots(string owner, string key) =>
        (HashCode.Combine(owner, key) & (Width - 1), Width + (HashCode.Combine(key, owner, 1) & (Width - 1)));
    private void Remember((int A, int B) slots) => seen[slots.A] = seen[slots.B] = true;
    private SqlCommand? append;
    private SqlTransaction? transaction;
    private readonly List<(int A, int B)> pending = [];
    private SqlConnection connection = null!;

    private SqlCommand Query(string sql)
    {
        SqlCommand query = new(sql, connection, transaction);
        query.Parameters.Add("@symbol", SqlDbType.VarChar, 64).Value = symbol;
        return query;
    }

    private static void Identity(SqlCommand query, Command command)
    {
        query.Parameters.Add("@owner", SqlDbType.VarChar, 64).Value = command.OwnerId;
        query.Parameters.Add("@key", SqlDbType.VarChar, 64).Value = command.RequestId;
    }

    public (TradeEngine Engine, Snapshot State) Recover()
    {
        Dispose();
        // A session lock must never be returned to a pool or silently reconnected.
        SqlConnectionStringBuilder config = new(settings)
        {
            Pooling = false, ConnectRetryCount = 0, ApplicationIntent = ApplicationIntent.ReadWrite
        };
        connection = new(config.ConnectionString);
        connection.Open();
        using SqlCommand query = Query(Database.Script("Recover"));
        query.CommandTimeout = 300;
        query.Parameters.AddWithValue("@resource", "TradeFlow:writer:" + symbol);
        using SqlDataReader rows = query.ExecuteReader();
        rows.Read();
        long last = rows.GetInt64(0);
        long checkpoint = rows.GetInt64(1);
        TradeEngine engine = new();
        Snapshot state = Snapshot.Empty;
        if (checkpoint > 0)
        {
            if (rows.GetInt32(2) is not (1 or 3)) throw new InvalidDataException("Unknown snapshot format");
            state = JsonSerializer.Deserialize<Snapshot>(rows.GetString(3))!;
            if (state.Seq != checkpoint ||
                state.Orders.Values.Select(e => e.AcceptedSeq).Distinct().Count() != state.Orders.Count ||
                state.Orders.Any(pair => pair.Value.Order.Source.Symbol != symbol ||
                pair.Key != pair.Value.Order.Source.OrderId || pair.Value.AcceptedSeq <= 0 || pair.Value.AcceptedSeq > checkpoint))
                throw new InvalidDataException("Invalid checkpoint");
            engine.Restore(symbol, checkpoint, state.Orders.Values.OrderBy(e => e.AcceptedSeq).Select(e => e.Order));
        }
        rows.NextResult();
        while (rows.Read())
        {
            string id = rows.GetString(0);
            if (!state.Orders.ContainsKey(id)) engine.RememberClosed(symbol, id, rows.GetString(1));
        }
        rows.NextResult();
        while (rows.Read())
        {
            long seq = rows.GetInt64(0);
            Command input = JsonSerializer.Deserialize<Command>(rows.GetString(1))!;
            if (input.Symbol != symbol || input.OwnerId != rows.GetString(3) || input.RequestId != rows.GetString(4)
                || seq != state.Seq + 1) throw new InvalidDataException($"Journal mismatch at {seq}");
            Receipt receipt = engine.ExecuteNew(input).Receipt;
            Execution[] executions = JsonSerializer.Deserialize<Execution[]>(rows.GetString(5))!;
            if (receipt.CommandSeq != seq || JsonSerializer.Serialize(receipt) != rows.GetString(2)
                || !receipt.Executions.SequenceEqual(executions))
                throw new InvalidDataException($"Replay mismatch at {seq}");
            state = state.Advance(receipt, engine);
            if (state.Seq % interval == 0) state = state.Compact(engine);
        }
        if (state.Seq != last) throw new InvalidDataException("Incomplete recovery");
        if (!rows.NextResult()) throw new InvalidDataException("Missing request keys");
        seen.SetAll(false);
        long keys = 0;
        while (rows.Read())
        {
            Remember(Slots(rows.GetString(0), rows.GetString(1)));
            keys++;
        }
        if (keys != last) throw new InvalidDataException("Incomplete request keys");
        engine.VerifyInvariants();
        return (engine, state);
    }

    internal bool MayExist(Command command)
    {
        var slots = Slots(command.OwnerId, command.RequestId);
        return seen[slots.A] && seen[slots.B];
    }

    public Decision? Lookup(Command command)
    {
        long start = Stopwatch.GetTimestamp();
        try { return LookupCore(command); }
        finally { Interlocked.Add(ref lookup, Stopwatch.GetElapsedTime(start).Ticks); }
    }

    private Decision? LookupCore(Command command)
    {
        using SqlCommand query = Query("""
            SELECT InputJson,ReceiptJson,TraceId FROM dbo.Commands
            WHERE Symbol=@symbol AND OwnerId=@owner AND RequestId=@key
            """);
        Identity(query, command);
        using SqlDataReader row = query.ExecuteReader();
        if (!row.Read()) return null;
        Receipt receipt = JsonSerializer.Deserialize<Command>(row.GetString(0)) == command
            ? JsonSerializer.Deserialize<Receipt>(row.GetString(1))!
            : new(ResultCode.IdempotencyConflict, null, null, [], []);
        return new(receipt, row.GetString(2));
    }

    public Snapshot Append(TradeEngine engine, Command input, Receipt receipt, Snapshot state, MarketFrame frame, string trace)
    {
        long start = Stopwatch.GetTimestamp();
        IEnumerable<string> changed = receipt.Executions.Select(e => e.MakerOrderId);
        if (receipt.Order != null) changed = changed.Append(input.OrderId);
        var changes = changed.Select(id =>
        {
            Entry entry = state.Orders[id];
            OrderSnapshot o = entry.Order;
            return new { o.Source, o.Status, o.FilledQty, o.LeavesQty, o.CancelledQty,
                o.ExpiredQty, o.Notional, entry.AcceptedSeq, entry.Reason };
        }).ToArray();
        SqlCommand query = append ??= CreateAppend();
        query.Parameters["@owner"].Value = input.OwnerId;
        query.Parameters["@key"].Value = input.RequestId;
        query.Parameters["@seq"].Value = state.Seq;
        query.Parameters["@trace"].Value = trace;
        int inserts = input is PlaceOrder && receipt.Order != null ? 1 : 0;
        query.Parameters["@inserts"].Value = inserts;
        query.Parameters["@updates"].Value = changes.Length - inserts;
        query.Parameters["@fills"].Value = receipt.Executions.Length;
        void Json(string key, string? value) =>
            query.Parameters[key].Value = (object?)value ?? DBNull.Value;
        Json("@input", JsonSerializer.Serialize(input));
        Json("@receipt", JsonSerializer.Serialize(receipt));
        Json("@changes", JsonSerializer.Serialize(changes));
        Json("@private", JsonSerializer.Serialize(changes.Select(c => new PersonalUpdate(c.Source.OwnerId,
            new OrderUpdate(c.Source.OrderId, c.Status.ToString(), c.FilledQty, c.LeavesQty,
                c.CancelledQty, c.ExpiredQty, c.Reason)))));
        Json("@frame", JsonSerializer.Serialize(frame, JsonSerializerOptions.Web));
        if (state.Seq % interval == 0) state = state.Compact(engine);
        Json("@snapshot", state.Seq % interval == 0 ? JsonSerializer.Serialize(state) : null);

        Interlocked.Add(ref encode, Stopwatch.GetElapsedTime(start).Ticks);
        start = Stopwatch.GetTimestamp();
        transaction ??= connection.BeginTransaction();
        Interlocked.Add(ref begin, Stopwatch.GetElapsedTime(start).Ticks);
        start = Stopwatch.GetTimestamp();
        query.Transaction = transaction;
        query.ExecuteNonQuery();
        Interlocked.Add(ref execute, Stopwatch.GetElapsedTime(start).Ticks);
        pending.Add(Slots(input.OwnerId, input.RequestId));
        return state;
    }

    public void Commit()
    {
        if (transaction == null) return;
        inject?.Invoke(FaultPoint.BeforeCommit);
        long start = Stopwatch.GetTimestamp();
        transaction.Commit();
        transaction.Dispose();
        transaction = null;
        Interlocked.Add(ref commit, Stopwatch.GetElapsedTime(start).Ticks);
        foreach (var slots in pending) Remember(slots);
        Interlocked.Add(ref commits, pending.Count);
        pending.Clear();
        inject?.Invoke(FaultPoint.AfterCommit);
    }

    private SqlCommand CreateAppend()
    {
        SqlCommand query = Query(AppendSql);
        query.Parameters.Add("@owner", SqlDbType.VarChar, 64);
        query.Parameters.Add("@key", SqlDbType.VarChar, 64);
        query.Parameters.Add("@seq", SqlDbType.BigInt);
        query.Parameters.Add("@trace", SqlDbType.NVarChar, 256);
        foreach (string key in new[] { "@updates", "@inserts", "@fills" })
            query.Parameters.Add(key, SqlDbType.Int);
        foreach (string key in new[] { "@input", "@receipt", "@changes", "@private", "@frame", "@snapshot" })
            query.Parameters.Add(key, SqlDbType.NVarChar, -1);
        query.Prepare();
        return query;
    }

    public void Dispose()
    {
        transaction?.Dispose();
        transaction = null;
        pending.Clear();
        append?.Dispose();
        append = null;
        connection?.Dispose();
    }
}
