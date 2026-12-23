using Microsoft.Data.SqlClient;

namespace TradeFlow.Api.Tests;

public sealed class ProjectionTests
{
    [Fact]
    public async Task UpgradeRetainsPendingFramesAndRollsBackOnInboxFailure()
    {
        using TestDatabase db = new();
        using (SqlConnection sql = new(db.Settings))
        {
            sql.Open();
            using SqlTransaction tx = sql.BeginTransaction();
            using SqlCommand migrate = new(Database.Script("001"), sql, tx);
            migrate.ExecuteNonQuery();
            tx.Commit();
        }
        db.Change("""
            UPDATE dbo.Symbols SET LastCommandSeq=1 WHERE Symbol='DEMO';
            INSERT dbo.Commands VALUES('DEMO',1,'a','r1','{}','{}','trace',1);
            INSERT dbo.Outbox(Symbol,Seq,Payload) VALUES('DEMO',1,
                '{"symbol":"DEMO","seq":1,"bids":[],"asks":[],"trades":[]}');
            """);
        Guid identity = Database.Migrate(db.Settings);
        Assert.Equal(identity, Database.Migrate(db.Settings));
        ProjectionStore store = new(new LiveSettings(db.Settings, "", "", identity.ToString("N")));
        Pending head = Assert.IsType<Pending>(await store.Head("DEMO", default));
        Assert.Equal(1, head.Seq);
        db.Change("ALTER TABLE dbo.Inbox ADD CONSTRAINT InjectFailure CHECK (Seq>1)");
        await Assert.ThrowsAsync<SqlException>(() => store.Apply("DEMO", 1, head.Payload, default));
        Assert.Equal(0, (await store.Read("DEMO", default)).Frame.Seq);
        Assert.Equal(0, db.Count("Inbox"));
        db.Change("ALTER TABLE dbo.Inbox DROP CONSTRAINT InjectFailure");
        Assert.False(await store.RepairTail("DEMO", default));
        await store.Mark("DEMO", 1, true, default);
        Assert.True(await store.RepairTail("DEMO", default));
        Assert.False(await store.RepairTail("DEMO", default));
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => store.Apply("DEMO", 1, head.Payload, default)));
        Assert.Equal(1, (await store.Read("DEMO", default)).Frame.Seq);
        Assert.Equal(1, db.Count("Inbox"));
        Notification notice = Assert.IsType<Notification>(await store.NextNotification("DEMO", default));
        Assert.Empty(notice.Updates);
        Assert.Equal(1, db.Count("Commands"));
    }
}
