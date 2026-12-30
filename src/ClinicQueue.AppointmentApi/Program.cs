using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ClinicQueue.Shared.Data;
using ClinicQueue.Shared.DTOs;
using ClinicQueue.Shared.Messaging;
using ClinicQueue.Shared.Models;
using ClinicQueue.Shared.Security;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Data Source=clinicqueue.db";

builder.Services.AddDbContext<ClinicDbContext>(options =>
    options.UseSqlite(connectionString));

builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.AddSingleton<IRabbitMqPublisher, RabbitMqPublisher>();

var jwtSecret = builder.Configuration["Jwt:Secret"]
    ?? Environment.GetEnvironmentVariable("JWT_SECRET")
    ?? "ClinicQueue_LocalDev_SecretKey_2026_ChangeInProd!";
builder.Services.AddSingleton(new SimpleJwtService(jwtSecret));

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

builder.Services.AddProblemDetails();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "ClinicQueue Enterprise Appointment API",
        Version = "v2",
        Description = "Hệ thống đặt lịch khám, quản lý hàng đợi thời gian thực & thống kê phòng khám (Đề tài 09)"
    });
});

var app = builder.Build();

// Global RFC 7807 error handling (never leaks stack traces to clients).
app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var exceptionFeature = context.Features.Get<IExceptionHandlerFeature>();
        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
        if (exceptionFeature?.Error is not null)
        {
            logger.LogError(exceptionFeature.Error, "Unhandled exception on {Method} {Path}",
                context.Request.Method, context.Request.Path);
        }

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(new
        {
            type = "https://tools.ietf.org/html/rfc7231#section-6.6.1",
            title = "Đã xảy ra lỗi hệ thống",
            status = 500,
            message = "Hệ thống đang bận hoặc gặp sự cố nội bộ. Vui lòng thử lại sau."
        });
    });
});

// Ensure SQLite database exists, enable WAL mode for API/Worker concurrency, ensure Users table exists, and seed initial data.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
    db.Database.EnsureCreated();
    db.Database.ExecuteSqlRaw("""
        PRAGMA journal_mode=WAL;
        PRAGMA busy_timeout=5000;
        CREATE TABLE IF NOT EXISTS "Users" (
            "Id" TEXT NOT NULL CONSTRAINT "PK_Users" PRIMARY KEY,
            "FullName" TEXT NOT NULL,
            "Email" TEXT NOT NULL,
            "Phone" TEXT NOT NULL,
            "PasswordHash" TEXT NOT NULL,
            "Role" TEXT NOT NULL,
            "DoctorId" INTEGER NULL,
            "CreatedAt" TEXT NOT NULL,
            CONSTRAINT "FK_Users_Doctors_DoctorId" FOREIGN KEY ("DoctorId") REFERENCES "Doctors" ("Id") ON DELETE SET NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_Users_Email" ON "Users" ("Email");
        DELETE FROM "TimeSlots"
        WHERE "Id" NOT IN (
            SELECT MIN("Id") FROM "TimeSlots" GROUP BY "DoctorId", "Date", "StartTime"
        )
        AND "BookedCount" = 0
        AND NOT EXISTS (SELECT 1 FROM "Appointments" a WHERE a."TimeSlotId" = "TimeSlots"."Id");
        DROP INDEX IF EXISTS "IX_TimeSlots_DoctorId_Date_StartTime";
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_TimeSlots_DoctorId_Date_StartTime"
            ON "TimeSlots" ("DoctorId", "Date", "StartTime");
        """);
    SeedData.Initialize(db);
}

app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "ClinicQueue Enterprise API v2");
    options.RoutePrefix = "swagger";
});

app.UseCors("ClinicCors");

// ===================== AUTHENTICATION =====================

