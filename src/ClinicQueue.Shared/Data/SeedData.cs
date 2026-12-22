using ClinicQueue.Shared.Models;
using ClinicQueue.Shared.Security;

namespace ClinicQueue.Shared.Data;

public static class SeedData
{
    public static void Initialize(ClinicDbContext db)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);

        if (!db.Doctors.Any())
        {
            var doctors = new List<Doctor>
            {
                new()
                {
                    Id = 1,
                    Name = "BS. CKII Nguyễn Văn An",
                    Specialty = "Nội khoa",
                    RoomNumber = "P101",
                    IsActive = true
                },
                new()
                {
                    Id = 2,
                    Name = "BS. CKI Trần Thị Bình",
                    Specialty = "Nhi khoa",
                    RoomNumber = "P102",
                    IsActive = true
                },
                new()
                {
                    Id = 3,
                    Name = "ThS. BS Lê Minh Cường",
                    Specialty = "Tim mạch",
                    RoomNumber = "P201",
                    IsActive = true
                }
            };

            db.Doctors.AddRange(doctors);
            db.SaveChanges();
        }

        var activeDoctors = db.Doctors.Where(d => d.IsActive).ToList();

        var slotRanges = new (TimeOnly Start, TimeOnly End)[]
        {
            (new TimeOnly(8, 0), new TimeOnly(9, 0)),
            (new TimeOnly(9, 0), new TimeOnly(10, 0)),
            (new TimeOnly(10, 0), new TimeOnly(11, 0)),
            (new TimeOnly(13, 30), new TimeOnly(14, 30)),
            (new TimeOnly(14, 30), new TimeOnly(15, 30)),
            (new TimeOnly(15, 30), new TimeOnly(16, 30))
        };

        var addedSlots = false;
        foreach (var doctor in activeDoctors)
        {
            if (!db.TimeSlots.Any(s => s.DoctorId == doctor.Id && s.Date == today))
            {
                foreach (var (start, end) in slotRanges)
                {
                    db.TimeSlots.Add(new TimeSlot
                    {
                        DoctorId = doctor.Id,
                        Date = today,
                        StartTime = start,
                        EndTime = end,
                        MaxCapacity = 5,
                        BookedCount = 0,
                        IsAvailable = true
                    });
                }

                addedSlots = true;
            }
        }

        if (addedSlots)
        {
            db.SaveChanges();
        }

        var addedStates = false;
        foreach (var doctor in activeDoctors)
        {
            if (!db.DoctorQueueStates.Any(q => q.DoctorId == doctor.Id && q.Date == today))
            {
                db.DoctorQueueStates.Add(new DoctorQueueState
                {
                    DoctorId = doctor.Id,
                    Date = today,
                    CurrentServingNumber = 0,
                    LastIssuedNumber = 0,
                    UpdatedAt = DateTime.UtcNow
                });

                addedStates = true;
            }
        }

        if (addedStates)
        {
            db.SaveChanges();
        }

        // Seed default accounts for Admin, Doctor, and Patient if Users table is empty.
        if (!db.Users.Any())
        {
            db.Users.AddRange(
                new AppUser
                {
                    Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                    FullName = "Quản trị viên phòng khám",
                    Email = "admin@clinic.vn",
                    Phone = "0900000001",
                    PasswordHash = PasswordHasher.Hash("Admin@123"),
                    Role = UserRole.Admin,
                    CreatedAt = DateTime.UtcNow
                },
                new AppUser
                {
                    Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
                    FullName = "BS. CKII Nguyễn Văn An",
                    Email = "bacsi@clinic.vn",
                    Phone = "0900000002",
                    PasswordHash = PasswordHasher.Hash("Doctor@123"),
                    Role = UserRole.Doctor,
                    DoctorId = activeDoctors.FirstOrDefault()?.Id,
                    CreatedAt = DateTime.UtcNow
                },
                new AppUser
                {
                    Id = Guid.Parse("33333333-3333-3333-3333-333333333333"),
                    FullName = "Nguyễn Minh Tuấn",
                    Email = "benhnhan@clinic.vn",
                    Phone = "0912345678",
                    PasswordHash = PasswordHasher.Hash("Patient@123"),
                    Role = UserRole.Patient,
                    CreatedAt = DateTime.UtcNow
                }
            );
            db.SaveChanges();
        }
    }
}
