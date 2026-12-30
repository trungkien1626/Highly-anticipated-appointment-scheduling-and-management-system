namespace ClinicQueue.Shared.Messaging;

public static class RabbitMqTopology
{
    public const string NumberRequestQueue = "queue.number.request";
    public const string DeadLetterExchange = "clinic.queue.dlx";
    public const string NumberRequestDeadLetterQueue = "queue.number.request.dlq";
    public const string EventsExchange = "clinic.queue.events";
    public const string NotificationQueue = "notification.queue.events";

    public static class RoutingKeys
    {
        public const string QueueNumberAssigned = "queue.number.assigned";
        public const string QueueServingChanged = "queue.serving.changed";
        public const string AppointmentCancelled = "appointment.cancelled";
        public const string NumberRequestDeadLetter = "queue.number.request.dead";
    }
}
