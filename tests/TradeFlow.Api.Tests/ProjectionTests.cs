using Microsoft.Data.SqlClient;

namespace TradeFlow.Api.Tests;

public sealed class ProjectionTests
{
    [Fact]
    public async Task ConfirmedPrefixKeepsFillOrderAndSupportsRedelivery()
    {
        using TestDatabase db = new();
        Guid id = Database.Migrate(db.Settings);
        ProjectionStore store = new(new LiveSettings(db.Settings, "", "", id.ToString("N"), 8));
        for (int seq = 1; seq <= 4; seq++)
        {
            Fill[] fills = [new($"ALT:{seq}:1", 100, 1), new($"ALT:{seq}:2", 101, 2)];
            string body = System.Text.Json.JsonSerializer.Serialize(new MarketFrame("ALT", seq, [], [], fills),
                System.Text.Json.JsonSerializerOptions.Web);
            db.Change($$"""
                INSERT dbo.Commands VALUES('ALT',{{seq}},'a','r{{seq}}','{}','{}','trace',1);
                INSERT dbo.Outbox(Symbol,Seq,Payload) VALUES('ALT',{{seq}},'{{body}}');
                """);
        }
        List<Pending> items = await store.PendingPrefix("ALT", default);
        Assert.Equal(4, items.Count);
        Assert.True(await store.ApplyPrefix("ALT", items, default));
        Assert.False(await store.ApplyPrefix("ALT", items, default));
        foreach (var item in items) await store.Apply("ALT", item.Seq, item.Payload, default);
        Projection view = await store.Read("ALT", default);
        Assert.Equal(4, view.Frame.Seq);
        Assert.Equal(4, db.Count("Inbox"));
        Assert.Equal(0, await store.Unsent("ALT", default));
        Assert.Equal(Enumerable.Range(1, 4).Reverse().SelectMany(n => new[] { $"ALT:{n}:2", $"ALT:{n}:1" }),
            view.Trades.Select(t => t.TradeId));
    }

    [Fact]
    public async Task RecentFillsStayNewestFirstAcrossOverflowAndEmptyFrames()
    {
        using TestDatabase db = new();
        Guid id = Database.Migrate(db.Settings);
        ProjectionStore store = new(new LiveSettings(db.Settings, "", "", id.ToString("N")));
        List<Fill> expected = [];
        int seq = 0;
        foreach (int count in new[] { 105, 3, 0 })
        {
            seq++;
            Fill[] fills = Enumerable.Range(1, count).Select(i => new Fill($"ALT:{seq}:{i}", i, 1)).ToArray();
            string body = System.Text.Json.JsonSerializer.Serialize(new MarketFrame("ALT", seq, [], [], fills),
                System.Text.Json.JsonSerializerOptions.Web);
            db.Change($$"""
                INSERT dbo.Commands VALUES('ALT',{{seq}},'a','r{{seq}}','{}','{}','trace',1);
                INSERT dbo.Outbox(Symbol,Seq,Payload) VALUES('ALT',{{seq}},'{{body}}');
                """);
            await store.Apply("ALT", seq, body, default);
            expected.InsertRange(0, fills.Reverse());
            Assert.Equal(expected.Take(100), (await store.Read("ALT", default)).Trades);
        }
    }

    [Fact]
    public async Task ConfirmedFramesAndNotificationBoundariesSurviveRedelivery()
    {
        using TestDatabase db = new();
        Guid id = Database.Migrate(db.Settings);
        ProjectionStore store = new(new LiveSettings(db.Settings, "", "", id.ToString("N")));
        for (int seq = 1; seq <= 17; seq++)
        {
            string body = System.Text.Json.JsonSerializer.Serialize(new
            {
                symbol = "ALT", seq, bids = Array.Empty<Level>(), asks = Array.Empty<Level>(), trades = Array.Empty<Fill>()
            });
            db.Change($$"""
                INSERT dbo.Commands VALUES('ALT',{{seq}},'a','r{{seq}}','{}','{}','trace',1);
                INSERT dbo.Outbox(Symbol,Seq,Payload) VALUES('ALT',{{seq}},'{{body}}');
                """);
            await store.Apply("ALT", seq, body, default, confirmed: true);
            await store.Apply("ALT", seq, body, default, confirmed: true);
        }
        Assert.Equal(0, await store.Unsent("ALT", default));
        Assert.Equal(17, db.Count("Inbox"));
        var window = await store.Notifications("ALT", default, 10, 3);
        Assert.Equal(new long[] { 11, 12, 13 }, window.Select(x => x.Frame.Seq));
        var first = await store.Notifications("ALT", default);
        Assert.Equal(Enumerable.Range(1, 16).Select(x => (long)x), first.Select(x => x.Frame.Seq));
        await store.Notified("ALT", first[^1].Frame.Seq, default);
        Assert.Equal(17, Assert.Single(await store.Notifications("ALT", default)).Frame.Seq);
    }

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
        await Assert.ThrowsAsync<SqlException>(() => store.Apply("DEMO", 1, head.Payload, default, confirmed: true));
        Assert.NotNull(await store.Head("DEMO", default));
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
        Notification notice = Assert.Single(await store.Notifications("DEMO", default));
        Assert.Empty(notice.Updates);
        Assert.Equal(1, db.Count("Commands"));
    }
}