app.MapPost("/auth/register", async (
    RegisterRequest request,
    ClinicDbContext db,
    SimpleJwtService jwt,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.FullName) ||
        string.IsNullOrWhiteSpace(request.Email) ||
        string.IsNullOrWhiteSpace(request.Phone) ||
        string.IsNullOrWhiteSpace(request.Password))
    {
        return Results.BadRequest(new { message = "Vui lòng nhập đầy đủ họ tên, email, số điện thoại và mật khẩu." });
    }

    if (request.Password.Length < 6)
    {
        return Results.BadRequest(new { message = "Mật khẩu phải có ít nhất 6 ký tự." });
    }

    var normalizedEmail = request.Email.Trim().ToLowerInvariant();
    var normalizedPhone = request.Phone.Trim();
    if (!Regex.IsMatch(normalizedPhone, @"^[0-9+\-\s]{8,18}$"))
    {
        return Results.BadRequest(new { message = "Số điện thoại không hợp lệ (cần 8-15 chữ số)." });
    }

    var exists = await db.Users.AnyAsync(u => u.Email.ToLower() == normalizedEmail, ct);
    if (exists)
    {
        return Results.Conflict(new { message = "Email này đã được đăng ký. Vui lòng đăng nhập hoặc dùng email khác." });
    }

    var user = new AppUser
    {
        Id = Guid.NewGuid(),
        FullName = request.FullName.Trim(),
        Email = normalizedEmail,
        Phone = normalizedPhone,
        PasswordHash = PasswordHasher.Hash(request.Password),
        Role = UserRole.Patient,
        CreatedAt = DateTime.UtcNow
    };

    db.Users.Add(user);
    await db.SaveChangesAsync(ct);

    var (token, expiresAt) = jwt.CreateToken(user);
    return Results.Created($"/auth/me", new AuthResponse(token, expiresAt, MapUserDto(user)));
})
.WithName("Register")
.WithTags("Auth");

app.MapPost("/auth/login", async (
    LoginRequest request,
    ClinicDbContext db,
    SimpleJwtService jwt,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password))
    {
        return Results.BadRequest(new { message = "Vui lòng nhập email và mật khẩu." });
    }

    var normalizedEmail = request.Email.Trim().ToLowerInvariant();
    var user = await db.Users.FirstOrDefaultAsync(u => u.Email.ToLower() == normalizedEmail, ct);
    if (user is null || !PasswordHasher.Verify(request.Password, user.PasswordHash))
    {
        return Results.Json(new { message = "Email hoặc mật khẩu không đúng." }, statusCode: StatusCodes.Status401Unauthorized);
    }

    var (token, expiresAt) = jwt.CreateToken(user);
    return Results.Ok(new AuthResponse(token, expiresAt, MapUserDto(user)));
})
.WithName("Login")
.WithTags("Auth");

app.MapGet("/auth/me", async (
    HttpContext ctx,
    ClinicDbContext db,
    SimpleJwtService jwt,
    CancellationToken ct) =>
{
    var claims = GetAuthenticatedClaims(ctx, jwt);
    if (claims is null)
    {
        return Results.Unauthorized();
    }

    var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == claims.UserId, ct);
    return user is null ? Results.Unauthorized() : Results.Ok(MapUserDto(user));
})
.WithName("GetCurrentUser")
.WithTags("Auth");

app.MapPost("/auth/logout", () => Results.Ok(new { message = "Đã đăng xuất." }))
    .WithName("Logout")
    .WithTags("Auth");

// ===================== SYSTEM =====================

app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

app.MapGet("/health", async (ClinicDbContext db, CancellationToken ct) =>
{
    var canConnectDb = await db.Database.CanConnectAsync(ct);
    return Results.Ok(new
    {
        status = canConnectDb ? "Healthy" : "Degraded",
        service = "ClinicQueue.AppointmentApi",
        database = canConnectDb ? "Connected" : "Disconnected",
        timestamp = DateTime.UtcNow
    });
})
.WithName("HealthCheck")
.WithTags("System");

// ===================== DOCTORS & SLOTS =====================

app.MapGet("/doctors", async (bool? includeInactive, ClinicDbContext db, CancellationToken ct) =>
{
    var query = db.Doctors.AsNoTracking();
    if (includeInactive != true)
    {
        query = query.Where(d => d.IsActive);
    }

    var doctors = await query
        .OrderBy(d => d.Id)
        .Select(d => new DoctorDto(d.Id, d.Name, d.Specialty, d.RoomNumber, d.IsActive))
        .ToListAsync(ct);

    return Results.Ok(doctors);
})
.WithName("GetDoctors")
.WithTags("Doctors");

