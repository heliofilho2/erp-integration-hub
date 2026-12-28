using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace ErpHub;

public sealed class Broker(IOptions<HubOptions> options)
{
    private readonly HubOptions _options = options.Value;

    /// <summary>Opens a connection and makes sure both queues exist. Whoever calls it reconnects when it drops.</summary>
    public async Task<IConnection> ConnectAsync(string name, CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            Uri = new Uri(_options.RabbitMq),
            ClientProvidedName = "erp-hub " + name,
            AutomaticRecoveryEnabled = false,
        };
        var connection = await factory.CreateConnectionAsync(ct);
        try
        {
            await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
            await DeclareAsync(channel, _options.DeadQueue, new()
            {
                // Nothing leaves this queue until the database says the order is dead.
                ["x-delivery-limit"] = -1,
                ["x-delayed-retry-type"] = "all",
                ["x-delayed-retry-min"] = 1_000,
                ["x-delayed-retry-max"] = 30_000,
            }, ct);
            await DeclareAsync(channel, _options.Queue, new()
            {
                // The limit counts redeliveries, so the first attempt is on top of it.
                ["x-delivery-limit"] = _options.Attempts - 1,
                ["x-delayed-retry-type"] = "all",
                ["x-delayed-retry-min"] = (long)_options.RetryMin.TotalMilliseconds,
                ["x-delayed-retry-max"] = (long)_options.RetryMax.TotalMilliseconds,
                ["x-dead-letter-exchange"] = "",
                ["x-dead-letter-routing-key"] = _options.DeadQueue,
                // The default can lose the message on the way to the dead queue. This one waits for a confirmation.
                ["x-dead-letter-strategy"] = "at-least-once",
                ["x-overflow"] = "reject-publish",
            }, ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static Task DeclareAsync(IChannel channel, string queue, Dictionary<string, object?> arguments, CancellationToken ct)
    {
        arguments["x-queue-type"] = "quorum";
        return channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments, cancellationToken: ct);
    }
}
