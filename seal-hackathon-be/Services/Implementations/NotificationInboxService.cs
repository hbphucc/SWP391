using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Notification;
using SEAL.NET.Models.Entities;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    public class NotificationInboxService : INotificationInboxService
    {
        private readonly ApplicationDbContext _context;
        private readonly UserManager<ApplicationUser> _userManager;

        public NotificationInboxService(ApplicationDbContext context, UserManager<ApplicationUser> userManager)
        {
            _context = context;
            _userManager = userManager;
        }

        public async Task<ServiceResult> GetMyNotificationsAsync(Guid? currentUserId, PageRequest paging)
        {
            if (currentUserId == null) return ServiceResult.Unauthorized("Invalid authentication token.");

            var mine = _context.Notifications.AsNoTracking().Where(n => n.UserId == currentUserId.Value);

            var page = await mine
                .OrderByDescending(n => n.CreatedAt).ThenBy(n => n.Id)
                .Select(n => new
                {
                    n.Id,
                    n.Title,
                    n.Message,
                    n.Type,
                    n.IsRead,
                    n.CreatedAt
                })
                .ToPageAsync(paging);

            return ServiceResult.Ok(new
            {
                page.Items,
                page.Page,
                page.PageSize,
                page.Total,
                unread = await mine.CountAsync(n => !n.IsRead)
            });
        }

        public async Task<ServiceResult> MarkAsReadAsync(Guid? currentUserId, Guid notificationId)
        {
            if (currentUserId == null) return ServiceResult.Unauthorized("Invalid authentication token.");

            var notification = await _context.Notifications
                .FirstOrDefaultAsync(n => n.Id == notificationId && n.UserId == currentUserId.Value);

            if (notification == null)
                return ServiceResult.NotFound("Notification not found.");

            notification.IsRead = true;
            await _context.SaveChangesAsync();

            return ServiceResult.OkMessage("Notification marked as read.");
        }

        public async Task<ServiceResult> MarkAllAsReadAsync(Guid? currentUserId)
        {
            if (currentUserId == null) return ServiceResult.Unauthorized("Invalid authentication token.");

            var notifications = await _context.Notifications
                .Where(n => n.UserId == currentUserId.Value && !n.IsRead)
                .ToListAsync();

            foreach (var notification in notifications)
            {
                notification.IsRead = true;
            }

            await _context.SaveChangesAsync();

            return ServiceResult.OkMessage("All notifications marked as read.");
        }

        public async Task<ServiceResult> BroadcastAsync(BroadcastNotificationRequest request)
        {
            var now = DateTime.UtcNow;
            var nowOffset = DateTimeOffset.UtcNow;
            var allUsers = await _userManager.Users
                .Where(u =>
                    u.IsApproved &&
                    (u.LockoutEnd == null || u.LockoutEnd <= nowOffset))
                .ToListAsync();

            if (allUsers.Count == 0)
                return ServiceResult.BadRequest("No active users found to broadcast to.");

            var broadcastId = Guid.NewGuid();

            var notifications = allUsers.Select(u => new Notification
            {
                UserId = u.Id,
                Title = request.Title,
                Message = request.Message,
                Type = request.Type,
                BroadcastId = broadcastId,
                IsBroadcast = true,
                CreatedAt = now
            }).ToList();

            _context.Notifications.AddRange(notifications);
            await _context.SaveChangesAsync();

            return ServiceResult.Ok(new
            {
                message = "Broadcast notification sent successfully.",
                broadcastId,
                recipientCount = notifications.Count
            });
        }

        public async Task<ServiceResult> GetBroadcastHistoryAsync()
        {
            var history = await _context.Notifications
                .Where(n => n.IsBroadcast && n.BroadcastId != null)
                // Everybody got the same text at the same time. Asking for the first of each
                // group instead made the database search the table again for every column.
                .GroupBy(n => new { n.BroadcastId, n.Title, n.Message, n.Type, n.CreatedAt })
                .Select(g => new BroadcastNotificationHistoryDto
                {
                    BroadcastId = g.Key.BroadcastId!.Value,
                    Title = g.Key.Title,
                    Message = g.Key.Message,
                    Type = g.Key.Type,
                    CreatedAt = g.Key.CreatedAt,
                    RecipientCount = g.Count()
                })
                .OrderByDescending(h => h.CreatedAt)
                .ToListAsync();

            return ServiceResult.Ok(history);
        }
    }
}