app.MapPost("/doctors", async (
    HttpContext ctx,
    SimpleJwtService jwt,
    CreateDoctorRequest request,
    ClinicDbContext db,
    CancellationToken ct) =>
{
    var authError = RequireRoles(ctx, jwt, UserRole.Admin);
    if (authError is not null) return authError;
    if (string.IsNullOrWhiteSpace(request.Name) ||
        string.IsNullOrWhiteSpace(request.Specialty) ||
        string.IsNullOrWhiteSpace(request.RoomNumber))
    {
        return Results.BadRequest(new { message = "Tên bác sĩ, chuyên khoa và số phòng là bắt buộc." });
    }

    var room = request.RoomNumber.Trim().ToUpperInvariant();
    var duplicateRoom = await db.Doctors
        .AnyAsync(d => d.RoomNumber.ToUpper() == room && d.IsActive, ct);
    if (duplicateRoom)
    {
        return Results.Conflict(new { message = $"Phòng khám {room} đã được gán cho bác sĩ khác." });
    }

    var doctor = new Doctor
    {
        Name = request.Name.Trim(),
        Specialty = request.Specialty.Trim(),
        RoomNumber = room,
        IsActive = true
    };
    db.Doctors.Add(doctor);
    await db.SaveChangesAsync(ct);

    if (request.GenerateDefaultSlotsToday)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var defaultWindows = new (TimeOnly Start, TimeOnly End)[]
        {
            (new TimeOnly(8, 0), new TimeOnly(9, 0)),
            (new TimeOnly(9, 0), new TimeOnly(10, 0)),
            (new TimeOnly(10, 0), new TimeOnly(11, 0)),
            (new TimeOnly(13, 30), new TimeOnly(14, 30)),
            (new TimeOnly(14, 30), new TimeOnly(15, 30)),
            (new TimeOnly(15, 30), new TimeOnly(16, 30))
        };

        foreach (var (start, end) in defaultWindows)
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

        db.DoctorQueueStates.Add(new DoctorQueueState
        {
            DoctorId = doctor.Id,
            Date = today,
            CurrentServingNumber = 0,
            LastIssuedNumber = 0,
            UpdatedAt = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);
    }

    return Results.Created($"/doctors/{doctor.Id}",
        new DoctorDto(doctor.Id, doctor.Name, doctor.Specialty, doctor.RoomNumber, doctor.IsActive));
})
.WithName("CreateDoctor")
.WithTags("Doctors");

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

app.MapPost("/doctors/{id:int}/slots", async (
    int id,
    HttpContext ctx,
    SimpleJwtService jwt,
    CreateTimeSlotRequest request,
    ClinicDbContext db,
    CancellationToken ct) =>
{
    var authError = RequireRoles(ctx, jwt, UserRole.Admin);
    if (authError is not null) return authError;
    var doctorExists = await db.Doctors.AnyAsync(d => d.Id == id && d.IsActive, ct);
    if (!doctorExists)
    {
        return Results.NotFound(new { message = $"Không tìm thấy bác sĩ với mã {id}." });
    }

    if (request.EndTime <= request.StartTime)
    {
        return Results.BadRequest(new { message = "Giờ kết thúc phải lớn hơn giờ bắt đầu." });
    }

    if (request.MaxCapacity < 1 || request.MaxCapacity > 100)
    {
        return Results.BadRequest(new { message = "Sức chứa khung giờ phải từ 1 đến 100." });
    }

    var overlaps = await db.TimeSlots.AnyAsync(s =>
        s.DoctorId == id &&
        s.Date == request.Date &&
        s.StartTime < request.EndTime &&
        request.StartTime < s.EndTime, ct);

    if (overlaps)
    {
        return Results.Conflict(new { message = "Khung giờ này bị trùng với khung giờ đã tồn tại." });
    }

    var slot = new TimeSlot
    {
        DoctorId = id,
        Date = request.Date,
        StartTime = request.StartTime,
        EndTime = request.EndTime,
        MaxCapacity = request.MaxCapacity,
        BookedCount = 0,
        IsAvailable = true
    };
    db.TimeSlots.Add(slot);
    await db.SaveChangesAsync(ct);

    return Results.Created($"/doctors/{id}/slots",
        new TimeSlotDto(slot.Id, slot.DoctorId, slot.Date, slot.StartTime, slot.EndTime, slot.MaxCapacity, slot.BookedCount, slot.IsAvailable));
})
.WithName("CreateDoctorSlot")
.WithTags("Doctors");

