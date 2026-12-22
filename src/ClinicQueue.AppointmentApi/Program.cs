using System.Text.Json.Serialization;
using ClinicQueue.Shared.Data;
using ClinicQueue.Shared.DTOs;
using ClinicQueue.Shared.Messaging;
using ClinicQueue.Shared.Models;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Data Source=clinicqueue.db";

builder.Services.AddDbContext<ClinicDbContext>(options =>
    options.UseSqlite(connectionString));

builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.AddSingleton<IRabbitMqPublisher, RabbitMqPublisher>();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

var allowedOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? ["http://localhost:5000", "http://localhost:5002"];

builder.Services.AddCors(options =>
{
    options.AddPolicy("ClinicCors", policy =>
    {
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "ClinicQueue Appointment API",
        Version = "v1",
        Description = "API đặt lịch khám và quản lý hàng đợi phòng khám (Đề tài 09)"
    });
});

var app = builder.Build();

// Ensure SQLite database exists and seed initial doctors, slots, and queue states.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
    db.Database.EnsureCreated();
    SeedData.Initialize(db);
}

app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "ClinicQueue Appointment API v1");
    options.RoutePrefix = "swagger";
});

app.UseCors("ClinicCors");

app.MapGet("/health", () => Results.Ok(new
{
    status = "Healthy",
    service = "ClinicQueue.AppointmentApi",
    timestamp = DateTime.UtcNow
}))
.WithName("HealthCheck")
.WithTags("System");

// GET /doctors
app.MapGet("/doctors", async (ClinicDbContext db, CancellationToken ct) =>
{
    var doctors = await db.Doctors
        .AsNoTracking()
        .Where(d => d.IsActive)
        .OrderBy(d => d.Id)
        .Select(d => new DoctorDto(d.Id, d.Name, d.Specialty, d.RoomNumber, d.IsActive))
        .ToListAsync(ct);

    return Results.Ok(doctors);
})
.WithName("GetDoctors")
.WithTags("Doctors");

// GET /doctors/{id}/slots
app.MapGet("/doctors/{id:int}/slots", async (int id, DateOnly? date, ClinicDbContext db, CancellationToken ct) =>
{
    var doctorExists = await db.Doctors
        .AsNoTracking()
        .AnyAsync(d => d.Id == id && d.IsActive, ct);

    if (!doctorExists)
    {
        return Results.NotFound(new { message = $"Không tìm thấy bác sĩ với mã {id}." });
    }

    var targetDate = date ?? DateOnly.FromDateTime(DateTime.Now);

    var slots = await db.TimeSlots
        .AsNoTracking()
        .Where(s => s.DoctorId == id && s.Date == targetDate)
        .OrderBy(s => s.StartTime)
        .Select(s => new TimeSlotDto(
            s.Id,
            s.DoctorId,
            s.Date,
            s.StartTime,
            s.EndTime,
            s.MaxCapacity,
            s.BookedCount,
            s.IsAvailable && s.BookedCount < s.MaxCapacity))
        .ToListAsync(ct);

    return Results.Ok(slots);
})
.WithName("GetDoctorSlots")
.WithTags("Doctors");

