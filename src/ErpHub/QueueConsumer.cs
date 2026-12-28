using System.Text;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace ErpHub;

public enum Outcome { Done, TryLater, GiveUp }

/// <summary>Reads order ids from one queue and reconnects when the broker goes away.</summary>
public abstract class QueueConsumer(Broker broker, string queue, ushort parallel, ILogger log) : BackgroundService
{
    protected abstract Task<Outcome> HandleAsync(Guid orderId, CancellationToken ct);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await ConsumeAsync(stop);
                log.LogWarning("The connection for {Queue} closed.", queue);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                log.LogWarning("{Queue} is waiting: {Message}", queue, e.Message);
            }
            await Task.Delay(1_000, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ConsumeAsync(CancellationToken stop)
    {
        await using var connection = await broker.ConnectAsync(queue, stop);
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(false, false, consumerDispatchConcurrency: parallel), stop);
        await channel.BasicQosAsync(0, parallel, false, stop);

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ChannelShutdownAsync += (_, _) => { closed.TrySetResult(); return Task.CompletedTask; };
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.UnregisteredAsync += (_, _) => { closed.TrySetResult(); return Task.CompletedTask; };
        consumer.ReceivedAsync += (_, message) => ReceiveAsync(channel, message, stop);
        await channel.BasicConsumeAsync(queue, autoAck: false, consumer, stop);
        await closed.Task.WaitAsync(stop);
    }

    private async Task ReceiveAsync(IChannel channel, BasicDeliverEventArgs message, CancellationToken stop)
    {
        try
        {
            var orderId = Guid.Parse(Encoding.ASCII.GetString(message.Body.Span));
            Outcome outcome;
            try
            {
                outcome = await HandleAsync(orderId, stop);
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                log.LogError(e, "Order {OrderId} failed in {Queue}.", orderId, queue);
                outcome = Outcome.TryLater;
            }

            if (outcome == Outcome.Done)
                await channel.BasicAckAsync(message.DeliveryTag, false, stop);
            else
                // Reject, not nack: since RabbitMQ 4.3 only reject counts towards the limit and the growing delay.
                await channel.BasicRejectAsync(message.DeliveryTag, requeue: outcome == Outcome.TryLater, stop);
        }
        catch (Exception e)
        {
            // Without an answer the broker delivers the message again when the channel closes.
            if (!stop.IsCancellationRequested) log.LogWarning("Could not answer the broker: {Message}", e.Message);
        }
    }
}