// ===================== APPOINTMENTS =====================

app.MapGet("/appointments", async (
    HttpContext ctx,
    SimpleJwtService jwt,
    int? doctorId,
    AppointmentStatus? status,
    DateOnly? date,
    string? search,
    int? page,
    int? pageSize,
    ClinicDbContext db,
    CancellationToken ct) =>
{
    var authError = RequireRoles(ctx, jwt, UserRole.Doctor, UserRole.Admin);
    if (authError is not null) return authError;
    var currentPage = Math.Max(1, page ?? 1);
    var size = Math.Clamp(pageSize ?? 20, 1, 100);

    var query = db.Appointments
        .AsNoTracking()
        .Include(a => a.Doctor)
        .Include(a => a.TimeSlot)
        .AsQueryable();

    if (doctorId.HasValue)
    {
        query = query.Where(a => a.DoctorId == doctorId.Value);
    }

    if (status.HasValue)
    {
        query = query.Where(a => a.Status == status.Value);
    }

    if (date.HasValue)
    {
        query = query.Where(a => a.TimeSlot!.Date == date.Value);
    }

    if (!string.IsNullOrWhiteSpace(search))
    {
        var term = search.Trim().ToLower();
        query = query.Where(a =>
            a.PatientName.ToLower().Contains(term) ||
            a.PatientPhone.ToLower().Contains(term) ||
            a.Id.ToString().ToLower().Contains(term));
    }

    var totalCount = await query.CountAsync(ct);

    var items = await query
        .OrderByDescending(a => a.CreatedAt)
        .Skip((currentPage - 1) * size)
        .Take(size)
        .Select(a => new AppointmentDto(
            a.Id,
            a.PatientName,
            a.PatientPhone,
            a.DoctorId,
            a.Doctor!.Name,
            a.Doctor.Specialty,
            a.Doctor.RoomNumber,
            a.TimeSlotId,
            a.TimeSlot!.Date,
            a.TimeSlot.StartTime,
            a.TimeSlot.EndTime,
            a.QueueNumber,
            a.Status,
            a.CreatedAt,
            a.UpdatedAt,
            a.Notes))
        .ToListAsync(ct);

    return Results.Ok(new PagedResultDto<AppointmentDto>(items, totalCount, currentPage, size));
})
.WithName("ListAppointments")
.WithTags("Appointments");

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

    var normalizedPhone = request.PatientPhone.Trim();
    if (!Regex.IsMatch(normalizedPhone, @"^[0-9+\-\s]{8,18}$"))
    {
        return Results.BadRequest(new { message = "Số điện thoại không hợp lệ (cần 8-15 chữ số)." });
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
        PatientPhone = normalizedPhone,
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

    return Results.Accepted($"/appointments/{appointment.Id}", MapAppointmentDto(appointment, doctor, slot));
})
.WithName("CreateAppointment")
.WithTags("Appointments");

app.MapGet("/appointments/my", async (
    HttpContext ctx,
    ClinicDbContext db,
    SimpleJwtService jwt,
    CancellationToken ct) =>
{
    var claims = GetAuthenticatedClaims(ctx, jwt);
    if (claims is null)
    {
        return Results.Unauthorized();
    }

    var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == claims.UserId, ct);
    if (user is null)
    {
        return Results.Unauthorized();
    }

    var items = await db.Appointments
        .AsNoTracking()
        .Include(a => a.Doctor)
        .Include(a => a.TimeSlot)
        .Where(a => a.PatientPhone == user.Phone)
        .OrderByDescending(a => a.CreatedAt)
        .Take(50)
        .Select(a => new AppointmentDto(
            a.Id,
            a.PatientName,
            a.PatientPhone,
            a.DoctorId,
            a.Doctor!.Name,
            a.Doctor.Specialty,
            a.Doctor.RoomNumber,
            a.TimeSlotId,
            a.TimeSlot!.Date,
            a.TimeSlot.StartTime,
            a.TimeSlot.EndTime,
            a.QueueNumber,
            a.Status,
            a.CreatedAt,
            a.UpdatedAt,
            a.Notes))
        .ToListAsync(ct);

    return Results.Ok(items);
})
.WithName("GetMyAppointments")
.WithTags("Appointments");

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

    return Results.Ok(MapAppointmentDto(appointment, appointment.Doctor!, appointment.TimeSlot!));
})
.WithName("GetAppointmentById")
.WithTags("Appointments");

