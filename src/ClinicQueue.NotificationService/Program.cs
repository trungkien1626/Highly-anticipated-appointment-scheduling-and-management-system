using ClinicQueue.NotificationService.Hubs;
using ClinicQueue.NotificationService.Services;
using ClinicQueue.Shared.Messaging;

var builder = WebApplication.CreateBuilder(args);

var allowedOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? ["http://localhost:5000", "http://localhost:5001"];

builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));

builder.Services.AddSignalR();

builder.Services.AddCors(options =>
{
    options.AddPolicy("ClinicQueueCors", policy =>
    {
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

builder.Services.AddHostedService<RabbitMqEventConsumer>();

var app = builder.Build();

app.UseCors("ClinicQueueCors");

app.MapGet("/", () => Results.Ok(new
{
    service = "ClinicQueue.NotificationService",
    status = "Running",
    signalRHub = "/hubs/queue",
    health = "/health",
    timestamp = DateTime.UtcNow
}));

app.MapGet("/health", () => Results.Ok(new
{
    status = "Healthy",
    service = "ClinicQueue.NotificationService",
    timestamp = DateTime.UtcNow
}));

app.MapHub<QueueHub>("/hubs/queue");

app.Run();
