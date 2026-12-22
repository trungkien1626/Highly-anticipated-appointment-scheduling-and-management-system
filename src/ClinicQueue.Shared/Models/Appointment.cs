namespace ClinicQueue.Shared.Models;

public class Appointment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string PatientName { get; set; } = string.Empty;
    public string PatientPhone { get; set; } = string.Empty;
    public int DoctorId { get; set; }
    public int TimeSlotId { get; set; }
    public int? QueueNumber { get; set; }
    public AppointmentStatus Status { get; set; } = AppointmentStatus.Pending;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? Notes { get; set; }

    public Doctor? Doctor { get; set; }
    public TimeSlot? TimeSlot { get; set; }
}