app.MapPost("/appointments/{id:guid}/retry-queue", async (
    Guid id,
    HttpContext ctx,
    SimpleJwtService jwt,
    ClinicDbContext db,
    IRabbitMqPublisher publisher,
    CancellationToken ct) =>
{
    var authError = RequireRoles(ctx, jwt, UserRole.Doctor, UserRole.Admin);
    if (authError is not null) return authError;
    var appointment = await db.Appointments
        .Include(a => a.Doctor)
        .Include(a => a.TimeSlot)
        .FirstOrDefaultAsync(a => a.Id == id, ct);

    if (appointment is null)
    {
        return Results.NotFound(new { message = $"Không tìm thấy lịch hẹn {id}." });
    }

    if (appointment.Status != AppointmentStatus.Pending)
    {
        return Results.Conflict(new { message = $"Chỉ có thể gửi lại yêu cầu cấp số cho lịch hẹn đang ở trạng thái Pending (hiện tại: {appointment.Status})." });
    }

    var queueMessage = new QueueNumberRequestedMessage(
        appointment.Id,
        appointment.DoctorId,
        appointment.TimeSlotId,
        appointment.TimeSlot!.Date,
        appointment.PatientName,
        DateTime.UtcNow);

    await publisher.PublishNumberRequestAsync(queueMessage, ct);

    return Results.Accepted($"/appointments/{appointment.Id}",
        MapAppointmentDto(appointment, appointment.Doctor!, appointment.TimeSlot!));
})
.WithName("RetryQueueNumberRequest")
.WithTags("Appointments");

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

    return Results.Ok(MapAppointmentDto(appointment, appointment.Doctor!, appointment.TimeSlot!));
})
.WithName("CancelAppointment")
.WithTags("Appointments");

// ===================== QUEUES =====================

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
    var result = await BuildQueueStatusAsync(db, doctor, targetDate, ct);
    return Results.Ok(result);
})
.WithName("GetDoctorQueue")
.WithTags("Queues");

app.MapPost("/queues/{doctorId:int}/next", async (
    int doctorId,
    DateOnly? date,
    HttpContext ctx,
    SimpleJwtService jwt,
    ClinicDbContext db,
    IRabbitMqPublisher publisher,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var authError = RequireRoles(ctx, jwt, UserRole.Doctor, UserRole.Admin);
    if (authError is not null) return authError;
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

    var result = await BuildQueueStatusAsync(db, doctor, targetDate, ct);

    await TryPublishServingChangedAsync(
        publisher, logger, doctorId, targetDate, state.CurrentServingNumber,
        nextAppointment?.Id, nextAppointment?.PatientName, result.TotalWaiting, now, ct);

    return Results.Ok(result);
})
.WithName("CallNextQueueNumber")
.WithTags("Queues");

app.MapPost("/queues/{doctorId:int}/complete", async (
    int doctorId,
    DateOnly? date,
    HttpContext ctx,
    SimpleJwtService jwt,
    ClinicDbContext db,
    IRabbitMqPublisher publisher,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var authError = RequireRoles(ctx, jwt, UserRole.Doctor, UserRole.Admin);
    if (authError is not null) return authError;
    var doctor = await db.Doctors
        .AsNoTracking()
        .FirstOrDefaultAsync(d => d.Id == doctorId && d.IsActive, ct);

    if (doctor is null)
    {
        return Results.NotFound(new { message = $"Không tìm thấy bác sĩ với mã {doctorId}." });
    }

    var targetDate = date ?? DateOnly.FromDateTime(DateTime.Now);
    var now = DateTime.UtcNow;

    var currentServing = await db.Appointments
        .Include(a => a.TimeSlot)
        .Where(a => a.DoctorId == doctorId
                    && a.TimeSlot!.Date == targetDate
                    && a.Status == AppointmentStatus.Serving)
        .ToListAsync(ct);

    if (currentServing.Count == 0)
    {
        return Results.Conflict(new { message = "Hiện không có bệnh nhân nào đang được phục vụ." });
    }

    foreach (var serving in currentServing)
    {
        serving.Status = AppointmentStatus.Completed;
        serving.UpdatedAt = now;
    }

    var state = await db.DoctorQueueStates
        .FirstOrDefaultAsync(q => q.DoctorId == doctorId && q.Date == targetDate, ct);
    if (state is not null)
    {
        state.CurrentServingNumber = 0;
        state.UpdatedAt = now;
    }

    await db.SaveChangesAsync(ct);

    var result = await BuildQueueStatusAsync(db, doctor, targetDate, ct);
    await TryPublishServingChangedAsync(
        publisher, logger, doctorId, targetDate, 0, null, null, result.TotalWaiting, now, ct);

    return Results.Ok(result);
})
.WithName("CompleteCurrentServing")
.WithTags("Queues");

