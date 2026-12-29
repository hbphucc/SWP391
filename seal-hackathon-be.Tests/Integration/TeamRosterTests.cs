using System.Text.Json;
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

/// <summary>Who is in a team, when that can change, and what happens to people in several events.</summary>
[Collection(PostgresCollection.Name)]
public class TeamRosterTests(PostgresFixture postgres)
{
    private readonly FakeNotificationService _notifications = new();

    private sealed record Scene(Competition Competition, Team Team, Guid MemberId)
    {
        public Guid LeaderId => Team.LeaderId;
    }

    private async Task<Scene> ArrangeAsync(
        EventStatus eventStatus = EventStatus.Published, TeamStatus teamStatus = TeamStatus.Approved, int members = 3,
        Action<Scene>? change = null)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        competition.Event.Status = eventStatus;
        var team = competition.AddTeam(memberCount: members);
        team.Status = teamStatus;
        team.CurrentRoundId = competition.AddRound().RoundId;
        var scene = new Scene(competition, team, team.Members.First(m => m.Role == "Member").UserId);
        change?.Invoke(scene);
        await competition.SaveAsync();
        return scene;
    }

    private async Task<ServiceResult> TeamAsync(ApplicationDbContext db, Func<TeamService, Task<ServiceResult>> act)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(db);
        services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        return await act(new TeamService(
            db, _notifications, provider.GetRequiredService<UserManager<ApplicationUser>>(), NullLogger<TeamService>.Instance));
    }

    private async Task<ServiceResult> TeamAsync(Func<TeamService, Task<ServiceResult>> act)
    {
        await using var db = postgres.CreateContext();
        return await TeamAsync(db, act);
    }

    private static AdminTeamService Admin(ApplicationDbContext db) =>
        new(db, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<AdminTeamService>.Instance);

    private static string? CodeOf(ServiceResult result) => (result.Body as ApiError)?.Code;

    private async Task<(TeamStatus Status, int Members)> StoredAsync(Team team)
    {
        await using var db = postgres.CreateContext();
        var stored = await db.Teams.Include(t => t.Members).SingleAsync(t => t.TeamId == team.TeamId);
        return (stored.Status, stored.Members.Count);
    }

    // ---- Several events ----

    [Fact]
    public async Task Someone_in_two_events_sees_both_teams_and_changes_only_the_one_they_name()
    {
        await using var db = postgres.CreateContext();
        var past = new Competition(db);
        past.Event.Status = EventStatus.Completed;
        past.Event.StartDate = DateTime.UtcNow.AddYears(1); // the status decides the order, not the date
        var person = past.AddUser();
        var oldTeam = past.AddTeam("Old", leader: person);
        var running = new Competition(db);
        var round = running.AddRound();
        var newTeam = running.AddTeam("New", leader: person);
        newTeam.CurrentRoundId = round.RoundId;
        var judge = running.AddJudge(round);
        await db.SaveChangesAsync();

        var mine = JsonSerializer.SerializeToElement((await TeamAsync(s => s.GetMyTeamsAsync(person.Id))).Body)
            .EnumerateArray().ToList();
        Assert.Equal([newTeam.TeamId, oldTeam.TeamId], mine.Select(t => t.GetProperty("TeamId").GetGuid()));
        Assert.Equal([running.Event.EventId, past.Event.EventId],
            mine.Select(t => t.GetProperty("category").GetProperty("eventId").GetGuid()));
        Assert.Equal(judge.Id, mine[0].GetProperty("judge").GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, mine[1].GetProperty("judge").ValueKind);

        Assert.Equal("EventEnded", CodeOf(await TeamAsync(s => s.LeaveTeamAsync(person.Id, oldTeam.TeamId))));
        Assert.Equal(ServiceOutcome.Ok, (await TeamAsync(s => s.LeaveTeamAsync(person.Id, newTeam.TeamId))).Outcome);

        Assert.Equal((TeamStatus.Pending, 1), await StoredAsync(oldTeam));
        Assert.Equal((TeamStatus.Withdrawn, 0), await StoredAsync(newTeam));
    }

    [Fact]
    public async Task Of_several_judges_the_same_one_is_shown_every_time()
    {
        var scene = await ArrangeAsync();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() }.OrderDescending().ToList();
        await using var db = postgres.CreateContext();
        foreach (var id in ids)
        {
            db.Add(new JudgeAssignment
            {
                AssignmentId = id, JudgeId = id == ids[0] ? scene.LeaderId : scene.MemberId,
                RoundId = scene.Team.CurrentRoundId!.Value, CategoryId = scene.Team.CategoryId
            });
            await db.SaveChangesAsync(); // one by one, or EF Core sorts them
        }

        var mine = JsonSerializer.SerializeToElement((await TeamAsync(s => s.GetMyTeamsAsync(scene.LeaderId))).Body);

        Assert.Equal(scene.MemberId, mine[0].GetProperty("judge").GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Naming_a_team_does_not_give_any_right_over_it()
    {
        var scene = await ArrangeAsync(teamStatus: TeamStatus.Pending);
        var stranger = (await ArrangeAsync(teamStatus: TeamStatus.Pending)).LeaderId; // leads a team, but another one
        var id = scene.Team.TeamId;

        foreach (var userId in new[] { stranger, scene.MemberId })
        {
            Func<TeamService, Task<ServiceResult>>[] leaderOnly =
            [
                s => s.UpdateTeamAsync(userId, id, new UpdateTeamRequest { TeamName = "Taken" }),
                s => s.TransferLeaderAsync(userId, id, new TransferLeaderRequest { NewLeaderStudentCodeOrEmail = "x" }),
                s => s.InviteMemberAsync(userId, new CreateInvitationRequest { TeamId = id, StudentCodeOrEmail = "x" }),
                s => s.RemoveMemberAsync(userId, id, scene.MemberId),
                s => s.CreateKickRequestAsync(userId, id, scene.MemberId, new CreateKickRequestRequest { Reason = "x" })
            ];
            foreach (var act in leaderOnly)
                Assert.Equal(ServiceOutcome.Forbidden, (await TeamAsync(act)).Outcome);
        }
        Assert.Equal(ServiceOutcome.NotFound, (await TeamAsync(s => s.LeaveTeamAsync(stranger, id))).Outcome);

        await using var db = postgres.CreateContext();
        var matchmaking = new MatchmakingService(db, _notifications, NullLogger<MatchmakingService>.Instance);
        Assert.Equal(ServiceOutcome.NotFound, (await matchmaking.GetSuggestionsAsync(stranger, id)).Outcome);
        Assert.Equal((TeamStatus.Pending, 3), await StoredAsync(scene.Team));
    }

    [Fact]
    public async Task People_from_another_event_can_still_be_suggested_and_invited()
    {
        var scene = await ArrangeAsync(teamStatus: TeamStatus.Pending);
        var other = await ArrangeAsync();
        await using var db = postgres.CreateContext();
        await db.Users.Where(u => u.Id == other.MemberId || u.Id == scene.MemberId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.FullName, " First by name"));
        var matchmaking = new MatchmakingService(db, _notifications, NullLogger<MatchmakingService>.Instance);

        var suggested = Assert.IsType<List<MatchmakingSuggestionDto>>(
            (await matchmaking.GetSuggestionsAsync(scene.LeaderId, scene.Team.TeamId)).Body).Select(s => s.Id).ToList();
        Assert.Contains(other.MemberId, suggested);
        Assert.DoesNotContain(scene.MemberId, suggested);

        Assert.Equal(ServiceOutcome.Ok, (await TeamAsync(s => s.InviteMemberAsync(scene.LeaderId,
            new CreateInvitationRequest { TeamId = scene.Team.TeamId, InviteeUserId = other.MemberId }))).Outcome);
        Assert.Equal(scene.Team.TeamId, await db.TeamInvitations
            .Where(i => i.InviteeUserId == other.MemberId).Select(i => i.TeamId).SingleAsync());
    }

    [Theory]
    [InlineData(EventStatus.Ongoing, null, 4)]
    [InlineData(EventStatus.Completed, "EventEnded", 3)]
    [InlineData(EventStatus.Cancelled, "EventCancelled", 3)]
    public async Task An_old_invitation_does_not_change_a_team_after_the_event(EventStatus status, string? code, int members)
    {
        TeamInvitation invitation = null!;
        var scene = await ArrangeAsync(status, TeamStatus.Pending, change: s =>
            invitation = s.Competition.Invite(s.Team, s.Competition.AddUser()));
        await using var db = postgres.CreateContext();

        var result = await new MatchmakingService(db, _notifications, NullLogger<MatchmakingService>.Instance)
            .AcceptInvitationAsync(invitation.InviteeUserId, invitation.Id);

        Assert.Equal(code, CodeOf(result));
        Assert.Equal((TeamStatus.Pending, members), await StoredAsync(scene.Team));
    }

    // ---- Leaving ----

    [Theory]
    [InlineData(EventStatus.Published, TeamStatus.Pending, 3, null, TeamStatus.Pending)]
    [InlineData(EventStatus.Published, TeamStatus.Approved, 4, null, TeamStatus.Approved)]
    [InlineData(EventStatus.Published, TeamStatus.Approved, 3, null, TeamStatus.Pending)] // too small to stay approved
    [InlineData(EventStatus.Ongoing, TeamStatus.Pending, 3, null, TeamStatus.Pending)]
    [InlineData(EventStatus.Ongoing, TeamStatus.Rejected, 3, null, TeamStatus.Rejected)]
    [InlineData(EventStatus.Ongoing, TeamStatus.Approved, 5, "RosterLocked", TeamStatus.Approved)]
    [InlineData(EventStatus.Ongoing, TeamStatus.Eliminated, 5, "RosterLocked", TeamStatus.Eliminated)]
    [InlineData(EventStatus.Completed, TeamStatus.Champion, 5, "EventEnded", TeamStatus.Champion)]
    [InlineData(EventStatus.Cancelled, TeamStatus.Pending, 5, "EventCancelled", TeamStatus.Pending)]
    public async Task A_member_can_leave_until_the_team_competes(
        EventStatus eventStatus, TeamStatus teamStatus, int members, string? code, TeamStatus after)
    {
        var scene = await ArrangeAsync(eventStatus, teamStatus, members);

        var result = await TeamAsync(s => s.LeaveTeamAsync(scene.MemberId, scene.Team.TeamId));

        Assert.Equal(code, CodeOf(result));
        Assert.Equal((after, code == null ? members - 1 : members), await StoredAsync(scene.Team));
        // The others hear about it when they have to do something.
        Assert.Equal(teamStatus != after ? members - 1 : 0, _notifications.Recipients.Count);
    }

    [Theory]
    [InlineData(EventStatus.Published, TeamStatus.Pending, true)]
    [InlineData(EventStatus.Ongoing, TeamStatus.Rejected, true)]
    [InlineData(EventStatus.Published, TeamStatus.Approved, false)]
    [InlineData(EventStatus.Ongoing, TeamStatus.Approved, false)]
    [InlineData(EventStatus.Ongoing, TeamStatus.Eliminated, false)]
    [InlineData(EventStatus.Completed, TeamStatus.Champion, false)]
    public async Task A_leader_can_disband_only_a_team_that_does_not_compete(
        EventStatus eventStatus, TeamStatus teamStatus, bool allowed)
    {
        var scene = await ArrangeAsync(eventStatus, teamStatus, change: s =>
            s.Competition.Invite(s.Team, s.Competition.AddUser()));

        var result = await TeamAsync(s => s.LeaveTeamAsync(scene.LeaderId, scene.Team.TeamId));

        Assert.Equal(allowed, result.Outcome == ServiceOutcome.Ok);
        Assert.Equal(allowed ? (TeamStatus.Withdrawn, 0) : (teamStatus, 3), await StoredAsync(scene.Team));
        await using var db = postgres.CreateContext();
        Assert.Equal(
            allowed ? InvitationStatus.Cancelled : InvitationStatus.Pending,
            await db.TeamInvitations.Where(i => i.TeamId == scene.Team.TeamId).Select(i => i.Status).SingleAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Leaving_while_an_admin_approves_never_leaves_a_small_team_approved(bool leaveIsFirst)
    {
        var scene = await ArrangeAsync(teamStatus: TeamStatus.Pending);

        Task<ServiceResult> Leave(ApplicationDbContext db) =>
            TeamAsync(db, s => s.LeaveTeamAsync(scene.MemberId, scene.Team.TeamId));
        Task<ServiceResult> Approve(ApplicationDbContext db) => Admin(db).ApproveTeamAsync(null, scene.Team.TeamId);
        var (first, second) = await SaveGate.OverlapAsync<ServiceResult>(
            postgres, leaveIsFirst ? Leave : Approve, leaveIsFirst ? Approve : Leave);

        Assert.Equal(ServiceOutcome.Ok, first.Outcome);
        Assert.Equal(leaveIsFirst ? ServiceOutcome.BadRequest : ServiceOutcome.Ok, second.Outcome);
        Assert.Equal((TeamStatus.Pending, 2), await StoredAsync(scene.Team));
    }

    // ---- Being removed ----

    private async Task<(Scene Scene, Guid JudgeId, List<Guid> Requests)> ArrangeKicksAsync(int members, int kicks)
    {
        var requests = new List<Guid>();
        var judgeId = Guid.Empty;
        var scene = await ArrangeAsync(EventStatus.Ongoing, members: members, change: s =>
        {
            foreach (var member in s.Team.Members.Where(m => m.Role == "Member").Take(kicks))
            {
                var request = new KickRequest { TeamId = s.Team.TeamId, UserId = member.UserId, Reason = "x", Status = "Pending" };
                s.Competition.Add(request);
                requests.Add(request.KickRequestId);
            }
            judgeId = s.Competition.AddJudge(s.Team.CurrentRoundId!.Value).Id;
        });
        return (scene, judgeId, requests);
    }

    [Theory]
    [InlineData(4, null)]
    [InlineData(3, "TeamTooSmall")]
    public async Task Removing_a_member_keeps_the_team_large_enough(int members, string? code)
    {
        var (scene, judgeId, requests) = await ArrangeKicksAsync(members, kicks: 1);

        Assert.Equal(code, CodeOf(await TeamAsync(s => s.ApproveKickRequestAsync(judgeId, requests[0]))));
        Assert.Equal((TeamStatus.Approved, 3), await StoredAsync(scene.Team));

        // A team at the limit is told when it asks, not after a judge has looked at it.
        var another = scene.Team.Members.Last().UserId;
        Assert.Equal("TeamTooSmall", CodeOf(await TeamAsync(s => s.CreateKickRequestAsync(
            scene.LeaderId, scene.Team.TeamId, another, new CreateKickRequestRequest { Reason = "x" }))));
    }

    [Fact]
    public async Task Two_removals_approved_together_leave_three_members()
    {
        var (scene, judgeId, requests) = await ArrangeKicksAsync(members: 4, kicks: 2);

        var (first, second) = await SaveGate.OverlapAsync(
            postgres,
            db => TeamAsync(db, s => s.ApproveKickRequestAsync(judgeId, requests[0])),
            db => TeamAsync(db, s => s.ApproveKickRequestAsync(judgeId, requests[1])));

        Assert.Equal((ServiceOutcome.Ok, "TeamTooSmall"), (first.Outcome, CodeOf(second)));
        Assert.Equal((TeamStatus.Approved, 3), await StoredAsync(scene.Team));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removal_is_either_approved_or_rejected(bool approveIsFirst)
    {
        var (scene, judgeId, requests) = await ArrangeKicksAsync(members: 4, kicks: 1);

        Task<ServiceResult> Approve(ApplicationDbContext db) =>
            TeamAsync(db, s => s.ApproveKickRequestAsync(judgeId, requests[0]));
        Task<ServiceResult> Reject(ApplicationDbContext db) =>
            TeamAsync(db, s => s.RejectKickRequestAsync(judgeId, requests[0]));
        var (first, second) = await SaveGate.OverlapAsync<ServiceResult>(
            postgres, approveIsFirst ? Approve : Reject, approveIsFirst ? Reject : Approve);

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.BadRequest), (first.Outcome, second.Outcome));
        Assert.Equal((TeamStatus.Approved, approveIsFirst ? 3 : 4), await StoredAsync(scene.Team));
        await using var db = postgres.CreateContext();
        Assert.Equal(approveIsFirst ? "Approved" : "Rejected", (await db.KickRequests.FindAsync(requests[0]))!.Status);
    }

    [Theory]
    [InlineData(EventStatus.Ongoing, TeamStatus.Eliminated, "TeamNotApproved")]
    [InlineData(EventStatus.Ongoing, TeamStatus.Rejected, "TeamNotApproved")]
    [InlineData(EventStatus.Completed, TeamStatus.Approved, "EventEnded")]
    public async Task An_old_removal_request_can_only_be_rejected(EventStatus eventStatus, TeamStatus teamStatus, string code)
    {
        var (scene, judgeId, requests) = await ArrangeKicksAsync(members: 4, kicks: 1);
        await using (var db = postgres.CreateContext())
        {
            await db.Teams.Where(t => t.TeamId == scene.Team.TeamId)
                .ExecuteUpdateAsync(t => t.SetProperty(x => x.Status, teamStatus));
            await db.Events.Where(e => e.EventId == scene.Competition.Event.EventId)
                .ExecuteUpdateAsync(e => e.SetProperty(x => x.Status, eventStatus));
        }

        Assert.Equal(code, CodeOf(await TeamAsync(s => s.ApproveKickRequestAsync(judgeId, requests[0]))));
        Assert.Equal(ServiceOutcome.Ok, (await TeamAsync(s => s.RejectKickRequestAsync(judgeId, requests[0]))).Outcome);
        Assert.Equal((teamStatus, 4), await StoredAsync(scene.Team));
    }

    [Theory]
    [InlineData(true, "MemberLeadsTeam")]
    [InlineData(false, "MemberHasLeft")]
    public async Task A_removal_request_from_an_earlier_approval_removes_nobody(bool leadsNow, string code)
    {
        var (scene, judgeId, requests) = await ArrangeKicksAsync(members: 5, kicks: 1);
        await using (var db = postgres.CreateContext())
        {
            if (leadsNow)
                await db.Teams.Where(t => t.TeamId == scene.Team.TeamId)
                    .ExecuteUpdateAsync(t => t.SetProperty(x => x.LeaderId, scene.MemberId));
            else
                await db.TeamMembers.Where(m => m.UserId == scene.MemberId).ExecuteDeleteAsync();
        }

        Assert.Equal(code, CodeOf(await TeamAsync(s => s.ApproveKickRequestAsync(judgeId, requests[0]))));
        Assert.Equal((TeamStatus.Approved, leadsNow ? 5 : 4), await StoredAsync(scene.Team));
        Assert.Equal(ServiceOutcome.Ok, (await TeamAsync(s => s.RejectKickRequestAsync(judgeId, requests[0]))).Outcome);
    }

    [Theory]
    [InlineData(5, true, "Cancelled Pending")] // the one who left
    [InlineData(5, false, "Pending Pending")]
    [InlineData(3, false, "Cancelled Cancelled")] // back to waiting for approval
    public async Task Leaving_closes_the_removal_requests_that_no_longer_apply(int members, bool askedToRemove, string expected)
    {
        var (scene, _, requests) = await ArrangeKicksAsync(members, kicks: 2);
        await using var db = postgres.CreateContext();
        await db.Events.Where(e => e.EventId == scene.Competition.Event.EventId)
            .ExecuteUpdateAsync(e => e.SetProperty(x => x.Status, EventStatus.Published));
        var leaving = askedToRemove ? scene.MemberId : scene.Team.Members.Last().UserId;

        Assert.Equal(ServiceOutcome.Ok, (await TeamAsync(s => s.LeaveTeamAsync(leaving, scene.Team.TeamId))).Outcome);

        var stored = await db.KickRequests.Where(k => k.TeamId == scene.Team.TeamId).ToDictionaryAsync(k => k.KickRequestId, k => k.Status);
        Assert.Equal(expected, string.Join(' ', requests.Select(id => stored[id])));
    }

    /// <summary>Every step goes through the services, unlike the tests above.</summary>
    [Fact]
    public async Task A_member_who_became_the_leader_is_not_removed_by_an_older_request()
    {
        ApplicationUser[] joining = [];
        var judgeId = Guid.Empty;
        var scene = await ArrangeAsync(members: 4, change: s =>
        {
            joining = [s.Competition.AddUser(), s.Competition.AddUser()];
            judgeId = s.Competition.AddJudge(s.Team.CurrentRoundId!.Value).Id;
        });
        var (teamId, target) = (scene.Team.TeamId, scene.MemberId);
        async Task DoAsync(Func<TeamService, Task<ServiceResult>> act) =>
            Assert.Equal(ServiceOutcome.Ok, (await TeamAsync(act)).Outcome);

        await DoAsync(s => s.CreateKickRequestAsync(scene.LeaderId, teamId, target, new CreateKickRequestRequest { Reason = "x" }));
        foreach (var leaving in scene.Team.Members.Where(m => m.UserId != scene.LeaderId && m.UserId != target))
            await DoAsync(s => s.LeaveTeamAsync(leaving.UserId, teamId));
        await DoAsync(s => s.TransferLeaderAsync(scene.LeaderId, teamId,
            new TransferLeaderRequest { NewLeaderStudentCodeOrEmail = $"{target:N}@test.local" }));
        foreach (var user in joining)
            await DoAsync(s => s.AddMemberAsync(target, teamId, new AddTeamMemberRequest { UserId = user.Id }));
        await using var db = postgres.CreateContext();
        Assert.Equal(ServiceOutcome.Ok, (await Admin(db).ApproveTeamAsync(null, teamId)).Outcome);

        var requestId = (await db.KickRequests.SingleAsync(k => k.TeamId == teamId)).KickRequestId;
        Assert.Equal(ServiceOutcome.BadRequest, (await TeamAsync(s => s.ApproveKickRequestAsync(judgeId, requestId))).Outcome);

        Assert.Equal((TeamStatus.Approved, 4), await StoredAsync(scene.Team));
        Assert.True(await db.TeamMembers.AnyAsync(m => m.TeamId == teamId && m.UserId == target));
    }

    [Fact]
    public async Task Disbanding_closes_the_removal_requests()
    {
        var (scene, _, requests) = await ArrangeKicksAsync(members: 4, kicks: 1);
        await using var db = postgres.CreateContext();
        await db.Teams.Where(t => t.TeamId == scene.Team.TeamId)
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.Status, TeamStatus.Rejected));

        Assert.Equal(ServiceOutcome.Ok, (await TeamAsync(s => s.LeaveTeamAsync(scene.LeaderId, scene.Team.TeamId))).Outcome);

        Assert.Equal("Cancelled", (await db.KickRequests.FindAsync(requests[0]))!.Status);
    }

    [Fact]
    public async Task Only_a_judge_of_the_team_answers_a_removal_request()
    {
        var (scene, _, requests) = await ArrangeKicksAsync(members: 4, kicks: 1);

        Assert.Equal(ServiceOutcome.Forbidden,
            (await TeamAsync(s => s.ApproveKickRequestAsync(scene.LeaderId, requests[0]))).Outcome);
        Assert.Equal(ServiceOutcome.Forbidden,
            (await TeamAsync(s => s.RejectKickRequestAsync(scene.LeaderId, requests[0]))).Outcome);
        Assert.Equal(ServiceOutcome.NotFound,
            (await TeamAsync(s => s.RejectKickRequestAsync(scene.LeaderId, Guid.NewGuid()))).Outcome);
        Assert.Equal((TeamStatus.Approved, 4), await StoredAsync(scene.Team));
    }

    [Fact]
    public async Task Asking_twice_at_once_to_remove_a_member_leaves_one_request()
    {
        var scene = await ArrangeAsync(EventStatus.Ongoing, members: 4);
        Task<ServiceResult> Ask(ApplicationDbContext db) => TeamAsync(db, s => s.CreateKickRequestAsync(
            scene.LeaderId, scene.Team.TeamId, scene.MemberId, new CreateKickRequestRequest { Reason = "x" }));

        var (first, second) = await SaveGate.OverlapAsync(postgres, Ask, Ask);

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.BadRequest), (first.Outcome, second.Outcome));
        await using var db = postgres.CreateContext();
        Assert.Equal("Pending", (await db.KickRequests.SingleAsync(k => k.TeamId == scene.Team.TeamId)).Status);
    }

    // ---- Approval ----

    [Theory]
    [InlineData(EventStatus.Ongoing, TeamStatus.Pending, true, true)]
    [InlineData(EventStatus.Ongoing, TeamStatus.Approved, false, true)]
    [InlineData(EventStatus.Ongoing, TeamStatus.Eliminated, false, false)]
    [InlineData(EventStatus.Completed, TeamStatus.Pending, false, false)]
    [InlineData(EventStatus.Completed, TeamStatus.Champion, false, false)]
    [InlineData(EventStatus.Cancelled, TeamStatus.Pending, false, false)]
    public async Task Approving_and_rejecting_do_not_rewrite_a_result(
        EventStatus eventStatus, TeamStatus teamStatus, bool canApprove, bool canReject)
    {
        foreach (var (approve, allowed) in new[] { (true, canApprove), (false, canReject) })
        {
            var scene = await ArrangeAsync(eventStatus, teamStatus);
            await using var db = postgres.CreateContext();
            var result = approve
                ? await Admin(db).ApproveTeamAsync(null, scene.Team.TeamId)
                : await Admin(db).RejectTeamAsync(null, scene.Team.TeamId);

            Assert.Equal(allowed, result.Outcome == ServiceOutcome.Ok);
            var expected = !allowed ? teamStatus : approve ? TeamStatus.Approved : TeamStatus.Rejected;
            Assert.Equal(expected, (await StoredAsync(scene.Team)).Status);
        }
    }

    [Theory]
    [InlineData(EventStatus.Published, TeamStatus.Approved, true, null)]
    [InlineData(EventStatus.Ongoing, TeamStatus.Active, true, null)]
    [InlineData(EventStatus.Ongoing, TeamStatus.Pending, false, null)]
    [InlineData(EventStatus.Completed, TeamStatus.Champion, false, "EventEnded")]
    [InlineData(EventStatus.Completed, TeamStatus.Approved, false, "EventEnded")]
    [InlineData(EventStatus.Cancelled, TeamStatus.Approved, false, "EventCancelled")]
    public async Task Eliminating_a_team_does_not_rewrite_a_result(
        EventStatus eventStatus, TeamStatus teamStatus, bool allowed, string? code)
    {
        var scene = await ArrangeAsync(eventStatus, teamStatus, change: s => s.Team.FinalRank = 1);
        await using var db = postgres.CreateContext();

        var result = await Admin(db).EliminateTeamAsync(
            null, scene.Team.TeamId, new EliminateTeamRequest { Reason = "Broke the rules" });

        Assert.Equal(allowed, result.Outcome == ServiceOutcome.Ok);
        if (code != null) Assert.Equal(code, CodeOf(result));
        Assert.Equal(allowed ? TeamStatus.Eliminated : teamStatus, (await StoredAsync(scene.Team)).Status);
    }

    // ---- Inviting ----

    [Fact]
    public async Task A_person_is_invited_once_by_id_code_or_email_with_the_message_of_the_leader()
    {
        ApplicationUser byId = null!, byEmail = null!;
        var scene = await ArrangeAsync(teamStatus: TeamStatus.Pending, change: s =>
            (byId, byEmail) = (s.Competition.AddUser(), s.Competition.AddUser()));
        Task<ServiceResult> InviteAsync(CreateInvitationRequest request)
        {
            request.TeamId = scene.Team.TeamId;
            return TeamAsync(s => s.InviteMemberAsync(scene.LeaderId, request));
        }

        Assert.Equal(ServiceOutcome.Ok, (await InviteAsync(new() { InviteeUserId = byId.Id, Message = " Join us " })).Outcome);
        Assert.Equal(ServiceOutcome.Ok, (await InviteAsync(new() { StudentCodeOrEmail = byEmail.Email })).Outcome);
        Assert.Equal([byId.Id, byEmail.Id], _notifications.Recipients);

        Assert.Equal(ServiceOutcome.BadRequest, (await InviteAsync(new() { StudentCodeOrEmail = byId.Email })).Outcome);
        Assert.Equal(ServiceOutcome.BadRequest, (await InviteAsync(new() { InviteeUserId = scene.MemberId })).Outcome);
        Assert.Equal(ServiceOutcome.NotFound, (await InviteAsync(new())).Outcome);

        await using var db = postgres.CreateContext();
        var sent = await db.TeamInvitations.Where(i => i.TeamId == scene.Team.TeamId).ToDictionaryAsync(i => i.InviteeUserId, i => i.Message);
        Assert.Equal(2, sent.Count);
        Assert.Equal("Join us", sent[byId.Id]);
        Assert.Contains(scene.Team.TeamName, sent[byEmail.Id]);
    }
}
