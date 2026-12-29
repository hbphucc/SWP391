using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.Data;
using SEAL.NET.Models.Entities;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Tests.Support;

/// <summary>The services behind the team pages, sharing one context as they do in a request.</summary>
public sealed record TeamServices(
    TeamService Teams, TeamJoiningService Joining, KickRequestService KickRequests, TeamQueryService Queries)
{
    public static async Task<ServiceResult> RunAsync(
        ApplicationDbContext db, INotificationService notifications, Func<TeamServices, Task<ServiceResult>> act)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(db);
        services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        var users = provider.GetRequiredService<UserManager<ApplicationUser>>();
        return await act(new TeamServices(
            new TeamService(db, notifications, users, NullLogger<TeamService>.Instance),
            new TeamJoiningService(db, notifications, users, NullLogger<TeamJoiningService>.Instance),
            new KickRequestService(db, notifications, NullLogger<KickRequestService>.Instance),
            new TeamQueryService(db)));
    }
}
