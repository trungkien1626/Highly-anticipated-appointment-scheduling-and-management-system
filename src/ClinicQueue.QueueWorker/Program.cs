using ClinicQueue.QueueWorker;
using ClinicQueue.Shared.Data;
using ClinicQueue.Shared.Messaging;
using Microsoft.EntityFrameworkCore;

var builder = Host.CreateApplicationBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Data Source=clinicqueue.db";

builder.Services.AddDbContext<ClinicDbContext>(options =>
    options.UseSqlite(connectionString));

builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));

builder.Services.AddHostedService<QueueNumberWorker>();

var host = builder.Build();

using (var scope = host.Services.CreateScope())
{
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
    try
    {
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;");
        // Seeding is owned exclusively by AppointmentApi to avoid concurrent duplicate inserts at startup.
        logger.LogInformation("SQLite database ready using connection string '{ConnectionString}'.", connectionString);
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "Database initialization warning at startup; worker will continue and retry when processing messages.");
    }
}

await host.RunAsync();
