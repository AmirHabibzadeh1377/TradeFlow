using System.Text.Json;
using System.Text.Json.Serialization;

namespace TradeFlow.Core.Tests;

public class FixtureTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private static readonly JsonElement[] Cases = JsonSerializer.Deserialize<JsonElement[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "matching.json")))!;

    public static IEnumerable<object[]> Names => Cases.Select(c => new object[] { c.GetProperty("name").GetString()! });

    [Theory, MemberData(nameof(Names))]
    public void Scenario(string name)
    {
        JsonElement scenario = Cases.Single(c => c.GetProperty("name").GetString() == name);
        TradeEngine engine = new();
        TradeEngine second = new();
        List<object[]> trades = [];
        Dictionary<(string, string), Side> sides = [];
        foreach (JsonElement step in scenario.GetProperty("steps").EnumerateArray())
        {
            JsonElement input = step.GetProperty("command");
            Command command = input.GetProperty("op").GetString() switch
            {
                "Place" => input.Deserialize<PlaceOrder>(Json)!,
                "Cancel" => input.Deserialize<CancelOrder>(Json)!,
                _ => throw new JsonException()
            };
            Outcome outcome = engine.Execute(command);
            Assert.Equal(JsonSerializer.Serialize(outcome), JsonSerializer.Serialize(second.Execute(command)));
            Receipt r = outcome.Receipt;
            OrderSnapshot? o = r.Order;
            JsonElement expected = step.GetProperty("expected");
            JsonElement actual = JsonSerializer.SerializeToElement(new
            {
                r.ResultCode, r.CommandSeq, o?.Status, o?.FilledQty, o?.LeavesQty, o?.CancelledQty, o?.ExpiredQty
            }, Json);
            Assert.Equal(expected.TryGetProperty("replayed", out JsonElement replay) && replay.GetBoolean(), outcome.Replayed);
            foreach (JsonProperty field in expected.EnumerateObject())
                if (field.Name != "replayed")
                    Assert.True(JsonElement.DeepEquals(field.Value, actual.GetProperty(field.Name)), $"{command}: {expected} vs {actual}");

            if (r.ResultCode != ResultCode.Accepted) Assert.Null(o);
            else if (!outcome.Replayed && command is PlaceOrder p) sides.Add((p.Symbol, p.OrderId), p.Side);
            if (outcome.Replayed) Assert.Empty(outcome.NewEvents);
            foreach (BookEvent e in outcome.NewEvents)
                if (e.Trade is Execution t)
                    trades.Add([t.Symbol, t.CommandSeq, t.FillIndex, t.MakerOrderId, t.TakerOrderId, t.PriceTicks, t.Quantity]);
            engine.VerifyInvariants();
        }
        Assert.True(JsonElement.DeepEquals(scenario.GetProperty("newTrades"), JsonSerializer.SerializeToElement(trades)));
        List<string> open = [];
        foreach (OrderSnapshot o in engine.OpenOrders)
        {
            PlaceOrder p = o.Source;
            Assert.Equal(sides[(p.Symbol, p.OrderId)], p.Side);
            open.Add(JsonSerializer.Serialize(new object?[] { p.Symbol, p.OrderId, p.PriceTicks, o.LeavesQty }));
        }
        Assert.Equal(scenario.GetProperty("openOrders").EnumerateArray().Select(x => JsonSerializer.Serialize(x)).Order(), open.Order());
    }
}
