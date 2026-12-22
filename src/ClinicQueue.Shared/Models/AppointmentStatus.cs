namespace ClinicQueue.Shared.Models;

public enum AppointmentStatus
{
    Pending = 0,
    Queued = 1,
    Serving = 2,
    Completed = 3,
    Cancelled = 4
}
