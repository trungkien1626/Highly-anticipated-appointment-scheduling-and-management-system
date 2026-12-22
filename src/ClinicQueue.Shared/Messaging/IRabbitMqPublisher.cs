namespace ClinicQueue.Shared.Messaging;

public interface IRabbitMqPublisher
{
    Task PublishNumberRequestAsync(QueueNumberRequestedMessage message, CancellationToken cancellationToken = default);
    Task PublishEventAsync<T>(string routingKey, T @event, CancellationToken cancellationToken = default);
}