// POST /appointments
app.MapPost("/appointments", async (
    CreateAppointmentRequest request,
    ClinicDbContext db,
    IRabbitMqPublisher publisher,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.PatientName) || string.IsNullOrWhiteSpace(request.PatientPhone))
    {
        return Results.BadRequest(new { message = "Họ tên và số điện thoại bệnh nhân là bắt buộc." });
    }

    var doctor = await db.Doctors
        .FirstOrDefaultAsync(d => d.Id == request.DoctorId && d.IsActive, ct);

    if (doctor is null)
    {
        return Results.NotFound(new { message = $"Không tìm thấy bác sĩ với mã {request.DoctorId}." });
    }

    var slot = await db.TimeSlots
        .FirstOrDefaultAsync(s => s.Id == request.TimeSlotId && s.DoctorId == request.DoctorId, ct);

    if (slot is null)
    {
        return Results.NotFound(new { message = $"Không tìm thấy khung giờ {request.TimeSlotId} cho bác sĩ {request.DoctorId}." });
    }

    if (!slot.IsAvailable || slot.BookedCount >= slot.MaxCapacity)
    {
        return Results.Conflict(new { message = "Khung giờ này đã đầy hoặc không còn khả dụng." });
    }

    var now = DateTime.UtcNow;
    var appointment = new Appointment
    {
        Id = Guid.NewGuid(),
        PatientName = request.PatientName.Trim(),
        PatientPhone = request.PatientPhone.Trim(),
        DoctorId = doctor.Id,
        TimeSlotId = slot.Id,
        QueueNumber = null,
        Status = AppointmentStatus.Pending,
        CreatedAt = now,
        UpdatedAt = now,
        Notes = request.Notes?.Trim()
    };

    slot.BookedCount += 1;
    if (slot.BookedCount >= slot.MaxCapacity)
    {
        slot.IsAvailable = false;
    }

    db.Appointments.Add(appointment);
    await db.SaveChangesAsync(ct);

    var queueMessage = new QueueNumberRequestedMessage(
        appointment.Id,
        doctor.Id,
        slot.Id,
        slot.Date,
        appointment.PatientName,
        now);

    try
    {
        await publisher.PublishNumberRequestAsync(queueMessage, ct);
    }
    catch (Exception ex)
    {
        logger.LogWarning(
            ex,
            "RabbitMQ is currently unreachable. Appointment {AppointmentId} was saved with Pending status but queue.number.request was not published.",
            appointment.Id);
    }

    var dto = new AppointmentDto(
        appointment.Id,
        appointment.PatientName,
        appointment.PatientPhone,
        doctor.Id,
        doctor.Name,
        doctor.Specialty,
        doctor.RoomNumber,
        slot.Id,
        slot.Date,
        slot.StartTime,
        slot.EndTime,
        appointment.QueueNumber,
        appointment.Status,
        appointment.CreatedAt,
        appointment.UpdatedAt,
        appointment.Notes);

    return Results.Accepted($"/appointments/{appointment.Id}", dto);
})
.WithName("CreateAppointment")
.WithTags("Appointments");

// GET /appointments/{id}
app.MapGet("/appointments/{id:guid}", async (Guid id, ClinicDbContext db, CancellationToken ct) =>
{
    var appointment = await db.Appointments
        .AsNoTracking()
        .Include(a => a.Doctor)
        .Include(a => a.TimeSlot)
        .FirstOrDefaultAsync(a => a.Id == id, ct);

    if (appointment is null)
    {
        return Results.NotFound(new { message = $"Không tìm thấy lịch hẹn {id}." });
    }

    var dto = new AppointmentDto(
        appointment.Id,
        appointment.PatientName,
        appointment.PatientPhone,
        appointment.DoctorId,
        appointment.Doctor!.Name,
        appointment.Doctor.Specialty,
        appointment.Doctor.RoomNumber,
        appointment.TimeSlotId,
        appointment.TimeSlot!.Date,
        appointment.TimeSlot.StartTime,
        appointment.TimeSlot.EndTime,
        appointment.QueueNumber,
        appointment.Status,
        appointment.CreatedAt,
        appointment.UpdatedAt,
        appointment.Notes);

    return Results.Ok(dto);
})
.WithName("GetAppointmentById")
.WithTags("Appointments");

