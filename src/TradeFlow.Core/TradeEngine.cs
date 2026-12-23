namespace TradeFlow.Core;

/// <summary>Single-writer simulation. Serialize calls including reads.</summary>
public sealed class TradeEngine
{
    private readonly Dictionary<string, OrderBook> books = new() { ["DEMO"] = new(), ["ALT"] = new() };
    private readonly Dictionary<(string, string, string), (Command Command, Receipt Receipt)> requests = [];

    public IEnumerable<OrderSnapshot> OpenOrders => books.Values.SelectMany(book => book.OpenOrders).ToArray();

    public OrderSnapshot? FindOrder(string symbol, string id) => books.GetValueOrDefault(symbol)?.Find(id);

    public bool HasRequest(Command command) =>
        requests.ContainsKey((command.Symbol, command.OwnerId, command.RequestId));

    public Outcome Execute(Command command)
    {
        if (command is not (PlaceOrder or CancelOrder) || !Valid(command.Symbol) ||
            !Valid(command.OwnerId) || !Valid(command.RequestId) || !Valid(command.OrderId) ||
            command is PlaceOrder p && (!Enum.IsDefined(p.Kind) || !Enum.IsDefined(p.Side) || !Enum.IsDefined(p.Tif)))
            return Error(ResultCode.InvalidFormat);
        if (!books.TryGetValue(command.Symbol, out OrderBook? book))
            return Error(ResultCode.UnknownSymbol);

        var key = (command.Symbol, command.OwnerId, command.RequestId);
        if (requests.TryGetValue(key, out var saved))
            return saved.Command == command ? new(saved.Receipt, true) : Error(ResultCode.IdempotencyConflict);

        Receipt receipt = book.Apply(command);
        requests.Add(key, (command, receipt));
#if DEBUG
        book.Verify();
#endif
        return new(receipt);
    }

    private static bool Valid(string value) => value is { Length: >= 1 and <= 64 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static Outcome Error(ResultCode code) => new(new(code, null, null, [], []));

    public void VerifyInvariants()
    {
        foreach (OrderBook book in books.Values) book.Verify();
    }
}
