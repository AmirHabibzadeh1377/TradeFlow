using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace TradeFlow.Api.Tests;

public sealed class HttpTests : IAsyncLifetime
{
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication app = null!;
    private HttpClient client = null!;
    private bool pause;
    private readonly TestDatabase database = new();

    public async Task InitializeAsync()
    {
        app = ApiHost.Create(["--Live:Enabled=false", "--ConnectionStrings:TradeFlow=" + database.Settings, "--Port=0", "--Logging:LogLevel:Default=Warning"], () =>
        {
            entered.TrySetResult();
            return pause ? release.Task : Task.CompletedTask;
        });
        await app.StartAsync();
        client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri(app.Urls.Single() + "/api/v1/symbols/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public async Task DisposeAsync()
    {
        release.TrySetResult();
        client.Dispose();
        await app.DisposeAsync();
        database.Dispose();
    }

    [Fact]
    public async Task OperatorCanOnlyObserveAggregateMetrics()
    {
        await Send("DEMO/ops", 401, "a");
        await Send("DEMO/orders", 401, "operator", "x", Ask);
        await Send("DEMO/orders", 200, "a", "s", Ask);
        string data = await Send("DEMO/ops", 200, "operator");
        Assert.Equal(1, Read(data).GetProperty("unsent").GetInt64());
        Assert.Equal(0, Read(data).GetProperty("waiting").GetInt32());
        JsonElement phases = Read(data).GetProperty("timings");
        Assert.Equal(1, phases.GetProperty("commits").GetInt64());
        Assert.Equal(0d, phases.GetProperty("lookupMs").GetDouble());
        await Send("DEMO/orders", 200, "a", "s", Ask);
        JsonElement replay = Read(await Send("DEMO/ops", 200, "operator")).GetProperty("timings");
        Assert.Equal(1, replay.GetProperty("commits").GetInt64());
        Assert.True(replay.GetProperty("lookupMs").GetDouble() > 0);
        Assert.DoesNotContain("owner", data);
    }

    private const string Ask = """{"orderId":"S","side":"Sell","kind":"Limit","tif":"GTC","quantity":5,"priceTicks":100}""";
    private const string Buy = """{"orderId":"B","side":"Buy","kind":"Market","tif":"IOC","quantity":3}""";

    private async Task<string> Send(string path, int status = 200, string? actor = null, string? key = null,
        string? body = null, CancellationToken token = default)
    {
        using HttpRequestMessage request = new(body == null && key == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (actor != null) request.Headers.Authorization = new("Bearer", "demo-" + actor);
        if (key != null) request.Headers.Add("Idempotency-Key", key);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.SendAsync(request, token);
        string text = await response.Content.ReadAsStringAsync(token);
        Assert.True(status == (int)response.StatusCode, $"{path}: expected {status}, got {response.StatusCode}: {text}");
        if (status >= 400)
        {
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("\"traceId\"", text);
            Assert.Contains("\"code\"", text);
        }
        if (status == 503) Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
        return text;
    }

    private static JsonElement Read(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    [Fact]
    public async Task HundredRetriesOneFill()
    {
        await Send("DEMO/orders", 200, "a", "s", Ask);
        string[] results = await Task.WhenAll(Enumerable.Range(0, 100)
            .Select(_ => Send("DEMO/orders", 200, "b", "buy", Buy)));
        Assert.Single(results.Distinct());
        Assert.DoesNotContain("maker", results[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("owner", results[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, Read(await Send("DEMO/trades")).GetArrayLength());
        JsonElement book = Read(await Send("DEMO/book"));
        Assert.Equal(2, book.GetProperty("asOfSeq").GetInt64());
        Assert.Equal(2, book.GetProperty("asks")[0].GetProperty("quantity").GetInt64());
        Assert.Contains("InvalidFormat", await Send("DEMO/orders/bad!", 400, "a"));
        Assert.Contains("InvalidFormat", await Send("DEMO/orders/bad!/cancel", 400, "a", "bad"));
        string maker = await Send("DEMO/orders/S", 200, "a");
        Assert.Contains("PartiallyFilled", maker);
        Assert.Contains("DEMO:2:1", maker);
        Assert.DoesNotContain("orderId", await Send("DEMO/trades"));
    }

    [Fact]
    public async Task OwnershipAndReplay()
    {
        await Send("DEMO/orders", 401);
        await Send("DEMO/orders", 401, "invalid", "s", Ask);
        string original = await Send("DEMO/orders", 200, "a", "s", Ask);
        await Send("DEMO/orders/S", 404, "b");
        Assert.Equal("[]", await Send("DEMO/orders", 200, "b"));
        string denied = await Send("DEMO/orders/S/cancel", 404, "b", "c");
        Assert.Equal(denied, await Send("DEMO/orders/S/cancel", 404, "b", "c"));
        await Send("DEMO/orders/S/cancel", 409, "a", "s");
        await Send("DEMO/orders/S/cancel", 200, "a", "c");
        await Send("DEMO/orders/S/cancel", 409, "a", "again");
        Assert.Equal(original, await Send("DEMO/orders", 200, "a", "s", Ask));
        Assert.Contains("Cancelled", await Send("DEMO/orders/S", 200, "a"));
    }

    [Fact]
    public async Task ValidationAndPaging()
    {
        await Send("DEMO/orders", 400, "a", body: Ask);
        foreach (string invalid in new[] { Ask.Replace("5", "1.5"), Ask.Replace("Sell", "0"),
            Ask.Replace("100", "3.2"), Ask.Replace("{", "{\"ownerId\":\"b\","), "{}" })
            await Send("DEMO/orders", 400, "a", "x", invalid);
        await Send("OTHER/book", 404);
        await Send("DEMO/book?depth=51", 400);
        await Send("DEMO/trades?limit=0", 400);
        await Send("DEMO/orders?limit=101", 400, "a");
        string rejection = await Send("DEMO/orders", 422, "a", "bad", Ask.Replace("5", "0"));
        Assert.Equal(1, Read(rejection).GetProperty("commandSeq").GetInt64());
        await Send("DEMO/orders", 200, "a", "x", Ask);
        await Send("DEMO/orders", 200, "a", "y", Ask.Replace("\"S\"", "\"Y\""));
        Assert.Equal(10, Read(await Send("DEMO/book?depth=1")).GetProperty("asks")[0].GetProperty("quantity").GetInt64());
        Assert.Contains("\"Y\"", await Send("DEMO/orders?limit=1", 200, "a"));
        Assert.DoesNotContain("\"Y\"", await Send("DEMO/orders?beforeSeq=3", 200, "a"));
    }

    [Fact]
    public async Task DisconnectAfterAdmission()
    {
        pause = true;
        using CancellationTokenSource cancel = new();
        Task<string> pending = Send("DEMO/orders", 200, "a", "x", Ask, cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, Read(await Send("DEMO/book")).GetProperty("asOfSeq").GetInt64());
        release.TrySetResult();
        Assert.Contains("\"commandSeq\":1", await Send("DEMO/orders", 200, "a", "x", Ask));
        Assert.Equal(1, Read(await Send("DEMO/book")).GetProperty("asOfSeq").GetInt64());
    }

    [Fact]
    public async Task SaturatedDemoDoesNotBlockAlt()
    {
        pause = true;
        Task<string> first = Send("DEMO/orders", 200, "a", "x", Ask);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Market market = app.Services.GetRequiredKeyedService<Market>("DEMO");
        var command = new Core.CancelOrder("DEMO", "a", "c", "S");
        for (int i = 0; i < 1024; i++) Assert.NotNull(market.Submit(command, "test"));
        Assert.Equal(1024, market.Waiting);
        await Send("DEMO/orders", 503, "b", "y", Buy);
        await Send("ALT/orders", 200, "b", "y", Buy);
        release.TrySetResult();
        await first;
    }

    [Fact]
    public async Task SweepAndReversePublicOrder()
    {
        foreach ((string actor, string id, int quantity, int price) in new[]
        {
            ("a", "S1", 5, 100), ("b", "S2", 4, 100), ("c", "S3", 6, 101)
        })
        {
            string body = JsonSerializer.Serialize(new { orderId = id, side = "Sell", kind = "Limit",
                tif = "GTC", quantity, priceTicks = price });
            await Send("DEMO/orders", 200, actor, id, body);
        }
        string buy = """{"orderId":"B1","side":"Buy","kind":"Limit","tif":"GTC","quantity":12,"priceTicks":102}""";
        string receipt = await Send("DEMO/orders", 200, "d", "r4", buy);
        Assert.Equal(100.25m, Read(receipt).GetProperty("order").GetProperty("averagePriceTicks").GetDecimal());
        Assert.DoesNotContain("S1", receipt);
        Assert.Equal(receipt, await Send("DEMO/orders", 200, "d", "r4", buy));
        Assert.Equal(new[] { "DEMO:4:3", "DEMO:4:2", "DEMO:4:1" },
            Read(await Send("DEMO/trades")).EnumerateArray().Select(t => t.GetProperty("tradeId").GetString()));
        Assert.Equal(3, Read(await Send("DEMO/book")).GetProperty("asks")[0].GetProperty("quantity").GetInt64());
    }

    [Fact]
    public async Task RestartReturnsOriginalHttpReceiptsWithoutPublishingAgain()
    {
        string ask = await Send("DEMO/orders", 200, "a", "s", Ask);
        string fill = await Send("DEMO/orders", 200, "b", "b", Buy);
        string rejection = await Send("DEMO/orders/S/cancel", 404, "b", "no");
        string cancel = await Send("DEMO/orders/S/cancel", 200, "a", "c");
        string book = await Send("DEMO/book");
        string trades = await Send("DEMO/trades");
        client.Dispose();
        await app.DisposeAsync();
        await InitializeAsync();
        Assert.Equal(ask, await Send("DEMO/orders", 200, "a", "s", Ask));
        Assert.Equal(fill, await Send("DEMO/orders", 200, "b", "b", Buy));
        Assert.Equal(rejection, await Send("DEMO/orders/S/cancel", 404, "b", "no"));
        Assert.Equal(cancel, await Send("DEMO/orders/S/cancel", 200, "a", "c"));
        Assert.Equal(book, await Send("DEMO/book"));
        Assert.Equal(trades, await Send("DEMO/trades"));
        Assert.Equal(4, database.Count("Outbox"));
        Assert.Equal(1, database.Count("Executions"));
    }

}
