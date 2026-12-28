using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Team;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

[Collection(PostgresCollection.Name)]
public class TeamMembershipTests(PostgresFixture postgres)
{
    private async Task<T> ArrangeAsync<T>(Func<Competition, T> build)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var scene = build(competition);
        await competition.SaveAsync();
        return scene;
    }

    /// <summary>Each call gets its own context, like two separate HTTP requests.</summary>
    private async Task<ServiceOutcome> AcceptAsync(Guid userId, Guid invitationId, SaveBarrier? barrier = null)
    {
        await using var db = barrier == null ? postgres.CreateContext() : postgres.CreateContext(barrier);
        var service = new MatchmakingService(
            db, new FakeNotificationService(), NullLogger<MatchmakingService>.Instance);
        return (await service.AcceptInvitationAsync(userId, invitationId)).Outcome;
    }

    private Task<ServiceOutcome> AddMemberAsync(Team team, Guid userId, SaveBarrier barrier) =>
        WithTeamServiceAsync(barrier, service => service.AddMemberAsync(
            team.LeaderId, team.TeamId, new AddTeamMemberRequest { UserId = userId }));

    private Task<ServiceOutcome> CreateTeamAsync(
        Guid leaderId, Guid categoryId, string name, Guid[] members, SaveBarrier barrier) =>
        WithTeamServiceAsync(barrier, service => service.CreateTeamAsync(
            leaderId, new CreateTeamRequest { TeamName = name, CategoryId = categoryId, MemberIds = [.. members] }));

    private async Task<ServiceOutcome> WithTeamServiceAsync(
        SaveBarrier barrier, Func<TeamService, Task<ServiceResult>> act)
    {
        await using var db = postgres.CreateContext(barrier);
        var services = new ServiceCollection().AddLogging().AddSingleton(db);
        services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        var service = new TeamService(
            db, new FakeNotificationService(),
            provider.GetRequiredService<UserManager<ApplicationUser>>(), NullLogger<TeamService>.Instance);

        return (await act(service)).Outcome;
    }

    private async Task<int> CountMembersAsync(Team team)
    {
        await using var db = postgres.CreateContext();
        return await db.TeamMembers.CountAsync(m => m.TeamId == team.TeamId);
    }

    private static readonly ServiceOutcome[] OneAcceptedOneRefused = [ServiceOutcome.Ok, ServiceOutcome.BadRequest];

    [Fact]
    public async Task Accepting_adds_the_member_and_closes_other_invitations_in_the_event()
    {
        var (user, team, accepted, other) = await ArrangeAsync(c =>
        {
            var user = c.AddUser();
            var team = c.AddTeam();
            return (user, team, c.Invite(team, user), c.Invite(c.AddTeam(), user));
        });

        Assert.Equal(ServiceOutcome.Ok, await AcceptAsync(user.Id, accepted.Id));

        Assert.Equal(2, await CountMembersAsync(team));
        await using var db = postgres.CreateContext();
        Assert.Equal(InvitationStatus.Accepted, (await db.TeamInvitations.FindAsync(accepted.Id))!.Status);
        Assert.Equal(InvitationStatus.Rejected, (await db.TeamInvitations.FindAsync(other.Id))!.Status);
    }

    [Fact]
    public async Task Only_the_invited_user_can_accept()
    {
        var (stranger, team, invitation) = await ArrangeAsync(c =>
        {
            var team = c.AddTeam();
            return (c.AddUser(), team, c.Invite(team, c.AddUser()));
        });

        Assert.Equal(ServiceOutcome.Forbidden, await AcceptAsync(stranger.Id, invitation.Id));
        Assert.Equal(1, await CountMembersAsync(team));
    }

    [Fact]
    public async Task A_full_team_refuses_a_sixth_member()
    {
        var (user, team, invitation) = await ArrangeAsync(c =>
        {
            var user = c.AddUser();
            var team = c.AddTeam(memberCount: 5);
            return (user, team, c.Invite(team, user));
        });

        Assert.Equal(ServiceOutcome.BadRequest, await AcceptAsync(user.Id, invitation.Id));
        Assert.Equal(5, await CountMembersAsync(team));
    }

    [Fact]
    public async Task Accepting_two_teams_at_once_joins_only_one()
    {
        var (user, first, second) = await ArrangeAsync(c =>
        {
            var user = c.AddUser();
            return (user, c.Invite(c.AddTeam(), user), c.Invite(c.AddTeam(), user));
        });
        var barrier = new SaveBarrier(participants: 2);

        var outcomes = await Task.WhenAll(
            AcceptAsync(user.Id, first.Id, barrier), AcceptAsync(user.Id, second.Id, barrier));

        Assert.Equal(OneAcceptedOneRefused, outcomes.Order());
        await using var db = postgres.CreateContext();
        Assert.Equal(1, await db.TeamMembers.CountAsync(m => m.UserId == user.Id));
    }

    [Fact]
    public async Task Two_users_accepting_the_last_seat_leave_the_team_at_five()
    {
        var (team, first, second) = await ArrangeAsync(c =>
        {
            var team = c.AddTeam(memberCount: 4);
            return (team, c.Invite(team, c.AddUser()), c.Invite(team, c.AddUser()));
        });
        var barrier = new SaveBarrier(participants: 2);

        var outcomes = await Task.WhenAll(
            AcceptAsync(first.InviteeUserId, first.Id, barrier),
            AcceptAsync(second.InviteeUserId, second.Id, barrier));

        Assert.Equal(OneAcceptedOneRefused, outcomes.Order());
        Assert.Equal(5, await CountMembersAsync(team));
    }

    [Fact]
    public async Task Adding_two_members_to_the_last_seat_leaves_the_team_at_five()
    {
        var (team, first, second) = await ArrangeAsync(c => (c.AddTeam(memberCount: 4), c.AddUser(), c.AddUser()));
        var barrier = new SaveBarrier(participants: 2);

        var outcomes = await Task.WhenAll(
            AddMemberAsync(team, first.Id, barrier), AddMemberAsync(team, second.Id, barrier));

        Assert.Equal(OneAcceptedOneRefused, outcomes.Order());
        Assert.Equal(5, await CountMembersAsync(team));
    }

    [Fact]
    public async Task Adding_and_accepting_at_once_cannot_both_take_the_last_seat()
    {
        var (team, added, invitation) = await ArrangeAsync(c =>
        {
            var team = c.AddTeam(memberCount: 4);
            return (team, c.AddUser(), c.Invite(team, c.AddUser()));
        });
        var barrier = new SaveBarrier(participants: 2);

        var outcomes = await Task.WhenAll(
            AddMemberAsync(team, added.Id, barrier),
            AcceptAsync(invitation.InviteeUserId, invitation.Id, barrier));

        Assert.Equal(OneAcceptedOneRefused, outcomes.Order());
        Assert.Equal(5, await CountMembersAsync(team));
    }

    [Fact]
    public async Task Creating_two_teams_at_once_leaves_the_leader_in_one()
    {
        var (leader, members, category) = await ArrangeAsync(c =>
            (c.AddUser(), new[] { c.AddUser().Id, c.AddUser().Id }, c.Category));
        var barrier = new SaveBarrier(participants: 2);

        var outcomes = await Task.WhenAll(
            CreateTeamAsync(leader.Id, category.CategoryId, "First", members, barrier),
            CreateTeamAsync(leader.Id, category.CategoryId, "Second", members, barrier));

        Assert.Equal(OneAcceptedOneRefused, outcomes.Order());
        await using var db = postgres.CreateContext();
        Assert.Equal(1, await db.TeamMembers.CountAsync(m => m.UserId == leader.Id));
        Assert.Equal(2, await db.TeamInvitations.CountAsync(i => i.InviterUserId == leader.Id));
    }

    [Fact]
    public async Task Two_leaders_taking_the_same_name_at_once_get_one_team()
    {
        var (first, second, members, category) = await ArrangeAsync(c =>
            (c.AddUser(), c.AddUser(), new[] { c.AddUser().Id, c.AddUser().Id }, c.Category));
        var barrier = new SaveBarrier(participants: 2);

        var outcomes = await Task.WhenAll(
            CreateTeamAsync(first.Id, category.CategoryId, "Same", members, barrier),
            CreateTeamAsync(second.Id, category.CategoryId, "Same", members, barrier));

        Assert.Equal(OneAcceptedOneRefused, outcomes.Order());
        await using var db = postgres.CreateContext();
        Assert.Equal(1, await db.Teams.CountAsync(t => t.CategoryId == category.CategoryId));
    }

    [Fact]
    public async Task A_new_team_skips_a_practice_round_that_has_ended()
    {
        var (leader, members, category, scored) = await ArrangeAsync(c =>
        {
            c.AddRound(isCalibration: true).IsCompleted = true;
            return (c.AddUser(), new[] { c.AddUser().Id, c.AddUser().Id }, c.Category, c.AddRound());
        });

        Assert.Equal(ServiceOutcome.Ok, await CreateTeamAsync(
            leader.Id, category.CategoryId, "Late", members, new SaveBarrier(participants: 1)));

        await using var db = postgres.CreateContext();
        Assert.Equal(scored.RoundId, (await db.Teams.SingleAsync(t => t.LeaderId == leader.Id)).CurrentRoundId);
    }
}