app.MapPost("/queues/{doctorId:int}/recall", async (
    int doctorId,
    DateOnly? date,
    HttpContext ctx,
    SimpleJwtService jwt,
    ClinicDbContext db,
    IRabbitMqPublisher publisher,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var authError = RequireRoles(ctx, jwt, UserRole.Doctor, UserRole.Admin);
    if (authError is not null) return authError;
    var doctor = await db.Doctors
        .AsNoTracking()
        .FirstOrDefaultAsync(d => d.Id == doctorId && d.IsActive, ct);

    if (doctor is null)
    {
        return Results.NotFound(new { message = $"Không tìm thấy bác sĩ với mã {doctorId}." });
    }

    var targetDate = date ?? DateOnly.FromDateTime(DateTime.Now);
    var current = await db.Appointments
        .AsNoTracking()
        .Include(a => a.TimeSlot)
        .Where(a => a.DoctorId == doctorId
                    && a.TimeSlot!.Date == targetDate
                    && a.Status == AppointmentStatus.Serving)
        .FirstOrDefaultAsync(ct);

    if (current is null || !current.QueueNumber.HasValue)
    {
        return Results.Conflict(new { message = "Hiện không có số nào đang phục vụ để gọi lại." });
    }

    var result = await BuildQueueStatusAsync(db, doctor, targetDate, ct);
    await TryPublishServingChangedAsync(
        publisher, logger, doctorId, targetDate, current.QueueNumber.Value,
        current.Id, current.PatientName, result.TotalWaiting, DateTime.UtcNow, ct);

    return Results.Ok(result);
})
.WithName("RecallCurrentServing")
.WithTags("Queues");

// ===================== STATS & REPORTING =====================

app.MapGet("/stats/overview", async (
    HttpContext ctx,
    SimpleJwtService jwt,
    DateOnly? date,
    ClinicDbContext db,
    CancellationToken ct) =>
{
    var authError = RequireRoles(ctx, jwt, UserRole.Admin);
    if (authError is not null) return authError;
    var targetDate = date ?? DateOnly.FromDateTime(DateTime.Now);

    var doctors = await db.Doctors
        .AsNoTracking()
        .Where(d => d.IsActive)
        .OrderBy(d => d.Id)
        .ToListAsync(ct);

    var appointments = await db.Appointments
        .AsNoTracking()
        .Include(a => a.TimeSlot)
        .Where(a => a.TimeSlot!.Date == targetDate)
        .ToListAsync(ct);

    var slots = await db.TimeSlots
        .AsNoTracking()
        .Where(s => s.Date == targetDate)
        .ToListAsync(ct);

    var states = await db.DoctorQueueStates
        .AsNoTracking()
        .Where(q => q.Date == targetDate)
        .ToListAsync(ct);

    var doctorStats = doctors.Select(doc =>
    {
        var docApps = appointments.Where(a => a.DoctorId == doc.Id).ToList();
        var docSlots = slots.Where(s => s.DoctorId == doc.Id).ToList();
        var docState = states.FirstOrDefault(q => q.DoctorId == doc.Id);

        return new DoctorStatsDto(
            doc.Id,
            doc.Name,
            doc.Specialty,
            doc.RoomNumber,
            docApps.Count,
            docApps.Count(a => a.Status == AppointmentStatus.Pending),
            docApps.Count(a => a.Status == AppointmentStatus.Queued),
            docApps.Count(a => a.Status == AppointmentStatus.Serving),
            docApps.Count(a => a.Status == AppointmentStatus.Completed),
            docApps.Count(a => a.Status == AppointmentStatus.Cancelled),
            docSlots.Sum(s => s.MaxCapacity),
            docSlots.Sum(s => s.BookedCount),
            docState?.CurrentServingNumber ?? 0,
            docState?.LastIssuedNumber ?? 0);
    }).ToList();

    var overview = new DashboardOverviewDto(
        targetDate,
        doctors.Count,
        doctorStats.Sum(s => s.TotalAppointments),
        doctorStats.Sum(s => s.PendingCount),
        doctorStats.Sum(s => s.QueuedCount),
        doctorStats.Sum(s => s.ServingCount),
        doctorStats.Sum(s => s.CompletedCount),
        doctorStats.Sum(s => s.CancelledCount),
        doctorStats.Sum(s => s.TotalSlotCapacity),
        doctorStats.Sum(s => s.TotalBookedSlots),
        doctorStats,
        DateTime.UtcNow);

    return Results.Ok(overview);
})
.WithName("GetStatsOverview")
.WithTags("Stats");

