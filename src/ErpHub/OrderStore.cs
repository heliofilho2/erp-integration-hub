using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace ErpHub;

public enum Received { New, Repeated, Conflict }

public enum Replay { Queued, NotFound, NotDead }

public sealed record OrderEvent(DateTime At, string Kind, string? Detail);

public sealed record OrderSummary(Guid Id, string Store, string ExternalId, string Status, int? ErpDocEntry, DateTime ReceivedAt);

public sealed record OrderDetails(OrderSummary Order, IReadOnlyList<OrderEvent> Events);

public sealed class OrderStore(NpgsqlDataSource db)
{
    /// <summary>Saves the order and the note to deliver it together: either both exist or neither does.</summary>
    public async Task<(Received Result, Guid Id)> ReceiveAsync(string store, OrderRequest order, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(order, OrderRequest.Json);
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO orders (id, store, external_id, payload) VALUES ($1, $2, $3, $4)
            ON CONFLICT (store, external_id) DO NOTHING
            """, connection, tx);
        var id = Guid.CreateVersion7();
        insert.Parameters.Add(new() { Value = id });
        insert.Parameters.Add(new() { Value = store });
        insert.Parameters.Add(new() { Value = order.Id });
        insert.Parameters.Add(new() { Value = payload, NpgsqlDbType = NpgsqlDbType.Jsonb });
        if (await insert.ExecuteNonQueryAsync(ct) == 1)
        {
            await AddEventAsync(tx, id, "received", null, ct);
            await EnqueueAsync(tx, id, ct);
            await tx.CommitAsync(ct);
            return (Received.New, id);
        }

        // jsonb compares by meaning, so 1.0 equals 1.00 and spacing does not matter.
        await using var select = new NpgsqlCommand(
            "SELECT id, payload = $3 FROM orders WHERE store = $1 AND external_id = $2", connection, tx);
        select.Parameters.Add(new() { Value = store });
        select.Parameters.Add(new() { Value = order.Id });
        select.Parameters.Add(new() { Value = payload, NpgsqlDbType = NpgsqlDbType.Jsonb });
        bool same;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            (id, same) = (reader.GetGuid(0), reader.GetBoolean(1));
        }
        await AddEventAsync(tx, id, same ? "repeated_webhook" : "conflicting_webhook", null, ct);
        await tx.CommitAsync(ct);
        return (same ? Received.Repeated : Received.Conflict, id);
    }

    public async Task<OrderDetails?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"{SelectSummary} WHERE id = $1");
        command.Parameters.Add(new() { Value = id });
        if ((await ReadSummariesAsync(command, ct)).SingleOrDefault() is not { } order) return null;

        await using var select = db.CreateCommand("SELECT at, kind, detail FROM order_events WHERE order_id = $1 ORDER BY id");
        select.Parameters.Add(new() { Value = id });
        var events = new List<OrderEvent>();
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            events.Add(new(reader.GetDateTime(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        return new(order, events);
    }

    public async Task<IReadOnlyList<OrderSummary>> ListAsync(string status, int limit, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"{SelectSummary} WHERE status = $1 ORDER BY received_at LIMIT $2");
        command.Parameters.Add(new() { Value = status });
        command.Parameters.Add(new() { Value = limit });
        return await ReadSummariesAsync(command, ct);
    }

    public async Task<Replay> ReplayAsync(Guid id, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (!await MoveAsync(tx, id, "dead", "pending", ct))
            return await GetAsync(id, ct) is null ? Replay.NotFound : Replay.NotDead;
        await AddEventAsync(tx, id, "replayed", null, ct);
        await EnqueueAsync(tx, id, ct);
        await tx.CommitAsync(ct);
        return Replay.Queued;
    }

    public async Task MarkDeadAsync(Guid id, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // Only from pending: a late copy of the message must not undo a delivery.
        if (await MoveAsync(tx, id, "pending", "dead", ct))
            await AddEventAsync(tx, id, "dead", "Waiting for someone to replay it.", ct);
        await tx.CommitAsync(ct);
    }

    public static async Task AddEventAsync(NpgsqlTransaction tx, Guid id, string kind, string? detail, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO order_events (order_id, kind, detail) VALUES ($1, $2, $3)", tx.Connection, tx);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = kind });
        command.Parameters.Add(new() { Value = (object?)detail ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task EnqueueAsync(NpgsqlTransaction tx, Guid id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("INSERT INTO outbox (order_id) VALUES ($1)", tx.Connection, tx);
        command.Parameters.Add(new() { Value = id });
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> MoveAsync(NpgsqlTransaction tx, Guid id, string from, string to, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE orders SET status = $3 WHERE id = $1 AND status = $2", tx.Connection, tx);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = from });
        command.Parameters.Add(new() { Value = to });
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    private const string SelectSummary = "SELECT id, store, external_id, status, erp_doc_entry, received_at FROM orders";

    private static async Task<List<OrderSummary>> ReadSummariesAsync(NpgsqlCommand command, CancellationToken ct)
    {
        var orders = new List<OrderSummary>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            orders.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4), reader.GetDateTime(5)));
        return orders;
    }
}
