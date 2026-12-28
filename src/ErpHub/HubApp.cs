using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ErpHub;

public static class HubApp
{
    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 256 * 1024);
        builder.Services.AddOptions<HubOptions>().BindConfiguration("Hub")
            .Validate<ILogger<HubOptions>>((o, log) =>
            {
                var problem = o.FindProblem();
                if (problem is not null) log.LogCritical("{Problem}", problem);
                return problem is null;
            }, "The Hub settings are not valid. The reason is in the log.")
            .ValidateOnStart();
        builder.Services.AddSingleton(s => NpgsqlDataSource.Create(s.GetRequiredService<IOptions<HubOptions>>().Value.Postgres));
        builder.Services.AddSingleton<OrderStore>();
        builder.Services.AddSingleton<Broker>();
        builder.Services.AddSingleton(s =>
        {
            var options = s.GetRequiredService<IOptions<HubOptions>>().Value;
            return new ErpClient(new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                BaseAddress = new Uri(options.ErpUrl),
                Timeout = options.ErpTimeout,
            });
        });
        builder.Services.AddHostedService<SchemaSetup>();
        builder.Services.AddHostedService<OutboxPublisher>();
        builder.Services.AddHostedService<DeliveryWorker>();
        builder.Services.AddHostedService<DeadLetterWorker>();

        var app = builder.Build();
        app.MapGet("/health", () => Results.Ok());
        app.MapPost("/webhooks/{store}/orders", ReceiveAsync);

        var orders = app.MapGroup("/orders").AddEndpointFilter(RequireApiKeyAsync);
        orders.MapGet("", async (OrderStore db, CancellationToken ct, string status = "dead") =>
            await db.ListAsync(status, 100, ct));
        orders.MapGet("{id:guid}", async (Guid id, OrderStore db, CancellationToken ct) =>
            await db.GetAsync(id, ct) is { } order ? Results.Ok(order) : Results.NotFound());
        orders.MapPost("{id:guid}/replay", async (Guid id, OrderStore db, CancellationToken ct) =>
            await db.ReplayAsync(id, ct) switch
            {
                Replay.Queued => Results.Accepted($"/orders/{id}"),
                Replay.NotFound => Results.NotFound(),
                _ => Problem(409, "Only a dead order can be replayed."),
            });
        return app;
    }

    private static async Task<IResult> ReceiveAsync(string store, HttpRequest request, OrderStore orders, IOptions<HubOptions> options, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, ct);
        var body = buffer.ToArray();

        // An unknown store gets the same answer as a bad signature, so names cannot be guessed.
        if (!options.Value.Stores.TryGetValue(store, out var secret) ||
            !WebhookSignature.IsValid(secret, request.Headers["X-Timestamp"], request.Headers["X-Signature"], body, DateTimeOffset.UtcNow))
            return Problem(401, "The signature is not valid.");

        OrderRequest? order;
        try { order = JsonSerializer.Deserialize<OrderRequest>(body, OrderRequest.Json); }
        catch (JsonException e) { return Problem(400, $"The order could not be read at {e.Path ?? "$"}."); }
        if (order is null) return Problem(400, "The order is empty.");
        if (order.FindProblem() is { } problem) return Problem(400, problem);

        var (result, id) = await orders.ReceiveAsync(store, order, ct);
        return result switch
        {
            Received.New => Results.Accepted($"/orders/{id}", new { id }),
            Received.Repeated => Results.Ok(new { id }),
            _ => Problem(409, "This order id was already used with different content."),
        };
    }

    private static async ValueTask<object?> RequireApiKeyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var expected = context.HttpContext.RequestServices.GetRequiredService<IOptions<HubOptions>>().Value.ApiKey;
        var given = context.HttpContext.Request.Headers["X-Api-Key"].ToString();
        // Hashing first gives both sides the same length, which the constant-time comparison needs.
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)))
            ? await next(context)
            : Problem(401, "X-Api-Key is missing or wrong.");
    }

    private static IResult Problem(int status, string detail) => Results.Problem(detail, statusCode: status);
}
