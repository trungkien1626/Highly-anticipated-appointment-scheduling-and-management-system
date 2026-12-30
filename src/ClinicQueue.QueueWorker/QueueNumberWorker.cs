using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using ClinicQueue.Shared.Data;
using ClinicQueue.Shared.Messaging;
using ClinicQueue.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace ClinicQueue.QueueWorker;

public sealed class QueueNumberWorker : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RabbitMqOptions _options;
    private readonly ILogger<QueueNumberWorker> _logger;
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _doctorLocks = new();
    private readonly object _channelSync = new();

    private IConnection? _connection;
    private IModel? _channel;
    private string? _consumerTag;

    public QueueNumberWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<RabbitMqOptions> options,
        ILogger<QueueNumberWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("QueueNumberWorker starting...");

        var retryDelay = InitialRetryDelay;

        while (!stoppingToken.IsCancellationRequested)
        {
            TaskCompletionSource<bool>? connectionClosedTcs = null;

            try
            {
                connectionClosedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                ConnectAndStartConsuming(connectionClosedTcs, stoppingToken);
                retryDelay = InitialRetryDelay;

                using var registration = stoppingToken.Register(() => connectionClosedTcs.TrySetResult(true));
                await connectionClosedTcs.Task;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Unable to connect to RabbitMQ at {Host}:{Port}{VHost}. Retrying in {Delay}s...",
                    _options.HostName,
                    _options.Port,
                    _options.VirtualHost,
                    retryDelay.TotalSeconds);
            }
            finally
            {
                CleanupRabbitMq();
            }

            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await Task.Delay(retryDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, MaxRetryDelay.TotalSeconds));
        }

        _logger.LogInformation("QueueNumberWorker stopped gracefully.");
    }

    private void ConnectAndStartConsuming(TaskCompletionSource<bool> connectionClosedTcs, CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = _options.HostName,
            Port = _options.Port,
            UserName = _options.UserName,
            Password = _options.Password,
            VirtualHost = _options.VirtualHost,
            DispatchConsumersAsync = true,
            AutomaticRecoveryEnabled = true
        };

        var connection = factory.CreateConnection("ClinicQueue.QueueWorker");
        var channel = connection.CreateModel();

        channel.QueueDeclare(
            queue: RabbitMqTopology.NumberRequestQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null);

        channel.ExchangeDeclare(
            exchange: RabbitMqTopology.EventsExchange,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            arguments: null);

        channel.ExchangeDeclare(
            exchange: RabbitMqTopology.DeadLetterExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            arguments: null);

        channel.QueueDeclare(
            queue: RabbitMqTopology.NumberRequestDeadLetterQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null);

        channel.QueueBind(
            queue: RabbitMqTopology.NumberRequestDeadLetterQueue,
            exchange: RabbitMqTopology.DeadLetterExchange,
            routingKey: RabbitMqTopology.RoutingKeys.NumberRequestDeadLetter);

        channel.BasicQos(prefetchSize: 0, prefetchCount: 1, global: false);

        connection.ConnectionShutdown += (_, args) =>
        {
            if (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning("RabbitMQ connection closed: {ReplyText}. Will reconnect.", args.ReplyText);
            }
            connectionClosedTcs.TrySetResult(false);
        };

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.Received += async (_, ea) => await HandleMessageAsync(channel, ea, stoppingToken);

        lock (_channelSync)
        {
            _connection = connection;
            _channel = channel;
            _consumerTag = channel.BasicConsume(
                queue: RabbitMqTopology.NumberRequestQueue,
                autoAck: false,
                consumer: consumer);
        }

        _logger.LogInformation(
            "Connected to RabbitMQ at {Host}:{Port}{VHost}. Consuming from '{Queue}'.",
            _options.HostName,
            _options.Port,
            _options.VirtualHost,
            RabbitMqTopology.NumberRequestQueue);
    }

    private async Task HandleMessageAsync(IModel channel, BasicDeliverEventArgs ea, CancellationToken stoppingToken)
    {
        QueueNumberRequestedMessage? message;
        try
        {
            var json = Encoding.UTF8.GetString(ea.Body.ToArray());
            message = JsonSerializer.Deserialize<QueueNumberRequestedMessage>(json, JsonOptions);
            if (message is null || message.AppointmentId == Guid.Empty)
            {
                _logger.LogError("Received invalid QueueNumberRequestedMessage payload: {Payload}. Routing to DLQ.", json);
                PublishToDeadLetterQueue(channel, ea.Body.ToArray(), "Invalid payload or empty AppointmentId");
                SafeAck(channel, ea.DeliveryTag);
                return;
            }
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to deserialize QueueNumberRequestedMessage. Routing poison message to DLQ.");
            PublishToDeadLetterQueue(channel, ea.Body.ToArray(), $"JsonException: {ex.Message}");
            SafeAck(channel, ea.DeliveryTag);
            return;
        }

        var doctorLock = _doctorLocks.GetOrAdd(message.DoctorId, _ => new SemaphoreSlim(1, 1));
        await doctorLock.WaitAsync(stoppingToken);

        try
        {
            var assignedEvent = await AssignQueueNumberAsync(message, stoppingToken);

            if (assignedEvent is not null)
            {
                PublishQueueNumberAssigned(channel, assignedEvent);
            }

            SafeAck(channel, ea.DeliveryTag);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            SafeNack(channel, ea.DeliveryTag, requeue: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Transient error processing QueueNumberRequestedMessage for appointment {AppointmentId} (doctor {DoctorId}). Requeuing.",
                message.AppointmentId,
                message.DoctorId);
            SafeNack(channel, ea.DeliveryTag, requeue: true);
        }
        finally
        {
            doctorLock.Release();
        }
    }

    private async Task<QueueNumberAssignedEvent?> AssignQueueNumberAsync(
        QueueNumberRequestedMessage message,
        CancellationToken stoppingToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(stoppingToken);

        var appointment = await db.Appointments
            .FirstOrDefaultAsync(a => a.Id == message.AppointmentId, stoppingToken);

        if (appointment is null)
        {
            _logger.LogWarning(
                "Appointment {AppointmentId} not found in database. Skipping and acknowledging.",
                message.AppointmentId);
            await transaction.RollbackAsync(stoppingToken);
            return null;
        }

        if (appointment.Status == AppointmentStatus.Cancelled)
        {
            _logger.LogInformation(
                "Appointment {AppointmentId} is already Cancelled. Skipping queue number assignment (idempotent).",
                appointment.Id);
            await transaction.RollbackAsync(stoppingToken);
            return null;
        }

        if (appointment.QueueNumber.HasValue)
        {
            _logger.LogInformation(
                "Appointment {AppointmentId} already has QueueNumber {QueueNumber} (status: {Status}). Skipping (idempotent).",
                appointment.Id,
                appointment.QueueNumber.Value,
                appointment.Status);
            await transaction.RollbackAsync(stoppingToken);
            return null;
        }

        var queueState = await db.DoctorQueueStates
            .FirstOrDefaultAsync(q => q.DoctorId == message.DoctorId && q.Date == message.Date, stoppingToken);

        var now = DateTime.UtcNow;

        if (queueState is null)
        {
            queueState = new DoctorQueueState
            {
                DoctorId = message.DoctorId,
                Date = message.Date,
                CurrentServingNumber = 0,
                LastIssuedNumber = 0,
                UpdatedAt = now
            };
            db.DoctorQueueStates.Add(queueState);
        }

        queueState.LastIssuedNumber += 1;
        queueState.UpdatedAt = now;

        appointment.QueueNumber = queueState.LastIssuedNumber;
        appointment.Status = AppointmentStatus.Queued;
        appointment.UpdatedAt = now;

        await db.SaveChangesAsync(stoppingToken);
        await transaction.CommitAsync(stoppingToken);

        _logger.LogInformation(
            "Assigned QueueNumber {QueueNumber} to appointment {AppointmentId} (doctor {DoctorId}, date {Date}).",
            appointment.QueueNumber.Value,
            appointment.Id,
            appointment.DoctorId,
            message.Date);

        return new QueueNumberAssignedEvent(
            AppointmentId: appointment.Id,
            DoctorId: appointment.DoctorId,
            TimeSlotId: appointment.TimeSlotId,
            Date: message.Date,
            PatientName: appointment.PatientName,
            QueueNumber: appointment.QueueNumber.Value,
            LastIssuedNumber: queueState.LastIssuedNumber,
            AssignedAt: now
        );
    }

    private void PublishQueueNumberAssigned(IModel channel, QueueNumberAssignedEvent assignedEvent)
    {
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(assignedEvent, JsonOptions));

        lock (_channelSync)
        {
            var properties = channel.CreateBasicProperties();
            properties.Persistent = true;
            properties.ContentType = "application/json";
            properties.Type = nameof(QueueNumberAssignedEvent);
            properties.MessageId = assignedEvent.AppointmentId.ToString();

            channel.BasicPublish(
                exchange: RabbitMqTopology.EventsExchange,
                routingKey: RabbitMqTopology.RoutingKeys.QueueNumberAssigned,
                basicProperties: properties,
                body: body);
        }

        _logger.LogInformation(
            "Published QueueNumberAssignedEvent for appointment {AppointmentId} (#{QueueNumber}) to '{Exchange}' with routing key '{RoutingKey}'.",
            assignedEvent.AppointmentId,
            assignedEvent.QueueNumber,
            RabbitMqTopology.EventsExchange,
            RabbitMqTopology.RoutingKeys.QueueNumberAssigned);
    }

    private void PublishToDeadLetterQueue(IModel channel, byte[] rawBody, string reason)
    {
        try
        {
            lock (_channelSync)
            {
                if (!channel.IsOpen) return;
                var properties = channel.CreateBasicProperties();
                properties.Persistent = true;
                properties.ContentType = "application/json";
                properties.Headers = new Dictionary<string, object>
                {
                    ["x-error-reason"] = reason,
                    ["x-source-queue"] = RabbitMqTopology.NumberRequestQueue,
                    ["x-failed-at"] = DateTimeOffset.UtcNow.ToString("O")
                };

                channel.BasicPublish(
                    exchange: RabbitMqTopology.DeadLetterExchange,
                    routingKey: RabbitMqTopology.RoutingKeys.NumberRequestDeadLetter,
                    basicProperties: properties,
                    body: rawBody);
            }

            _logger.LogWarning(
                "Routed poison message from '{Queue}' to DLQ '{Dlq}'. Reason: {Reason}",
                RabbitMqTopology.NumberRequestQueue,
                RabbitMqTopology.NumberRequestDeadLetterQueue,
                reason);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to publish poison message to DLQ.");
        }
    }

    private void SafeAck(IModel channel, ulong deliveryTag)
    {
        try
        {
            lock (_channelSync)
            {
                if (channel.IsOpen)
                {
                    channel.BasicAck(deliveryTag, multiple: false);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to ACK delivery tag {DeliveryTag}.", deliveryTag);
        }
    }

    private void SafeNack(IModel channel, ulong deliveryTag, bool requeue)
    {
        try
        {
            lock (_channelSync)
            {
                if (channel.IsOpen)
                {
                    channel.BasicNack(deliveryTag, multiple: false, requeue: requeue);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to NACK delivery tag {DeliveryTag} (requeue={Requeue}).", deliveryTag, requeue);
        }
    }

    private void CleanupRabbitMq()
    {
        lock (_channelSync)
        {
            try
            {
                if (_channel is { IsOpen: true } && !string.IsNullOrEmpty(_consumerTag))
                {
                    _channel.BasicCancel(_consumerTag);
                }
            }
            catch
            {
                // Ignore cancel errors during shutdown/reconnect.
            }

            try
            {
                _channel?.Dispose();
            }
            catch
            {
                // Ignore disposal errors during shutdown/reconnect.
            }

            try
            {
                _connection?.Dispose();
            }
            catch
            {
                // Ignore disposal errors during shutdown/reconnect.
            }

            _consumerTag = null;
            _channel = null;
            _connection = null;
        }
    }

    public override void Dispose()
    {
        CleanupRabbitMq();
        foreach (var sem in _doctorLocks.Values)
        {
            sem.Dispose();
        }
        _doctorLocks.Clear();
        base.Dispose();
    }
}
