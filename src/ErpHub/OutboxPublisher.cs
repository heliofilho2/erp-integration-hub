using System.Text;
using Microsoft.Extensions.Options;
using Npgsql;
using RabbitMQ.Client;

namespace ErpHub;

/// <summary>Moves notes from the outbox table to RabbitMQ. A note is only deleted after the broker confirms it.</summary>
public sealed class OutboxPublisher(NpgsqlDataSource db, Broker broker, IOptions<HubOptions> options, ILogger<OutboxPublisher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var connection = await broker.ConnectAsync("outbox", stop);
                await using var channel = await connection.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), stop);
                while (true)
                    if (await PublishBatchAsync(channel, stop) == 0)
                        await Task.Delay(250, stop);
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                log.LogWarning("Outbox is waiting: {Message}", e.Message);
                await Task.Delay(1_000, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (Exception) { } // Stopping. Unconfirmed notes are still in the table.
        }
    }

    private async Task<int> PublishBatchAsync(IChannel channel, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // SKIP LOCKED lets several hubs share the table without sending the same note.
        var notes = new List<(long Id, Guid OrderId)>();
        await using (var select = new NpgsqlCommand("SELECT id, order_id FROM outbox ORDER BY id LIMIT 50 FOR UPDATE SKIP LOCKED", connection, tx))
        await using (var reader = await select.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                notes.Add((reader.GetInt64(0), reader.GetGuid(1)));
        if (notes.Count == 0) return 0;

        foreach (var (_, orderId) in notes)
        {
            // Throws if the broker does not confirm. The transaction rolls back and the notes stay.
            // If the hub stops after this line, the message goes out twice; the delivery step expects that.
            await channel.BasicPublishAsync("", options.Value.Queue, mandatory: true,
                new BasicProperties { Persistent = true }, Encoding.ASCII.GetBytes(orderId.ToString()), ct);
            await OrderStore.AddEventAsync(tx, orderId, "queued", null, ct);
        }

        await using var delete = new NpgsqlCommand("DELETE FROM outbox WHERE id = ANY($1)", connection, tx);
        delete.Parameters.Add(new() { Value = notes.Select(n => n.Id).ToArray() });
        await delete.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return notes.Count;
    }
}
