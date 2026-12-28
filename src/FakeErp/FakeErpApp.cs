using System.Text.RegularExpressions;

namespace FakeErp;

public sealed record Order(int DocEntry, string CardCode, string NumAtCard, DateOnly DocDueDate, IReadOnlyList<Line> DocumentLines);
public sealed record NewOrder(string CardCode, string NumAtCard, DateOnly DocDueDate, IReadOnlyList<Line> DocumentLines);
public sealed record Line(string ItemCode, decimal Quantity, decimal UnitPrice);

/// <summary>Mode: down, slow, reject or lose-reply. Times: how many requests it affects.</summary>
public sealed record Fault(string Mode, int Times);

/// <summary>
/// The two order calls of the SAP Business One Service Layer that the hub uses, kept in memory, plus faults on demand.
/// Like SAP, it accepts two orders with the same customer reference. Avoiding that is the hub's job.
/// </summary>
public static partial class FakeErpApp
{
    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = null);
        var app = builder.Build();

        var gate = new Lock();
        var orders = new List<Order>();
        var fault = new Fault("none", 0);

        bool Fails(string mode)
        {
            lock (gate)
            {
                if (fault.Mode != mode || fault.Times == 0) return false;
                fault = fault with { Times = fault.Times - 1 };
                return true;
            }
        }

        app.MapPost("/faults", (Fault next) =>
        {
            if (next.Mode is not ("none" or "down" or "slow" or "reject" or "lose-reply")) return Results.BadRequest();
            lock (gate) fault = next;
            return Results.NoContent();
        });

        app.MapGet("/b1s/v2/Orders", (HttpRequest request) =>
        {
            if (Fails("down")) return Results.StatusCode(503);
            var filter = request.Query["$filter"].ToString();
            var match = ByReference().Match(filter);
            if (filter != "" && !match.Success) return Error("Unsupported filter");
            var reference = match.Groups[1].Value.Replace("''", "'");
            lock (gate) return Results.Ok(new { value = orders.Where(o => filter == "" || o.NumAtCard == reference).ToArray() });
        });

        app.MapPost("/b1s/v2/Orders", async (NewOrder order, HttpContext context) =>
        {
            if (Fails("down")) return Results.StatusCode(503);
            if (Fails("reject")) return Error($"Invalid BP code '{order.CardCode}'");
            if (Fails("slow")) await Task.Delay(1_000);
            Order saved;
            lock (gate)
            {
                saved = new(orders.Count + 1, order.CardCode, order.NumAtCard, order.DocDueDate, order.DocumentLines);
                orders.Add(saved);
            }
            // The order is saved, but whoever sent it never finds out.
            if (Fails("lose-reply")) context.Abort();
            return Results.Created($"/b1s/v2/Orders({saved.DocEntry})", saved);
        });
        return app;
    }

    private static IResult Error(string message) =>
        Results.BadRequest(new { error = new { code = "-5002", message } });

    [GeneratedRegex("^NumAtCard eq '((?:[^']|'')*)'$")]
    private static partial Regex ByReference();
}
