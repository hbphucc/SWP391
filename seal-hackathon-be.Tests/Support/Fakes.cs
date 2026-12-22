using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Tests.Support;

public sealed class FakeNotificationService : INotificationService
{
    public List<Guid> Recipients { get; } = [];

    public Task CreateAsync(Guid userId, string title, string message, string type = "info")
    {
        Recipients.Add(userId);
        return Task.CompletedTask;
    }

    public Task CreateForUsersAsync(IEnumerable<Guid> userIds, string title, string message, string type = "info")
    {
        Recipients.AddRange(userIds);
        return Task.CompletedTask;
    }
}

public sealed class FakeAuditLogService : IAuditLogService
{
    public List<string> Actions { get; } = [];

    public Task LogAsync(Guid? actorUserId, string action, string entityType, string? entityId, string? description)
    {
        Actions.Add(action);
        return Task.CompletedTask;
    }
}
