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

/// <summary>Stands in for a notification service that is down.</summary>
public sealed class BrokenNotificationService : INotificationService
{
    public Task CreateAsync(Guid userId, string title, string message, string type = "info") =>
        throw new InvalidOperationException("Notifications are down.");

    public Task CreateForUsersAsync(IEnumerable<Guid> userIds, string title, string message, string type = "info") =>
        throw new InvalidOperationException("Notifications are down.");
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

/// <summary>Stands in for an audit log that cannot be written.</summary>
public sealed class BrokenAuditLog : IAuditLogService
{
    public Task LogAsync(Guid? actorUserId, string action, string entityType, string? entityId, string? description) =>
        throw new InvalidOperationException("The audit log is down.");
}
