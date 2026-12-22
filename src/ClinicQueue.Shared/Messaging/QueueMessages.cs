namespace ClinicQueue.Shared.Messaging;

public record QueueNumberRequestedMessage(
    Guid AppointmentId,
    int DoctorId,
    int TimeSlotId,
    DateOnly Date,
    string PatientName,
    DateTime RequestedAt
);

public record QueueNumberAssignedEvent(
    Guid AppointmentId,
    int DoctorId,
    int TimeSlotId,
    DateOnly Date,
    string PatientName,
    int QueueNumber,
    int LastIssuedNumber,
    DateTime AssignedAt
);

public record CurrentServingChangedEvent(
    int DoctorId,
    DateOnly Date,
    int CurrentServingNumber,
    Guid? CurrentAppointmentId,
    string? CurrentPatientName,
    int TotalWaiting,
    DateTime ChangedAt
);

public record AppointmentCancelledEvent(
    Guid AppointmentId,
    int DoctorId,
    int TimeSlotId,
    DateOnly Date,
    string PatientName,
    int? QueueNumber,
    DateTime CancelledAt
);