// DELETE /appointments/{id}
app.MapDelete("/appointments/{id:guid}", async (
    Guid id,
    ClinicDbContext db,
    IRabbitMqPublisher publisher,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var appointment = await db.Appointments
        .Include(a => a.Doctor)
        .Include(a => a.TimeSlot)
        .FirstOrDefaultAsync(a => a.Id == id, ct);

    if (appointment is null)
    {
        return Results.NotFound(new { message = $"Không tìm thấy lịch hẹn {id}." });
    }

    if (appointment.Status == AppointmentStatus.Cancelled)
    {
        return Results.Conflict(new { message = "Lịch hẹn này đã được hủy trước đó." });
    }

    if (appointment.Status == AppointmentStatus.Completed)
    {
        return Results.Conflict(new { message = "Không thể hủy lịch hẹn đã hoàn tất khám." });
    }

    var now = DateTime.UtcNow;
    appointment.Status = AppointmentStatus.Cancelled;
    appointment.UpdatedAt = now;

    if (appointment.TimeSlot!.BookedCount > 0)
    {
        appointment.TimeSlot.BookedCount -= 1;
    }

    appointment.TimeSlot.IsAvailable = appointment.TimeSlot.BookedCount < appointment.TimeSlot.MaxCapacity;

    await db.SaveChangesAsync(ct);

    var cancelledEvent = new AppointmentCancelledEvent(
        appointment.Id,
        appointment.DoctorId,
        appointment.TimeSlotId,
        appointment.TimeSlot.Date,
        appointment.PatientName,
        appointment.QueueNumber,
        now);

    try
    {
        await publisher.PublishEventAsync(
            RabbitMqTopology.RoutingKeys.AppointmentCancelled,
            cancelledEvent,
            ct);
    }
    catch (Exception ex)
    {
        logger.LogWarning(
            ex,
            "RabbitMQ is currently unreachable. Appointment {AppointmentId} was cancelled in DB but appointment.cancelled event was not published.",
            appointment.Id);
    }

    var dto = new AppointmentDto(
        appointment.Id,
        appointment.PatientName,
        appointment.PatientPhone,
        appointment.DoctorId,
        appointment.Doctor!.Name,
        appointment.Doctor.Specialty,
        appointment.Doctor.RoomNumber,
        appointment.TimeSlotId,
        appointment.TimeSlot!.Date,
        appointment.TimeSlot.StartTime,
        appointment.TimeSlot.EndTime,
        appointment.QueueNumber,
        appointment.Status,
        appointment.CreatedAt,
        appointment.UpdatedAt,
        appointment.Notes);

    return Results.Ok(dto);
})
.WithName("CancelAppointment")
.WithTags("Appointments");

// GET /queues/{doctorId}
app.MapGet("/queues/{doctorId:int}", async (int doctorId, DateOnly? date, ClinicDbContext db, CancellationToken ct) =>
{
    var doctor = await db.Doctors
        .AsNoTracking()
        .FirstOrDefaultAsync(d => d.Id == doctorId && d.IsActive, ct);

    if (doctor is null)
    {
        return Results.NotFound(new { message = $"Không tìm thấy bác sĩ với mã {doctorId}." });
    }

    var targetDate = date ?? DateOnly.FromDateTime(DateTime.Now);

    var state = await db.DoctorQueueStates
        .AsNoTracking()
        .FirstOrDefaultAsync(q => q.DoctorId == doctorId && q.Date == targetDate, ct);

    var entries = await db.Appointments
        .AsNoTracking()
        .Include(a => a.TimeSlot)
        .Where(a => a.DoctorId == doctorId
                    && a.TimeSlot!.Date == targetDate
                    && (a.Status == AppointmentStatus.Serving
                        || a.Status == AppointmentStatus.Queued
                        || a.Status == AppointmentStatus.Pending))
        .OrderBy(a => a.Status == AppointmentStatus.Serving ? 0
            : a.Status == AppointmentStatus.Queued ? 1 : 2)
        .ThenBy(a => a.QueueNumber ?? int.MaxValue)
        .ThenBy(a => a.CreatedAt)
        .Select(a => new QueueEntryDto(
            a.Id,
            a.PatientName,
            a.PatientPhone,
            a.QueueNumber,
            a.Status,
            a.TimeSlotId,
            a.TimeSlot!.StartTime,
            a.TimeSlot.EndTime))
        .ToListAsync(ct);

    var totalWaiting = entries.Count(e => e.Status == AppointmentStatus.Queued);

    var result = new QueueStatusDto(
        doctor.Id,
        doctor.Name,
        doctor.Specialty,
        doctor.RoomNumber,
        targetDate,
        state?.CurrentServingNumber ?? 0,
        state?.LastIssuedNumber ?? 0,
        totalWaiting,
        entries,
        state?.UpdatedAt ?? DateTime.UtcNow);

    return Results.Ok(result);
})
.WithName("GetDoctorQueue")
.WithTags("Queues");

