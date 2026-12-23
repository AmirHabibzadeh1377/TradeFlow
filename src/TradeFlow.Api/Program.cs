using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradeFlow.Core;
using TradeFlow.Api;

await ApiHost.Create(args).RunAsync();

namespace TradeFlow.Api
{
    public static class ApiHost
    {
        public static WebApplication Create(string[] args, Func<Task>? demoGate = null)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Listen(IPAddress.Loopback, builder.Configuration.GetValue("Port", 5080));
                k.Limits.MaxRequestBodySize = 16384;
            });
            builder.Services.ConfigureHttpJsonOptions(options =>
            {
                JsonSerializerOptions json = options.SerializerOptions;
                json.NumberHandling = JsonNumberHandling.Strict;
                json.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
                json.AllowDuplicateProperties = false;
                json.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
            });
            int capacity = builder.Configuration.GetValue("QueueCapacity", 1024);
            int interval = builder.Configuration.GetValue("SnapshotInterval", 1000);
            long budget = builder.Configuration.GetValue("MaxCommands", 100_000L);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(interval);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
            string settings = builder.Configuration.GetConnectionString("TradeFlow") ?? Database.Local;
            Database.Migrate(settings);
            string[] symbols = ["DEMO", "ALT"];
            foreach (string symbol in symbols)
                builder.Services.AddKeyedSingleton<Market>(symbol, (services, _) =>
                    new Market(symbol, capacity, new SqlJournal(settings, symbol, interval),
                        services.GetRequiredService<ILogger<Market>>(), symbol == "DEMO" ? demoGate : null, budget));

            WebApplication app = builder.Build();
            foreach (string symbol in symbols) app.Services.GetRequiredKeyedService<Market>(symbol);
            app.UseStatusCodePages(async status =>
            {
                HttpContext ctx = status.HttpContext;
                await Endpoints.Error(ctx, ctx.Response.StatusCode, "HttpError").ExecuteAsync(ctx);
            });
            RouteGroupBuilder group = app.MapGroup("/api/v1/symbols/{symbol}");
            group.AddEndpointFilter(async (context, next) =>
            {
                HttpContext ctx = context.HttpContext;
                string symbol = (string)ctx.Request.RouteValues["symbol"]!;
                Market? market = ctx.RequestServices.GetKeyedService<Market>(symbol);
                if (market == null) return Endpoints.Error(ctx, 404, "UnknownSymbol");
                if (!market.Available) return Endpoints.Error(ctx, 503, "SymbolUnavailable");
                ctx.Items["market"] = market;
                return await next(context);
            });
            RouteGroupBuilder orders = group.MapGroup("/orders");
            orders.AddEndpointFilter(async (context, next) =>
            {
                HttpContext ctx = context.HttpContext;
                string? actor = ctx.Request.Headers.Authorization.ToString() switch
                {
                    "Bearer demo-a" => "a", "Bearer demo-b" => "b",
                    "Bearer demo-c" => "c", "Bearer demo-d" => "d", _ => null
                };
                if (actor == null) return Endpoints.Error(ctx, 401, "Unauthorized");
                ctx.Items["actor"] = actor;
                ctx.Response.Headers.CacheControl = "no-store";
                return await next(context);
            });
            orders.MapPost("", Endpoints.Place);
            orders.MapPost("/{id}/cancel", Endpoints.Cancel);
            orders.MapGet("/{id}", Endpoints.One);
            orders.MapGet("", Endpoints.List);
            group.MapGet("/book", Endpoints.Book);
            group.MapGet("/trades", Endpoints.Trades);
            return app;
        }
    }
}