app.Run();

// ===================== HELPERS =====================

static UserDto MapUserDto(AppUser u) => new(
    u.Id,
    u.FullName,
    u.Email,
    u.Phone,
    u.Role,
    u.DoctorId);

static AuthTokenClaims? GetAuthenticatedClaims(HttpContext ctx, SimpleJwtService jwt)
{
    var authHeader = ctx.Request.Headers.Authorization.FirstOrDefault();
    if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        return null;
    }

    var token = authHeader["Bearer ".Length..].Trim();
    return jwt.ValidateToken(token);
}

static IResult? RequireRoles(HttpContext ctx, SimpleJwtService jwt, params UserRole[] allowedRoles)
{
    var claims = GetAuthenticatedClaims(ctx, jwt);
    if (claims is null)
    {
        return Results.Json(
            new { message = "Vui lòng đăng nhập để thực hiện thao tác này." },
            statusCode: StatusCodes.Status401Unauthorized);
    }

    if (allowedRoles.Length > 0 && !allowedRoles.Contains(claims.Role))
    {
        return Results.Json(
            new { message = "Bạn không có quyền thực hiện thao tác này." },
            statusCode: StatusCodes.Status403Forbidden);
    }

    return null;
}

static AppointmentDto MapAppointmentDto(Appointment a, Doctor d, TimeSlot s) => new(
    a.Id,
    a.PatientName,
    a.PatientPhone,
    d.Id,
    d.Name,
    d.Specialty,
    d.RoomNumber,
    s.Id,
    s.Date,
    s.StartTime,
    s.EndTime,
    a.QueueNumber,
    a.Status,
    a.CreatedAt,
    a.UpdatedAt,
    a.Notes);

static async Task<QueueStatusDto> BuildQueueStatusAsync(
    ClinicDbContext db,
    Doctor doctor,
    DateOnly targetDate,
    CancellationToken ct)
{
    var state = await db.DoctorQueueStates
        .AsNoTracking()
        .FirstOrDefaultAsync(q => q.DoctorId == doctor.Id && q.Date == targetDate, ct);

    var entries = await db.Appointments
        .AsNoTracking()
        .Include(a => a.TimeSlot)
        .Where(a => a.DoctorId == doctor.Id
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
            a.TimeSlot.EndTime,
            a.Notes))
        .ToListAsync(ct);

    var totalWaiting = entries.Count(e => e.Status == AppointmentStatus.Queued);

    return new QueueStatusDto(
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
}

static async Task TryPublishServingChangedAsync(
    IRabbitMqPublisher publisher,
    ILogger<Program> logger,
    int doctorId,
    DateOnly targetDate,
    int currentServingNumber,
    Guid? currentAppointmentId,
    string? currentPatientName,
    int totalWaiting,
    DateTime changedAt,
    CancellationToken ct)
{
    var evt = new CurrentServingChangedEvent(
        doctorId,
        targetDate,
        currentServingNumber,
        currentAppointmentId,
        currentPatientName,
        totalWaiting,
        changedAt);

    try
    {
        await publisher.PublishEventAsync(
            RabbitMqTopology.RoutingKeys.QueueServingChanged,
            evt,
            ct);
    }
    catch (Exception ex)
    {
        logger.LogWarning(
            ex,
            "RabbitMQ is currently unreachable. Queue state for doctor {DoctorId} updated in DB but queue.serving.changed event was not published.",
            doctorId);
    }
}
