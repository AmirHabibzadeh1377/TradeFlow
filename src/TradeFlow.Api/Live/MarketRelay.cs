using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.SqlClient;
using RabbitMQ.Client;

namespace TradeFlow.Api;

internal sealed class MarketRelay(LiveSettings settings, ProjectionStore store, DepthCache cache,
    IServiceProvider services, IHubContext<MarketHub> markets, IHubContext<OrdersHub> orders,
    ILogger<MarketRelay> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken token) =>
        Task.WhenAll(new[] { "DEMO", "ALT" }.SelectMany(symbol => new[]
        {
            Retry(symbol, ct => Pump(symbol, ct), token),
            Retry(symbol, ct => Broadcast(symbol, ct), token)
        }));

    private async Task Retry(string symbol, Func<CancellationToken, Task> work, CancellationToken token)
    {
        Market market = services.GetRequiredKeyedService<Market>(symbol);
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (market.Available) await work(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                log.LogWarning(error, "Live delivery paused for {Symbol}. Retrying", symbol);
            }
            await Task.Delay(1000, token);
        }
    }

    private async Task Pump(string symbol, CancellationToken token)
    {
        ConnectionFactory factory = new()
        {
            Uri = new Uri(settings.Broker), AutomaticRecoveryEnabled = false,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(3)
        };
        await using IConnection connection = await factory.CreateConnectionAsync(token);
        await using IChannel channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), token);
        string queue = settings.Queue(symbol);
        await channel.QueueDeclareAsync(queue, true, false, false, cancellationToken: token);
        Market market = services.GetRequiredKeyedService<Market>(symbol);
        while (market.Available && !token.IsCancellationRequested)
        {
            List<Pending> prefix = await store.PendingPrefix(symbol, token);
            Pending? head = prefix.FirstOrDefault();
            string? outbound = prefix.Count > 1 ? "[" + string.Join(",", prefix.Select(p => p.Payload)) + "]" : head?.Payload;
            if (head != null)
            {
                BasicProperties properties = new()
                {
                    Persistent = true, ContentType = "application/json", MessageId = $"{symbol}:{head.Seq}"
                };
                try
                {
                    // Confirm tracking makes this await complete only after broker acknowledgement.
                    await channel.BasicPublishAsync("", queue, true, properties, Encoding.UTF8.GetBytes(outbound!), token);
                }
                catch when (!token.IsCancellationRequested)
                {
                    await store.Mark(symbol, head.Seq, false, token);
                    throw;
                }
            }

            BasicGetResult? delivery = await channel.BasicGetAsync(queue, false, token);
            // Only combine a broker-confirmed publication with its own delivery.
            // A crash before this commit can cause redelivery, which Inbox deduplicates.
            string body = delivery == null ? "" : Encoding.UTF8.GetString(delivery.Body.Span);
            bool confirmed = head != null && delivery != null && body == outbound;
            if (!confirmed)
                foreach (Pending item in prefix) await store.Mark(symbol, item.Seq, true, token);
            if (delivery != null)
            {
                try
                {
                    if (!(confirmed && prefix.Count > 1 && await store.ApplyPrefix(symbol, prefix, token)))
                    {
                        using JsonDocument document = JsonDocument.Parse(body);
                        JsonElement root = document.RootElement;
                        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() is < 1 or > 32)
                            throw new InvalidDataException("Invalid frame count");
                        IEnumerable<JsonElement> items = root.ValueKind == JsonValueKind.Array
                            ? root.EnumerateArray() : [root];
                        foreach (JsonElement item in items)
                        {
                            MarketFrame? frame = item.Deserialize<MarketFrame>(JsonSerializerOptions.Web);
                            if (frame?.Symbol != symbol) throw new InvalidDataException("Foreign market frame");
                            await store.Apply(symbol, frame.Seq, item.GetRawText(), token, confirmed);
                        }
                    }
                    await channel.BasicAckAsync(delivery.DeliveryTag, false, token);
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or SqlException { Number: 51101 })
                {
                    log.LogError(ex, "Rejected unknown delivery for {Symbol}", symbol);
                    await channel.BasicRejectAsync(delivery.DeliveryTag, false, token);
                }
                // Other failures close the channel, so RabbitMQ requeues the unacknowledged message.
            }
            if (head == null && delivery == null && !await store.RepairTail(symbol, token))
                await Task.Delay(200, token);
        }
    }

    private async Task Broadcast(string symbol, CancellationToken token)
    {
        Market market = services.GetRequiredKeyedService<Market>(symbol);
        // Keep a pending prefix locally until it fills or the next idle poll.
        // On restart the cursor resets, so uncheckpointed sends may repeat but cannot be lost.
        long sentThrough = 0;
        int pending = 0;
        while (market.Available && !token.IsCancellationRequested)
        {
            List<Notification> batch = await store.Notifications(symbol, token, sentThrough, 16 - pending);
            if (batch.Count == 0)
            {
                if (pending > 0)
                {
                    await store.Notified(symbol, sentThrough, token);
                    pending = 0;
                }
                await Task.Delay(100, token);
                continue;
            }
            foreach (Notification delivery in batch)
            {
                MarketFrame frame = delivery.Frame;
                await markets.Clients.Group(symbol).SendAsync("MarketFrame", frame, token);
                foreach (PersonalUpdate item in delivery.Updates)
                    await orders.Clients.Group(item.OwnerId).SendAsync("OrderUpdated",
                        new { symbol, frame.Seq, item.Order }, token);
                await cache.Put(frame);
            }
            sentThrough = batch[^1].Frame.Seq;
            pending += batch.Count;
            if (pending == 16)
            {
                await store.Notified(symbol, sentThrough, token);
                pending = 0;
            }
            else await Task.Delay(50, token);
        }
    }
}
