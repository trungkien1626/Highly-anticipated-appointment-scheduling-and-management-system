namespace ClinicQueue.Shared.Models;

public class TimeSlot
{
    public int Id { get; set; }
    public int DoctorId { get; set; }
    public TimeOnly StartTime { get; set; }
    public TimeOnly EndTime { get; set; }
    public DateOnly Date { get; set; }
    public int MaxCapacity { get; set; }
    public int BookedCount { get; set; }
    public bool IsAvailable { get; set; } = true;

    public Doctor? Doctor { get; set; }
    public ICollection<Appointment> Appointments { get; set; } = new List<Appointment>();
}
