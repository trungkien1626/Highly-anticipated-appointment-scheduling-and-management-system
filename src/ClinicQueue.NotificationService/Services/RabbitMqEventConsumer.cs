using System.Text;
using System.Text.Json;
using ClinicQueue.NotificationService.Hubs;
using ClinicQueue.Shared.Messaging;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace ClinicQueue.NotificationService.Services;

public class RabbitMqEventConsumer : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly RabbitMqOptions _options;
    private readonly IHubContext<QueueHub> _hubContext;
    private readonly ILogger<RabbitMqEventConsumer> _logger;
    private IConnection? _connection;
    private IModel? _channel;

    public RabbitMqEventConsumer(
        IOptions<RabbitMqOptions> options,
        IHubContext<QueueHub> hubContext,
        ILogger<RabbitMqEventConsumer> logger)
    {
        _options = options.Value;
        _hubContext = hubContext;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var attempt = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_connection is null || !_connection.IsOpen || _channel is null || !_channel.IsOpen)
                {
                    CleanupConnection();
                    ConnectAndStartConsuming(stoppingToken);
                    attempt = 0;
                }

                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                attempt++;
                var delaySeconds = Math.Min(30, (int)Math.Pow(2, Math.Min(attempt, 5)));
                _logger.LogWarning(
                    ex,
                    "Failed to connect/consume from RabbitMQ at {Host}:{Port} (attempt {Attempt}). Retrying in {Delay}s...",
                    _options.HostName,
                    _options.Port,
                    attempt,
                    delaySeconds);

                CleanupConnection();

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private void ConnectAndStartConsuming(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = _options.HostName,
            Port = _options.Port,
            UserName = _options.UserName,
            Password = _options.Password,
            VirtualHost = _options.VirtualHost,
            DispatchConsumersAsync = true,
            AutomaticRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5)
        };

        _connection = factory.CreateConnection("clinicqueue-notification-service");
        _channel = _connection.CreateModel();

        _channel.ExchangeDeclare(
            exchange: RabbitMqTopology.EventsExchange,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false);

        _channel.QueueDeclare(
            queue: RabbitMqTopology.NotificationQueue,
            durable: true,
            exclusive: false,
            autoDelete: false);

        _channel.QueueBind(
            queue: RabbitMqTopology.NotificationQueue,
            exchange: RabbitMqTopology.EventsExchange,
            routingKey: "#");

        _channel.BasicQos(prefetchSize: 0, prefetchCount: 16, global: false);

        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.Received += async (_, ea) =>
        {
            try
            {
                var body = Encoding.UTF8.GetString(ea.Body.Span);
                await HandleEventAsync(ea.RoutingKey, body, stoppingToken);

                if (_channel is { IsOpen: true })
                {
                    _channel.BasicAck(ea.DeliveryTag, multiple: false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Service is shutting down; leave message unacked so broker requeues it.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling event with routing key '{RoutingKey}'", ea.RoutingKey);
                if (_channel is { IsOpen: true })
                {
                    _channel.BasicNack(ea.DeliveryTag, multiple: false, requeue: false);
                }
            }
        };

        _channel.BasicConsume(
            queue: RabbitMqTopology.NotificationQueue,
            autoAck: false,
            consumer: consumer);

        _logger.LogInformation(
            "Connected to RabbitMQ at {Host}:{Port}. Listening on queue '{Queue}' bound to exchange '{Exchange}' with routing key '#'.",
            _options.HostName,
            _options.Port,
            RabbitMqTopology.NotificationQueue,
            RabbitMqTopology.EventsExchange);
    }

    private async Task HandleEventAsync(string routingKey, string payload, CancellationToken cancellationToken)
    {
        switch (routingKey)
        {
            case RabbitMqTopology.RoutingKeys.QueueNumberAssigned:
            {
                var evt = JsonSerializer.Deserialize<QueueNumberAssignedEvent>(payload, JsonOptions);
                if (evt is null)
                {
                    _logger.LogWarning("Could not deserialize {Event} payload: {Payload}", nameof(QueueNumberAssignedEvent), payload);
                    return;
                }

                var doctorGroup = QueueHub.GetDoctorGroupName(evt.DoctorId);
                var appointmentGroup = QueueHub.GetAppointmentGroupName(evt.AppointmentId);

                await Task.WhenAll(
                    _hubContext.Clients.Group(doctorGroup).SendAsync("QueueNumberAssigned", evt, cancellationToken),
                    _hubContext.Clients.Group(appointmentGroup).SendAsync("QueueNumberAssigned", evt, cancellationToken));

                _logger.LogInformation(
                    "Broadcast QueueNumberAssigned: Appointment={AppointmentId}, Doctor={DoctorId}, QueueNumber={QueueNumber}",
                    evt.AppointmentId,
                    evt.DoctorId,
                    evt.QueueNumber);
                break;
            }

            case RabbitMqTopology.RoutingKeys.QueueServingChanged:
            {
                var evt = JsonSerializer.Deserialize<CurrentServingChangedEvent>(payload, JsonOptions);
                if (evt is null)
                {
                    _logger.LogWarning("Could not deserialize {Event} payload: {Payload}", nameof(CurrentServingChangedEvent), payload);
                    return;
                }

                var doctorGroup = QueueHub.GetDoctorGroupName(evt.DoctorId);
                var tasks = new List<Task>
                {
                    _hubContext.Clients.Group(doctorGroup).SendAsync("ServingChanged", evt, cancellationToken)
                };

                if (evt.CurrentAppointmentId.HasValue)
                {
                    var appointmentGroup = QueueHub.GetAppointmentGroupName(evt.CurrentAppointmentId.Value);
                    tasks.Add(_hubContext.Clients.Group(appointmentGroup).SendAsync("ServingChanged", evt, cancellationToken));
                }

                await Task.WhenAll(tasks);

                _logger.LogInformation(
                    "Broadcast ServingChanged: Doctor={DoctorId}, CurrentServingNumber={CurrentServingNumber}, TotalWaiting={TotalWaiting}",
                    evt.DoctorId,
                    evt.CurrentServingNumber,
                    evt.TotalWaiting);
                break;
            }

            case RabbitMqTopology.RoutingKeys.AppointmentCancelled:
            {
                var evt = JsonSerializer.Deserialize<AppointmentCancelledEvent>(payload, JsonOptions);
                if (evt is null)
                {
                    _logger.LogWarning("Could not deserialize {Event} payload: {Payload}", nameof(AppointmentCancelledEvent), payload);
                    return;
                }

                var doctorGroup = QueueHub.GetDoctorGroupName(evt.DoctorId);
                var appointmentGroup = QueueHub.GetAppointmentGroupName(evt.AppointmentId);

                await Task.WhenAll(
                    _hubContext.Clients.Group(doctorGroup).SendAsync("AppointmentCancelled", evt, cancellationToken),
                    _hubContext.Clients.Group(appointmentGroup).SendAsync("AppointmentCancelled", evt, cancellationToken));

                _logger.LogInformation(
                    "Broadcast AppointmentCancelled: Appointment={AppointmentId}, Doctor={DoctorId}, QueueNumber={QueueNumber}",
                    evt.AppointmentId,
                    evt.DoctorId,
                    evt.QueueNumber);
                break;
            }

            default:
                _logger.LogDebug("Ignoring unrecognized routing key '{RoutingKey}'", routingKey);
                break;
        }
    }

    private void CleanupConnection()
    {
        try
        {
            _channel?.Close();
            _channel?.Dispose();
        }
        catch
        {
            // Ignore cleanup errors during reconnect/shutdown.
        }
        finally
        {
            _channel = null;
        }

        try
        {
            _connection?.Close();
            _connection?.Dispose();
        }
        catch
        {
            // Ignore cleanup errors during reconnect/shutdown.
        }
        finally
        {
            _connection = null;
        }
    }

    public override void Dispose()
    {
        CleanupConnection();
        base.Dispose();
    }
}
