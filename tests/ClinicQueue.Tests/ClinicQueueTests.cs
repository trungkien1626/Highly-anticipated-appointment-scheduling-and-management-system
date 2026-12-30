using ClinicQueue.Shared.Data;
using ClinicQueue.Shared.DTOs;
using ClinicQueue.Shared.Messaging;
using ClinicQueue.Shared.Models;
using ClinicQueue.Shared.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ClinicQueue.Tests;

public class SecurityTests
{
    [Fact]
    public void PasswordHasher_HashesAndVerifiesCorrectPassword()
    {
        var hash = PasswordHasher.Hash("StrongPass@2026");

        Assert.True(PasswordHasher.Verify("StrongPass@2026", hash));
        Assert.False(PasswordHasher.Verify("WrongPass", hash));
        Assert.NotEqual("StrongPass@2026", hash);
    }

    [Fact]
    public void PasswordHasher_UsesUniqueSaltPerHash()
    {
        var hash1 = PasswordHasher.Hash("SamePassword123");
        var hash2 = PasswordHasher.Hash("SamePassword123");

        Assert.NotEqual(hash1, hash2);
        Assert.True(PasswordHasher.Verify("SamePassword123", hash1));
        Assert.True(PasswordHasher.Verify("SamePassword123", hash2));
    }

    [Fact]
    public void SimpleJwtService_CreatesAndValidatesTokenClaims()
    {
        var jwt = new SimpleJwtService("TestSecretKey_AtLeast32CharactersLong!");
        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            Email = "bacsi@clinic.vn",
            FullName = "BS. Nguyễn Văn An",
            Phone = "0900000002",
            Role = UserRole.Doctor,
            DoctorId = 1
        };

        var (token, _) = jwt.CreateToken(user);
        var claims = jwt.ValidateToken(token);

        Assert.NotNull(claims);
        Assert.Equal(user.Id, claims!.UserId);
        Assert.Equal(user.Email, claims.Email);
        Assert.Equal(UserRole.Doctor, claims.Role);
        Assert.Equal(1, claims.DoctorId);
    }

    [Fact]
    public void SimpleJwtService_RejectsTamperedToken()
    {
        var jwt = new SimpleJwtService("TestSecretKey_AtLeast32CharactersLong!");
        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            Email = "patient@clinic.vn",
            FullName = "Bệnh nhân Test",
            Phone = "0912345678",
            Role = UserRole.Patient
        };

        var (token, _) = jwt.CreateToken(user);
        var tampered = token + "x";

        Assert.Null(jwt.ValidateToken(tampered));
    }

    [Fact]
    public void SimpleJwtService_RejectsExpiredToken()
    {
        var jwt = new SimpleJwtService("TestSecretKey_AtLeast32CharactersLong!", TimeSpan.FromSeconds(-5));
        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            Email = "expired@clinic.vn",
            FullName = "Expired User",
            Phone = "0911111111",
            Role = UserRole.Patient
        };

        var (token, _) = jwt.CreateToken(user);

        Assert.Null(jwt.ValidateToken(token));
    }
}

public class DatabaseAndDomainTests
{
    private static (SqliteConnection Connection, ClinicDbContext Db) CreateInMemoryDb()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<ClinicDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new ClinicDbContext(options);
        db.Database.EnsureCreated();
        return (connection, db);
    }

    [Fact]
    public void SeedData_IsIdempotent_AndSeedsSixSlotsPerDoctor()
    {
        var (connection, db) = CreateInMemoryDb();
        using var _ = connection;
        using var __ = db;

        SeedData.Initialize(db);
        SeedData.Initialize(db);

        var today = DateOnly.FromDateTime(DateTime.Now);
        Assert.Equal(3, db.Doctors.Count());
        Assert.Equal(3, db.Users.Count());

        foreach (var doctor in db.Doctors.ToList())
        {
            var slotCount = db.TimeSlots.Count(s => s.DoctorId == doctor.Id && s.Date == today);
            Assert.Equal(6, slotCount);
        }
    }

    [Fact]
    public void TimeSlots_EnforcesUniqueIndex_OnDoctorDateStartTime()
    {
        var (connection, db) = CreateInMemoryDb();
        using var _ = connection;
        using var __ = db;

        SeedData.Initialize(db);
        var existing = db.TimeSlots.First();

        db.TimeSlots.Add(new TimeSlot
        {
            DoctorId = existing.DoctorId,
            Date = existing.Date,
            StartTime = existing.StartTime,
            EndTime = existing.EndTime,
            MaxCapacity = 5,
            BookedCount = 0,
            IsAvailable = true
        });

        Assert.Throws<DbUpdateException>(() => db.SaveChanges());
    }

    [Fact]
    public void TimeSlotDto_RemainingCapacity_NeverNegative()
    {
        var dto = new TimeSlotDto(1, 1, DateOnly.FromDateTime(DateTime.Now),
            new TimeOnly(8, 0), new TimeOnly(9, 0), 5, 7, false);

        Assert.Equal(0, dto.RemainingCapacity);
    }

    [Fact]
    public void RabbitMqTopology_DefinesDeadLetterQueue()
    {
        Assert.Equal("clinic.queue.dlx", RabbitMqTopology.DeadLetterExchange);
        Assert.Equal("queue.number.request.dlq", RabbitMqTopology.NumberRequestDeadLetterQueue);
        Assert.Equal("queue.number.request.dead", RabbitMqTopology.RoutingKeys.NumberRequestDeadLetter);
    }
}
