using ClinicQueue.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace ClinicQueue.Shared.Data;

public class ClinicDbContext : DbContext
{
    public ClinicDbContext(DbContextOptions<ClinicDbContext> options) : base(options)
    {
    }

    public DbSet<Doctor> Doctors => Set<Doctor>();
    public DbSet<TimeSlot> TimeSlots => Set<TimeSlot>();
    public DbSet<Appointment> Appointments => Set<Appointment>();
    public DbSet<DoctorQueueState> DoctorQueueStates => Set<DoctorQueueState>();
    public DbSet<AppUser> Users => Set<AppUser>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Doctor>(entity =>
        {
            entity.ToTable("Doctors");
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Name).IsRequired().HasMaxLength(150);
            entity.Property(d => d.Specialty).IsRequired().HasMaxLength(100);
            entity.Property(d => d.RoomNumber).IsRequired().HasMaxLength(30);
            entity.Property(d => d.IsActive).HasDefaultValue(true);
            entity.HasIndex(d => d.Specialty);
        });

        modelBuilder.Entity<TimeSlot>(entity =>
        {
            entity.ToTable("TimeSlots");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.MaxCapacity).IsRequired();
            entity.Property(t => t.BookedCount).HasDefaultValue(0);
            entity.Property(t => t.IsAvailable).HasDefaultValue(true);

            entity.HasOne(t => t.Doctor)
                .WithMany(d => d.TimeSlots)
                .HasForeignKey(t => t.DoctorId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(t => new { t.DoctorId, t.Date, t.StartTime }).IsUnique();
        });

        modelBuilder.Entity<Appointment>(entity =>
        {
            entity.ToTable("Appointments");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.PatientName).IsRequired().HasMaxLength(150);
            entity.Property(a => a.PatientPhone).IsRequired().HasMaxLength(30);
            entity.Property(a => a.Status)
                .HasConversion<string>()
                .HasMaxLength(30)
                .IsRequired();
            entity.Property(a => a.Notes).HasMaxLength(500);

            entity.HasOne(a => a.Doctor)
                .WithMany(d => d.Appointments)
                .HasForeignKey(a => a.DoctorId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(a => a.TimeSlot)
                .WithMany(t => t.Appointments)
                .HasForeignKey(a => a.TimeSlotId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(a => new { a.DoctorId, a.Status });
            entity.HasIndex(a => new { a.DoctorId, a.QueueNumber });
            entity.HasIndex(a => a.TimeSlotId);
        });

        modelBuilder.Entity<DoctorQueueState>(entity =>
        {
            entity.ToTable("DoctorQueueStates");
            entity.HasKey(q => new { q.DoctorId, q.Date });
            entity.Property(q => q.CurrentServingNumber).HasDefaultValue(0);
            entity.Property(q => q.LastIssuedNumber).HasDefaultValue(0);

            entity.HasOne(q => q.Doctor)
                .WithMany()
                .HasForeignKey(q => q.DoctorId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AppUser>(entity =>
        {
            entity.ToTable("Users");
            entity.HasKey(u => u.Id);
            entity.Property(u => u.FullName).IsRequired().HasMaxLength(150);
            entity.Property(u => u.Email).IsRequired().HasMaxLength(150);
            entity.Property(u => u.Phone).IsRequired().HasMaxLength(30);
            entity.Property(u => u.PasswordHash).IsRequired().HasMaxLength(300);
            entity.Property(u => u.Role)
                .HasConversion<string>()
                .HasMaxLength(30)
                .IsRequired();
            entity.HasIndex(u => u.Email).IsUnique();

            entity.HasOne(u => u.Doctor)
                .WithMany()
                .HasForeignKey(u => u.DoctorId)
                .OnDelete(DeleteBehavior.SetNull);
        });
    }
}
