using System.ComponentModel.DataAnnotations;
using ClinicQueue.Shared.Models;

namespace ClinicQueue.Shared.DTOs;

public record DoctorDto(
    int Id,
    string Name,
    string Specialty,
    string RoomNumber,
    bool IsActive
);

public record TimeSlotDto(
    int Id,
    int DoctorId,
    DateOnly Date,
    TimeOnly StartTime,
    TimeOnly EndTime,
    int MaxCapacity,
    int BookedCount,
    bool IsAvailable
)
{
    public int RemainingCapacity => Math.Max(0, MaxCapacity - BookedCount);
}

public class CreateAppointmentRequest
{
    [Required]
    [MaxLength(150)]
    public string PatientName { get; set; } = string.Empty;

    [Required]
    [MaxLength(30)]
    public string PatientPhone { get; set; } = string.Empty;

    [Required]
    public int DoctorId { get; set; }

    [Required]
    public int TimeSlotId { get; set; }

    [MaxLength(500)]
    public string? Notes { get; set; }
}

public record AppointmentDto(
    Guid Id,
    string PatientName,
    string PatientPhone,
    int DoctorId,
    string DoctorName,
    string Specialty,
    string RoomNumber,
    int TimeSlotId,
    DateOnly Date,
    TimeOnly StartTime,
    TimeOnly EndTime,
    int? QueueNumber,
    AppointmentStatus Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string? Notes
);

public record QueueEntryDto(
    Guid AppointmentId,
    string PatientName,
    string PatientPhone,
    int? QueueNumber,
    AppointmentStatus Status,
    int TimeSlotId,
    TimeOnly StartTime,
    TimeOnly EndTime
);

public record QueueStatusDto(
    int DoctorId,
    string DoctorName,
    string Specialty,
    string RoomNumber,
    DateOnly Date,
    int CurrentServingNumber,
    int LastIssuedNumber,
    int TotalWaiting,
    List<QueueEntryDto> Entries,
    DateTime UpdatedAt
);
