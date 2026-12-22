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
    TimeOnly EndTime,
    string? Notes = null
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

public record PagedResultDto<T>(
    List<T> Items,
    int TotalCount,
    int Page,
    int PageSize
)
{
    public int TotalPages => PageSize > 0 ? (int)Math.Ceiling((double)TotalCount / PageSize) : 0;
}

public class CreateDoctorRequest
{
    [Required]
    [MaxLength(150)]
    public string Name { get; set; } = string.Empty;

    [Required]
    [MaxLength(120)]
    public string Specialty { get; set; } = string.Empty;

    [Required]
    [MaxLength(30)]
    public string RoomNumber { get; set; } = string.Empty;

    public bool GenerateDefaultSlotsToday { get; set; } = true;
}

public class CreateTimeSlotRequest
{
    [Required]
    public DateOnly Date { get; set; }

    [Required]
    public TimeOnly StartTime { get; set; }

    [Required]
    public TimeOnly EndTime { get; set; }

    [Range(1, 100)]
    public int MaxCapacity { get; set; } = 5;
}

public record DoctorStatsDto(
    int DoctorId,
    string DoctorName,
    string Specialty,
    string RoomNumber,
    int TotalAppointments,
    int PendingCount,
    int QueuedCount,
    int ServingCount,
    int CompletedCount,
    int CancelledCount,
    int TotalSlotCapacity,
    int TotalBookedSlots,
    int CurrentServingNumber,
    int LastIssuedNumber
)
{
    public double UtilizationPercent => TotalSlotCapacity > 0
        ? Math.Round((double)TotalBookedSlots * 100.0 / TotalSlotCapacity, 1)
        : 0;
}

public record DashboardOverviewDto(
    DateOnly Date,
    int TotalDoctors,
    int TotalAppointments,
    int PendingCount,
    int QueuedCount,
    int ServingCount,
    int CompletedCount,
    int CancelledCount,
    int TotalSlotCapacity,
    int TotalBookedSlots,
    List<DoctorStatsDto> DoctorStats,
    DateTime GeneratedAt
)
{
    public double OverallUtilizationPercent => TotalSlotCapacity > 0
        ? Math.Round((double)TotalBookedSlots * 100.0 / TotalSlotCapacity, 1)
        : 0;
}

public class RegisterRequest
{
    [Required]
    [MaxLength(150)]
    public string FullName { get; set; } = string.Empty;

    [Required]
    [EmailAddress]
    [MaxLength(150)]
    public string Email { get; set; } = string.Empty;

    [Required]
    [MaxLength(30)]
    public string Phone { get; set; } = string.Empty;

    [Required]
    [MinLength(6)]
    [MaxLength(100)]
    public string Password { get; set; } = string.Empty;
}

public class LoginRequest
{
    [Required]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required]
    public string Password { get; set; } = string.Empty;
}

public record UserDto(
    Guid Id,
    string FullName,
    string Email,
    string Phone,
    UserRole Role,
    int? DoctorId
);

public record AuthResponse(
    string Token,
    DateTimeOffset ExpiresAt,
    UserDto User
);
