using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using StackExchange.Redis;


namespace TradeFlow.Api.Tests;

public sealed class LiveTests : IAsyncLifetime
{
    private readonly TestDatabase db = new();
    private readonly string prefix = "tf-test-" + Guid.NewGuid().ToString("N");
    private WebApplication app = null!;
    private HttpClient client = null!;
    private LiveSettings settings = null!;
    private Uri broker = null!;
    private ProjectionStore store = null!;
    private readonly List<HubConnection> hubs = [];

    public Task InitializeAsync() => Start();

    private async Task Start(bool offline = false)
    {
        List<string> args = ["--Port=0", "--Logging:LogLevel:Default=Error",
            "--ConnectionStrings:TradeFlow=" + db.Settings, "--Live:Prefix=" + prefix];
        if (offline) args.AddRange(["--Live:Broker=amqp://127.0.0.1:1", "--Live:Redis=127.0.0.1:1"]);
        app = ApiHost.Create([.. args]);
        await app.StartAsync();
        settings = app.Services.GetRequiredService<LiveSettings>();
        if (!offline) broker = new Uri(settings.Broker);
        store = app.Services.GetRequiredService<ProjectionStore>();
        client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri(app.Urls.Single() + "/api/v1/symbols/DEMO/")
        };
    }

    private async Task Stop()
    {
        foreach (HubConnection hub in hubs) await hub.DisposeAsync();
        hubs.Clear();
        client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
    }

    public async Task DisposeAsync()
    {
        await Stop();
        db.Dispose();
        ConnectionFactory factory = new() { Uri = broker };
        await using IConnection conn = await factory.CreateConnectionAsync();
        await using IChannel channel = await conn.CreateChannelAsync();
        foreach (string symbol in new[] { "DEMO", "ALT" })
            await channel.QueueDeleteAsync(settings.Queue(symbol), false, false);
    }

    private async Task<HubConnection> Subscribe(string path, string method, ConcurrentQueue<JsonElement> messages,
        string? owner = null)
    {
        HubConnection hub = new HubConnectionBuilder().WithUrl(app.Urls.Single() + path, options =>
        {
            if (owner != null) options.AccessTokenProvider = () => Task.FromResult<string?>("demo-" + owner);
        }).Build();
        hubs.Add(hub);
        hub.On<JsonElement>(method, messages.Enqueue);
        await hub.StartAsync();
        if (owner == null) await hub.InvokeAsync("Join", "DEMO");
        return hub;
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(25));
        while (!await condition()) await Task.Delay(100, timeout.Token);
    }

    private async Task Place(string id, string actor = "a", int price = 100, int qty = 5, bool reject = false)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "orders");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "demo-" + actor);
        request.Headers.Add("Idempotency-Key", id);
        request.Content = JsonContent.Create(new { orderId = id, side = actor == "a" ? "Sell" : "Buy",
            kind = "Limit", tif = "GTC", quantity = qty, priceTicks = price });
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.Equal(reject ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task SignalRDeliversPublicDepthAndIsolatesPersonalUpdates()
    {
        ConcurrentQueue<JsonElement> frames = new(), a = new(), b = new();
        await Subscribe("/hubs/market", "MarketFrame", frames);
        await Subscribe("/hubs/orders", "OrderUpdated", a, "a");
        await Subscribe("/hubs/orders", "OrderUpdated", b, "b");
        using HttpResponseMessage unauthorized = await client.PostAsync("/hubs/orders/negotiate?negotiateVersion=1", null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        await Place("privateSell");
        await Place("privateBuy", "b", qty: 3);
        await Place("invalid", qty: 0, reject: true);
        await Until(() => Task.FromResult(frames.Count >= 3 && a.Count >= 2 && b.Count >= 1));
        Assert.Equal(new long[] { 1, 2, 3 }, frames.Select(f => f.GetProperty("seq").GetInt64()));
        Assert.All(frames, f =>
        {
            Assert.Equal(5, f.EnumerateObject().Count());
            Assert.DoesNotContain("private", f.GetRawText());
            Assert.Equal("DEMO", f.GetProperty("symbol").GetString());
        });
        Assert.Equal(2, frames.Last().GetProperty("asks")[0].GetProperty("quantity").GetInt32());
        Assert.Empty(frames.Last().GetProperty("trades").EnumerateArray());
        Assert.Equal("DEMO:2:1", frames.ElementAt(1).GetProperty("trades")[0].GetProperty("tradeId").GetString());
        Assert.All(a, update => Assert.Equal("privateSell", update.GetProperty("order").GetProperty("orderId").GetString()));
        Assert.Equal("privateBuy", Assert.Single(b).GetProperty("order").GetProperty("orderId").GetString());
        Assert.Equal(3, db.Count("Inbox"));
        Assert.Equal("3", db.Scalar("SELECT CAST(COUNT(*) AS varchar) FROM dbo.Outbox WHERE Sent=1"));
    }

    [Fact]
    public async Task MissingCacheRepairsFromProjectionAndTenLevelsAreBounded()
    {
        for (int i = 0; i < 12; i++) await Place("S" + i, price: 100 + i);
        await Place("buy", "b", 111, 6);
        await Until(async () => (await store.Read("DEMO", default)).Frame.Seq == 13);
        Projection projection = await store.Read("DEMO", default);
        Assert.Equal(10, projection.Frame.Asks.Length);
        Assert.Equal(new[] { "DEMO:13:2", "DEMO:13:1" }, projection.Trades.Select(t => t.TradeId));
        using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync(settings.Redis);
        IDatabase cache = redis.GetDatabase();
        string key = settings.Key("DEMO", 13);
        await Until(async () => await cache.KeyExistsAsync(key));
        Assert.True(await cache.KeyDeleteAsync(key));
        JsonElement book = await client.GetFromJsonAsync<JsonElement>("book");
        Assert.True(await cache.KeyExistsAsync(key));
        Assert.Equal(10, book.GetProperty("asks").GetArrayLength());
        Assert.Equal(4, book.GetProperty("asks")[0].GetProperty("quantity").GetInt32());
        await cache.StringSetAsync(key, """{"Symbol":"DEMO","Seq":13,"Bids":[],"Asks":[null]}""");
        book = await client.GetFromJsonAsync<JsonElement>("book");
        Assert.Equal(10, book.GetProperty("asks").GetArrayLength());
        Assert.Equal(11, (await client.GetFromJsonAsync<JsonElement>("book?depth=50")).GetProperty("asks").GetArrayLength());
        Assert.Equal(13, (await client.GetFromJsonAsync<JsonElement>("snapshot")).GetProperty("seq").GetInt64());
    }

    [Fact]
    public async Task OfflineWritesAndOutOfOrderRedeliveryConverge()
    {
        await Stop();
        await Start(offline: true);
        await Place("one");
        await Place("two", "b", qty: 2);
        await Place("three", price: 101);
        Assert.Equal(0, db.Count("Inbox"));
        Assert.Equal(3, (await client.GetFromJsonAsync<JsonElement>("book")).GetProperty("asOfSeq").GetInt64());
        string body = db.Scalar("SELECT Payload FROM dbo.Outbox WHERE Seq=3");
        await Stop();
        ConnectionFactory factory = new() { Uri = broker };
        await using IConnection conn = await factory.CreateConnectionAsync();
        await using IChannel channel = await conn.CreateChannelAsync(new CreateChannelOptions(true, true));
        string queue = settings.Queue("DEMO");
        await channel.QueueDeclareAsync(queue, true, false, false);
        for (int i = 0; i < 2; i++)
            await channel.BasicPublishAsync("", queue, true, new BasicProperties { Persistent = true }, Encoding.UTF8.GetBytes(body));
        await Start();
        await Until(async () => db.Count("Inbox") == 3 && await channel.MessageCountAsync(queue) == 0 &&
            db.Scalar("SELECT CAST(SUM(CONVERT(int,Sent)) AS varchar) FROM dbo.Outbox") == "3");
        Projection view = await store.Read("DEMO", default);
        Assert.Equal(3, view.Frame.Seq);
        Assert.Single(view.Trades);
        Assert.Equal(3, view.Frame.Asks[0].Quantity);
        await Place("two", "b", qty: 2);
        Assert.Equal(3, db.Count("Commands"));
        Assert.Equal(1, db.Count("Executions"));
        Assert.Equal(3, db.Count("Inbox"));
    }
}
