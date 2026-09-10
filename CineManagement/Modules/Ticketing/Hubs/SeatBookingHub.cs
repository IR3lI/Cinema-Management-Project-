using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace CineManagement.Hubs;

/// <summary>
/// SignalR Hub quản lý kết nối WebSocket theo từng suất chiếu (Showtime Group).
/// Phát sóng sự kiện SeatStatusChanged thời gian thực khi khách hàng hoặc nhân viên quầy giữ/nhả/mua ghế.
/// </summary>
[Authorize]
public class SeatBookingHub : Hub
{
    public static string GetShowtimeGroup(int showtimeId) => $"showtime_{showtimeId}";

    public async Task JoinShowtimeGroup(int showtimeId)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, GetShowtimeGroup(showtimeId));
    }

    public async Task LeaveShowtimeGroup(int showtimeId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, GetShowtimeGroup(showtimeId));
    }
}

public sealed record SeatStatusBroadcastItem(
    int SeatId,
    string SeatCode,
    string Status,
    int StatusCode,
    string? HeldByUserId = null);

public static class SeatBookingHubExtensions
{
    public static Task BroadcastSeatStatusBatchAsync(
        this IHubContext<SeatBookingHub> hubContext,
        int showtimeId,
        IEnumerable<SeatStatusBroadcastItem> items,
        CancellationToken cancellationToken = default)
    {
        var list = items as IReadOnlyCollection<SeatStatusBroadcastItem> ?? items.ToList();
        if (list.Count == 0)
            return Task.CompletedTask;

        var groupProxy = hubContext.Clients.Group(SeatBookingHub.GetShowtimeGroup(showtimeId));
        var tasks = list.Select(item => groupProxy.SendAsync("SeatStatusChanged", new
        {
            showtimeId,
            seatId = item.SeatId,
            seatCode = item.SeatCode,
            status = item.Status,
            statusCode = item.StatusCode,
            heldByUserId = item.HeldByUserId
        }, cancellationToken));

        return Task.WhenAll(tasks);
    }
}
