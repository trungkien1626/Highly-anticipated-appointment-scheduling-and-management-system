var builder = WebApplication.CreateBuilder(args);

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    service = "ClinicQueue.WebClient",
    timestamp = DateTimeOffset.UtcNow
}));

app.Run();
