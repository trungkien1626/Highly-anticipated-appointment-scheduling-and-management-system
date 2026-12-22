namespace ClinicQueue.Shared.Models;

public class DoctorQueueState
{
    public int DoctorId { get; set; }
    public DateOnly Date { get; set; }
    public int CurrentServingNumber { get; set; }
    public int LastIssuedNumber { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public Doctor? Doctor { get; set; }
}
