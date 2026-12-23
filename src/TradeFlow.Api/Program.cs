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
                IPAddress address = builder.Configuration.GetValue("ContainerMode", false)
                    ? IPAddress.Any : IPAddress.Loopback;
                k.Listen(address, builder.Configuration.GetValue("Port", 5080));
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
            int batchSize = builder.Configuration.GetValue("BatchSize", 1);
            if (batchSize is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(batchSize));
            int capacity = builder.Configuration.GetValue("QueueCapacity", 1024);
            int interval = builder.Configuration.GetValue("SnapshotInterval", 1000);
            long budget = builder.Configuration.GetValue("MaxCommands", 100_000L);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(interval);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
            string settings = builder.Configuration.GetConnectionString("TradeFlow") ?? Database.Local;
            Guid liveId = Database.Migrate(settings);
            IConfiguration config = builder.Configuration;
            bool live = config.GetValue("Live:Enabled", true);
            builder.Services.AddSignalR();
            builder.Services.AddSingleton(new LiveSettings(settings,
                config["Live:Broker"] ?? "amqp://127.0.0.1:5679",
                live ? config["Live:Redis"] ?? "127.0.0.1:6398" : "",
                config["Live:Prefix"] ?? $"tradeflow-{liveId:N}", batchSize));
            builder.Services.AddSingleton<ProjectionStore>();
            builder.Services.AddSingleton<OrderHistory>();
            builder.Services.AddSingleton<DepthCache>();
            if (live) builder.Services.AddHostedService<MarketRelay>();
            string[] symbols = ["DEMO", "ALT"];
            foreach (string symbol in symbols)
                builder.Services.AddKeyedSingleton<Market>(symbol, (services, _) =>
                    new Market(symbol, capacity, new SqlJournal(settings, symbol, interval),
                        services.GetRequiredService<ILogger<Market>>(), symbol == "DEMO" ? demoGate : null, budget, batchSize));

            WebApplication app = builder.Build();
            foreach (string symbol in symbols) app.Services.GetRequiredKeyedService<Market>(symbol);
            string dashboard = Path.Combine(app.Environment.ContentRootPath, "wwwroot", "trading");
            if (Directory.Exists(dashboard))
            {
                var files = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(dashboard);
                app.Lifetime.ApplicationStopped.Register(files.Dispose);
                app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
                app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
            }
            app.UseStatusCodePages(async status =>
            {
                HttpContext ctx = status.HttpContext;
                await Endpoints.Error(ctx, ctx.Response.StatusCode, "HttpError").ExecuteAsync(ctx);
            });
            app.MapHub<MarketHub>("/hubs/market");
            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments("/hubs/orders"))
                {
                    string? owner = DemoIdentity.Resolve(context.Request.Headers.Authorization.ToString());
                    if (owner == null && context.Request.Query.TryGetValue("access_token", out var token))
                        owner = DemoIdentity.Resolve("Bearer " + token);
                    if (owner == null)
                    {
                        await Endpoints.Error(context, 401, "Unauthorized").ExecuteAsync(context);
                        return;
                    }
                    context.Items["actor"] = owner;
                }
                await next();
            });
            app.MapHub<OrdersHub>("/hubs/orders");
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
                string? actor = DemoIdentity.Resolve(ctx.Request.Headers.Authorization.ToString());
                if (actor == null) return Endpoints.Error(ctx, 401, "Unauthorized");
                ctx.Items["actor"] = actor;
                ctx.Response.Headers.CacheControl = "no-store";
                return await next(context);
            });
            orders.MapPost("", Endpoints.Place);
            orders.MapPost("/{id}/cancel", Endpoints.Cancel);
            orders.MapGet("/{id}", Endpoints.One);
            orders.MapGet("", Endpoints.List);
            app.MapGet("/health", () => symbols.All(s => app.Services.GetRequiredKeyedService<Market>(s).Available)
                ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503));
            group.MapGet("/ops", Endpoints.Operations);
            group.MapGet("/snapshot", Endpoints.PublicSnapshot);
            group.MapGet("/book", Endpoints.Book);
            group.MapGet("/trades", Endpoints.Trades);
            return app;
        }
    }
}
