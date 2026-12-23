using System.Text.Json;
using StackExchange.Redis;

namespace TradeFlow.Api;

internal sealed record Depth(string Symbol, long Seq, Level[] Bids, Level[] Asks);

internal sealed class DepthCache(LiveSettings settings, ILogger<DepthCache> log) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1);
    private ConnectionMultiplexer? connection;

    private async Task<IDatabase?> Open()
    {
        if (settings.Redis.Length == 0) return null;
        if (connection == null)
        {
            await gate.WaitAsync();
            try
            {
                if (connection == null)
                {
                    ConfigurationOptions options = ConfigurationOptions.Parse(settings.Redis);
                    options.AbortOnConnectFail = false;
                    options.ConnectTimeout = 500;
                    options.ConnectRetry = 1;
                    options.AsyncTimeout = 500;
                    options.BacklogPolicy = BacklogPolicy.FailFast;
                    connection = await ConnectionMultiplexer.ConnectAsync(options);
                }
            }
            finally { gate.Release(); }
        }
        return connection.IsConnected ? connection.GetDatabase() : null;
    }

    private static bool Valid(Level[]? levels, bool bids)
    {
        if (levels == null || levels.Length > 10) return false;
        for (int i = 0; i < levels.Length; i++)
        {
            if (levels[i] is not { PriceTicks: > 0, Quantity: > 0 }) return false;
            if (i == 0) continue;
            int order = levels[i].PriceTicks.CompareTo(levels[i - 1].PriceTicks);
            if (order != (bids ? -1 : 1)) return false;
        }
        return true;
    }

    public async Task<Depth?> Get(string symbol, long seq)
    {
        try
        {
            if (await Open() is not IDatabase db) return null;
            RedisValue data = await db.StringGetAsync(settings.Key(symbol, seq));
            if (data.IsNull) return null;
            Depth? depth = JsonSerializer.Deserialize<Depth>(data.ToString());
            if (depth?.Symbol == symbol && depth.Seq == seq && Valid(depth.Bids, true) && Valid(depth.Asks, false)
                && (depth.Bids.Length == 0 || depth.Asks.Length == 0 || depth.Bids[0].PriceTicks < depth.Asks[0].PriceTicks))
                return depth;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or JsonException)
        {
            log.LogDebug(ex, "Cache miss for {Symbol}", symbol);
        }
        return null;
    }

    public async Task<Depth> Put(MarketFrame frame)
    {
        Depth depth = new(frame.Symbol, frame.Seq, frame.Bids, frame.Asks);
        try
        {
            if (await Open() is IDatabase db)
                await db.StringSetAsync(settings.Key(frame.Symbol, frame.Seq),
                    JsonSerializer.Serialize(depth), TimeSpan.FromMinutes(2));
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            log.LogDebug(ex, "Skipped depth cache update for {Symbol}", frame.Symbol);
        }
        return depth;
    }

    public async ValueTask DisposeAsync()
    {
        if (connection != null) await connection.DisposeAsync();
        gate.Dispose();
    }
}
