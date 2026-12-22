using Microsoft.AspNetCore.SignalR;

namespace ClinicQueue.NotificationService.Hubs;

public class QueueHub : Hub
{
    private readonly ILogger<QueueHub> _logger;

    public QueueHub(ILogger<QueueHub> logger)
    {
        _logger = logger;
    }

    public static string GetDoctorGroupName(int doctorId) => $"doctor-{doctorId}";

    public static string GetAppointmentGroupName(Guid appointmentId) => $"appointment-{appointmentId}";

    public async Task JoinDoctorGroup(int doctorId)
    {
        var groupName = GetDoctorGroupName(doctorId);
        await Groups.AddToGroupAsync(Context.ConnectionId, groupName);
        _logger.LogInformation("Connection {ConnectionId} joined group {GroupName}", Context.ConnectionId, groupName);
    }

    public async Task LeaveDoctorGroup(int doctorId)
    {
        var groupName = GetDoctorGroupName(doctorId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName);
        _logger.LogInformation("Connection {ConnectionId} left group {GroupName}", Context.ConnectionId, groupName);
    }

    public async Task JoinAppointmentGroup(Guid appointmentId)
    {
        var groupName = GetAppointmentGroupName(appointmentId);
        await Groups.AddToGroupAsync(Context.ConnectionId, groupName);
        _logger.LogInformation("Connection {ConnectionId} joined group {GroupName}", Context.ConnectionId, groupName);
    }

    public async Task LeaveAppointmentGroup(Guid appointmentId)
    {
        var groupName = GetAppointmentGroupName(appointmentId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName);
        _logger.LogInformation("Connection {ConnectionId} left group {GroupName}", Context.ConnectionId, groupName);
    }

    public override Task OnConnectedAsync()
    {
        _logger.LogInformation("SignalR client connected: {ConnectionId}", Context.ConnectionId);
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (exception is not null)
        {
            _logger.LogWarning(exception, "SignalR client disconnected with error: {ConnectionId}", Context.ConnectionId);
        }
        else
        {
            _logger.LogInformation("SignalR client disconnected: {ConnectionId}", Context.ConnectionId);
        }

        return base.OnDisconnectedAsync(exception);
    }
}
