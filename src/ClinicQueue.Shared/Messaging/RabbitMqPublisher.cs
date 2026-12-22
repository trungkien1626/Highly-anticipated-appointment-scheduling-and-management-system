using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace ClinicQueue.Shared.Messaging;

public sealed class RabbitMqPublisher : IRabbitMqPublisher, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly RabbitMqOptions _options;
    private readonly ILogger<RabbitMqPublisher> _logger;
    private readonly object _sync = new();
    private IConnection? _connection;
    private IModel? _channel;
    private bool _disposed;

    public RabbitMqPublisher(IOptions<RabbitMqOptions> options, ILogger<RabbitMqPublisher> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public Task PublishNumberRequestAsync(QueueNumberRequestedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            EnsureConnected();

            _channel!.QueueDeclare(
                queue: RabbitMqTopology.NumberRequestQueue,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: null);

            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, JsonOptions));
            var properties = _channel.CreateBasicProperties();
            properties.Persistent = true;
            properties.ContentType = "application/json";
            properties.MessageId = message.AppointmentId.ToString();

            _channel.BasicPublish(
                exchange: string.Empty,
                routingKey: RabbitMqTopology.NumberRequestQueue,
                basicProperties: properties,
                body: body);

            _logger.LogInformation(
                "Published QueueNumberRequestedMessage for appointment {AppointmentId} (doctor {DoctorId}) to {Queue}",
                message.AppointmentId, message.DoctorId, RabbitMqTopology.NumberRequestQueue);
        }

        return Task.CompletedTask;
    }

    public Task PublishEventAsync<T>(string routingKey, T @event, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            EnsureConnected();

            _channel!.ExchangeDeclare(
                exchange: RabbitMqTopology.EventsExchange,
                type: ExchangeType.Topic,
                durable: true,
                autoDelete: false,
                arguments: null);

            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(@event, JsonOptions));
            var properties = _channel.CreateBasicProperties();
            properties.Persistent = true;
            properties.ContentType = "application/json";
            properties.Type = typeof(T).Name;

            _channel.BasicPublish(
                exchange: RabbitMqTopology.EventsExchange,
                routingKey: routingKey,
                basicProperties: properties,
                body: body);

            _logger.LogInformation(
                "Published event {EventType} with routing key {RoutingKey} to exchange {Exchange}",
                typeof(T).Name, routingKey, RabbitMqTopology.EventsExchange);
        }

        return Task.CompletedTask;
    }

    private void EnsureConnected()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_connection is { IsOpen: true } && _channel is { IsOpen: true })
        {
            return;
        }

        CloseConnection();

        var factory = new ConnectionFactory
        {
            HostName = _options.HostName,
            Port = _options.Port,
            UserName = _options.UserName,
            Password = _options.Password,
            VirtualHost = _options.VirtualHost,
            AutomaticRecoveryEnabled = true
        };

        _connection = factory.CreateConnection();
        _channel = _connection.CreateModel();

        _channel.QueueDeclare(
            queue: RabbitMqTopology.NumberRequestQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null);

        _channel.ExchangeDeclare(
            exchange: RabbitMqTopology.EventsExchange,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            arguments: null);

        _logger.LogInformation(
            "Connected to RabbitMQ at {Host}:{Port}{VHost}",
            _options.HostName, _options.Port, _options.VirtualHost);
    }

    private void CloseConnection()
    {
        try
        {
            _channel?.Dispose();
        }
        catch
        {
            // Ignore disposal errors during reconnect.
        }

        try
        {
            _connection?.Dispose();
        }
        catch
        {
            // Ignore disposal errors during reconnect.
        }

        _channel = null;
        _connection = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseConnection();
        }
    }
}
