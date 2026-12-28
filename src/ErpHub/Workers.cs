using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ErpHub;

public sealed class DeliveryWorker(NpgsqlDataSource db, ErpClient erp, Broker broker, IOptions<HubOptions> options, ILogger<DeliveryWorker> log)
    : QueueConsumer(broker, options.Value.Queue, options.Value.Parallel, log)
{
    protected override async Task<Outcome> HandleAsync(Guid orderId, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // The row stays locked during the ERP call, so two copies of the message cannot deliver at the same time.
        await using var select = new NpgsqlCommand(
            "SELECT store, payload, status FROM orders WHERE id = $1 FOR UPDATE", connection, tx);
        select.Parameters.Add(new() { Value = orderId });
        string store;
        OrderRequest order;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("The order is not in the database.");
            if (reader.GetString(2) == "delivered") return Outcome.Done;
            store = reader.GetString(0);
            order = JsonSerializer.Deserialize<OrderRequest>(reader.GetString(1), OrderRequest.Json)!;
        }

        var reference = $"{store}:{order.Id}";
        try
        {
            // Ask before writing: an earlier attempt may have reached the ERP even if its answer was lost.
            var docEntry = await erp.FindAsync(reference, ct);
            var kind = docEntry is null ? "delivered" : "already_in_erp";
            docEntry ??= await erp.CreateAsync(reference, order, ct);

            await using var update = new NpgsqlCommand(
                "UPDATE orders SET status = 'delivered', erp_doc_entry = $2 WHERE id = $1", connection, tx);
            update.Parameters.Add(new() { Value = orderId });
            update.Parameters.Add(new() { Value = docEntry.Value });
            await update.ExecuteNonQueryAsync(ct);
            await OrderStore.AddEventAsync(tx, orderId, kind, $"ERP document {docEntry}", ct);
            await tx.CommitAsync(ct);
            return Outcome.Done;
        }
        catch (ErpRejectedException e)
        {
            await OrderStore.AddEventAsync(tx, orderId, "rejected_by_erp", e.Message, ct);
            await tx.CommitAsync(ct);
            return Outcome.GiveUp;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException
            || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            var reason = e is TaskCanceledException ? "The ERP took too long to answer." : e.Message;
            log.LogWarning("Order {OrderId} was not delivered: {Reason}", orderId, reason);
            await OrderStore.AddEventAsync(tx, orderId, "attempt_failed", reason, ct);
            await tx.CommitAsync(ct);
            return Outcome.TryLater;
        }
    }
}

/// <summary>Records in the database what the broker gave up on, so it can be listed and replayed.</summary>
public sealed class DeadLetterWorker(OrderStore orders, Broker broker, IOptions<HubOptions> options, ILogger<DeadLetterWorker> log)
    : QueueConsumer(broker, options.Value.DeadQueue, 1, log)
{
    protected override async Task<Outcome> HandleAsync(Guid orderId, CancellationToken ct)
    {
        await orders.MarkDeadAsync(orderId, ct);
        log.LogError("Order {OrderId} needs attention.", orderId);
        return Outcome.Done;
    }
}