// POST /queues/{doctorId}/next
app.MapPost("/queues/{doctorId:int}/next", async (
    int doctorId,
    DateOnly? date,
    ClinicDbContext db,
    IRabbitMqPublisher publisher,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var doctor = await db.Doctors
        .AsNoTracking()
        .FirstOrDefaultAsync(d => d.Id == doctorId && d.IsActive, ct);

    if (doctor is null)
    {
        return Results.NotFound(new { message = $"Không tìm thấy bác sĩ với mã {doctorId}." });
    }

    var targetDate = date ?? DateOnly.FromDateTime(DateTime.Now);
    var now = DateTime.UtcNow;

    var state = await db.DoctorQueueStates
        .FirstOrDefaultAsync(q => q.DoctorId == doctorId && q.Date == targetDate, ct);

    if (state is null)
    {
        state = new DoctorQueueState
        {
            DoctorId = doctorId,
            Date = targetDate,
            CurrentServingNumber = 0,
            LastIssuedNumber = 0,
            UpdatedAt = now
        };
        db.DoctorQueueStates.Add(state);
    }

    var currentServing = await db.Appointments
        .Include(a => a.TimeSlot)
        .Where(a => a.DoctorId == doctorId
                    && a.TimeSlot!.Date == targetDate
                    && a.Status == AppointmentStatus.Serving)
        .ToListAsync(ct);

    foreach (var serving in currentServing)
    {
        serving.Status = AppointmentStatus.Completed;
        serving.UpdatedAt = now;
    }

    var nextAppointment = await db.Appointments
        .Include(a => a.TimeSlot)
        .Where(a => a.DoctorId == doctorId
                    && a.TimeSlot!.Date == targetDate
                    && a.Status == AppointmentStatus.Queued
                    && a.QueueNumber.HasValue)
        .OrderBy(a => a.QueueNumber)
        .ThenBy(a => a.CreatedAt)
        .FirstOrDefaultAsync(ct);

    if (nextAppointment is not null)
    {
        nextAppointment.Status = AppointmentStatus.Serving;
        nextAppointment.UpdatedAt = now;
        state.CurrentServingNumber = nextAppointment.QueueNumber!.Value;
    }
    else
    {
        state.CurrentServingNumber = 0;
    }

    state.UpdatedAt = now;
    await db.SaveChangesAsync(ct);

    var entries = await db.Appointments
        .AsNoTracking()
        .Include(a => a.TimeSlot)
        .Where(a => a.DoctorId == doctorId
                    && a.TimeSlot!.Date == targetDate
                    && (a.Status == AppointmentStatus.Serving
                        || a.Status == AppointmentStatus.Queued
                        || a.Status == AppointmentStatus.Pending))
        .OrderBy(a => a.Status == AppointmentStatus.Serving ? 0
            : a.Status == AppointmentStatus.Queued ? 1 : 2)
        .ThenBy(a => a.QueueNumber ?? int.MaxValue)
        .ThenBy(a => a.CreatedAt)
        .Select(a => new QueueEntryDto(
            a.Id,
            a.PatientName,
            a.PatientPhone,
            a.QueueNumber,
            a.Status,
            a.TimeSlotId,
            a.TimeSlot!.StartTime,
            a.TimeSlot.EndTime))
        .ToListAsync(ct);

    var totalWaiting = entries.Count(e => e.Status == AppointmentStatus.Queued);

    var servingChangedEvent = new CurrentServingChangedEvent(
        doctorId,
        targetDate,
        state.CurrentServingNumber,
        nextAppointment?.Id,
        nextAppointment?.PatientName,
        totalWaiting,
        now);

    try
    {
        await publisher.PublishEventAsync(
            RabbitMqTopology.RoutingKeys.QueueServingChanged,
            servingChangedEvent,
            ct);
    }
    catch (Exception ex)
    {
        logger.LogWarning(
            ex,
            "RabbitMQ is currently unreachable. Queue state for doctor {DoctorId} updated in DB but queue.serving.changed event was not published.",
            doctorId);
    }

    var result = new QueueStatusDto(
        doctor.Id,
        doctor.Name,
        doctor.Specialty,
        doctor.RoomNumber,
        targetDate,
        state.CurrentServingNumber,
        state.LastIssuedNumber,
        totalWaiting,
        entries,
        state.UpdatedAt);

    return Results.Ok(result);
})
.WithName("CallNextQueueNumber")
.WithTags("Queues");

app.Run();
