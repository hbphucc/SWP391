using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Team;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Repositories.Implementations;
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

    private static Task<ServiceResult> AcceptAsync(ApplicationDbContext db, TeamInvitation invitation, Guid? userId = null) =>
        Matchmaking(db).AcceptInvitationAsync(userId ?? invitation.InviteeUserId, invitation.Id);

    private static MatchmakingService Matchmaking(ApplicationDbContext db) =>
        new(db, new FakeNotificationService(), NullLogger<MatchmakingService>.Instance);

    private static Task<ServiceResult> AddMemberAsync(ApplicationDbContext db, Team team, ApplicationUser user) =>
        WithTeamServiceAsync(db, service => service.AddMemberAsync(
            team.LeaderId, team.TeamId, new AddTeamMemberRequest { UserId = user.Id }));

    private static Task<ServiceResult> CreateTeamAsync(
        ApplicationDbContext db, ApplicationUser leader, Category category, string name, Guid[] members) =>
        WithTeamServiceAsync(db, service => service.CreateTeamAsync(
            leader.Id, new CreateTeamRequest { TeamName = name, CategoryId = category.CategoryId, MemberIds = [.. members] }));

    private static async Task<ServiceResult> WithTeamServiceAsync(
        ApplicationDbContext db, Func<TeamService, Task<ServiceResult>> act)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(db);
        services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        return await act(new TeamService(
            db, new FakeNotificationService(),
            provider.GetRequiredService<UserManager<ApplicationUser>>(), NullLogger<TeamService>.Instance));
    }

    /// <summary>Runs one request with its own context.</summary>
    private async Task<ServiceOutcome> RunAsync(Func<ApplicationDbContext, Task<ServiceResult>> request)
    {
        await using var db = postgres.CreateContext();
        return (await request(db)).Outcome;
    }

    /// <summary>Runs two requests at the same moment, each with its own context.</summary>
    private async Task<(ServiceOutcome First, ServiceOutcome Second)> OverlapAsync(
        Func<ApplicationDbContext, Task<ServiceResult>> first, Func<ApplicationDbContext, Task<ServiceResult>> second)
    {
        var (one, two) = await SaveGate.OverlapAsync(postgres, first, second);
        return (one.Outcome, two.Outcome);
    }

    private static string? CodeOf(ServiceResult result) => (result.Body as ApiError)?.Code;

    private async Task<int> CountMembersAsync(Team team)
    {
        await using var db = postgres.CreateContext();
        return await db.TeamMembers.CountAsync(m => m.TeamId == team.TeamId);
    }

    private static readonly (ServiceOutcome, ServiceOutcome) OnlyTheFirst = (ServiceOutcome.Ok, ServiceOutcome.BadRequest);

    [Fact]
    public async Task Accepting_adds_the_member_and_closes_other_invitations_in_the_event()
    {
        var (user, team, accepted, other) = await ArrangeAsync(c =>
        {
            var user = c.AddUser();
            var team = c.AddTeam();
            return (user, team, c.Invite(team, user), c.Invite(c.AddTeam(), user));
        });

        Assert.Equal(ServiceOutcome.Ok, await RunAsync(db => AcceptAsync(db, accepted)));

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

        Assert.Equal(ServiceOutcome.Forbidden, await RunAsync(db => AcceptAsync(db, invitation, stranger.Id)));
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

        Assert.Equal(ServiceOutcome.BadRequest, await RunAsync(db => AcceptAsync(db, invitation)));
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

        var outcomes = await OverlapAsync(
            db => AcceptAsync(db, first), db => AcceptAsync(db, second));

        Assert.Equal(OnlyTheFirst, outcomes);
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

        var outcomes = await OverlapAsync(
            db => AcceptAsync(db, first), db => AcceptAsync(db, second));

        Assert.Equal(OnlyTheFirst, outcomes);
        Assert.Equal(5, await CountMembersAsync(team));
    }

    [Fact]
    public async Task Adding_two_members_to_the_last_seat_leaves_the_team_at_five()
    {
        var (team, first, second) = await ArrangeAsync(c => (c.AddTeam(memberCount: 4), c.AddUser(), c.AddUser()));

        var outcomes = await OverlapAsync(
            db => AddMemberAsync(db, team, first), db => AddMemberAsync(db, team, second));

        Assert.Equal(OnlyTheFirst, outcomes);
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

        var outcomes = await OverlapAsync(
            db => AddMemberAsync(db, team, added), db => AcceptAsync(db, invitation));

        Assert.Equal(OnlyTheFirst, outcomes);
        Assert.Equal(5, await CountMembersAsync(team));
    }

    [Fact]
    public async Task Two_leaders_adding_the_same_person_at_once_leave_them_in_one_team()
    {
        var (first, second, user) = await ArrangeAsync(c => (c.AddTeam(), c.AddTeam(), c.AddUser()));

        var outcomes = await OverlapAsync(
            db => AddMemberAsync(db, first, user), db => AddMemberAsync(db, second, user));

        Assert.Equal(OnlyTheFirst, outcomes);
        await using var db = postgres.CreateContext();
        Assert.Equal(first.TeamId, (await db.TeamMembers.SingleAsync(m => m.UserId == user.Id)).TeamId);
    }

    [Fact]
    public async Task Creating_two_teams_at_once_leaves_the_leader_in_one()
    {
        // Two tracks of one event, so only the leader is the same.
        var (leader, members, first, second) = await ArrangeAsync(c =>
        {
            var other = new Category { CategoryName = "Mobile", EventId = c.Event.EventId };
            c.Add(other);
            return (c.AddUser(), new[] { c.AddUser().Id, c.AddUser().Id }, c.Category, other);
        });

        var outcomes = await OverlapAsync(
            db => CreateTeamAsync(db, leader, first, "First", members),
            db => CreateTeamAsync(db, leader, second, "Second", members));

        Assert.Equal(OnlyTheFirst, outcomes);
        await using var db = postgres.CreateContext();
        Assert.Equal(1, await db.TeamMembers.CountAsync(m => m.UserId == leader.Id));
        Assert.Equal(2, await db.TeamInvitations.CountAsync(i => i.InviterUserId == leader.Id));
    }

    [Theory]
    [InlineData("Same")]
    [InlineData("SAME")] // the unique index would let this through
    public async Task Two_leaders_taking_the_same_name_at_once_get_one_team(string name)
    {
        var (first, second, members, category) = await ArrangeAsync(c =>
            (c.AddUser(), c.AddUser(), new[] { c.AddUser().Id, c.AddUser().Id }, c.Category));

        var outcomes = await OverlapAsync(
            db => CreateTeamAsync(db, first, category, "Same", members),
            db => CreateTeamAsync(db, second, category, name, members));

        Assert.Equal(OnlyTheFirst, outcomes);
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

        Assert.Equal(ServiceOutcome.Ok, await RunAsync(db =>
            CreateTeamAsync(db, leader, category, "Late", members)));

        await using var db = postgres.CreateContext();
        Assert.Equal(scored.RoundId, (await db.Teams.SingleAsync(t => t.LeaderId == leader.Id)).CurrentRoundId);
    }

    // ---- While an administrator changes the event or the team ----

    private static Task<ServiceResult> CancelEventAsync(ApplicationDbContext db, Event cancelled) =>
        new EventService(new EventRepository(db), db, new FakeAuditLogService(), NullLogger<EventService>.Instance)
            .CancelEventAsync(null, cancelled.EventId, null);

    /// <summary>Starts both requests at the same moment, in the given order.</summary>
    private async Task<(ServiceResult Student, ServiceResult Other)> MeetAsync(
        bool studentIsFirst,
        Func<ApplicationDbContext, Task<ServiceResult>> student, Func<ApplicationDbContext, Task<ServiceResult>> other)
    {
        var (first, second) = await SaveGate.OverlapAsync(
            postgres, studentIsFirst ? student : other, studentIsFirst ? other : student);
        return studentIsFirst ? (first, second) : (second, first);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Accepting_an_invitation_while_event_is_cancelled(bool studentIsFirst)
    {
        var (team, invitation, running) = await ArrangeAsync(c =>
        {
            var team = c.AddTeam();
            return (team, c.Invite(team, c.AddUser()), c.Event);
        });

        var (accepted, cancelled) = await MeetAsync(
            studentIsFirst, db => AcceptAsync(db, invitation), db => CancelEventAsync(db, running));

        Assert.Equal((studentIsFirst ? null : "EventCancelled", ServiceOutcome.Ok), (CodeOf(accepted), cancelled.Outcome));
        Assert.Equal(studentIsFirst ? 2 : 1, await CountMembersAsync(team));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Creating_a_team_while_event_is_cancelled(bool studentIsFirst)
    {
        var (leader, members, category, running) = await ArrangeAsync(c =>
            (c.AddUser(), new[] { c.AddUser().Id, c.AddUser().Id }, c.Category, c.Event));

        var (created, cancelled) = await MeetAsync(
            studentIsFirst,
            db => CreateTeamAsync(db, leader, category, "Late", members), db => CancelEventAsync(db, running));

        Assert.Equal((studentIsFirst ? null : "EventEnded", ServiceOutcome.Ok), (CodeOf(created), cancelled.Outcome));
        await using var stored = postgres.CreateContext();
        Assert.Equal(studentIsFirst, await stored.Teams.AnyAsync(t => t.LeaderId == leader.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Adding_a_member_while_team_is_approved(bool studentIsFirst)
    {
        var (team, user) = await ArrangeAsync(c => (c.AddTeam(memberCount: 3), c.AddUser()));

        var (added, approved) = await MeetAsync(
            studentIsFirst,
            db => AddMemberAsync(db, team, user),
            db => new AdminTeamService(
                    db, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<AdminTeamService>.Instance)
                .ApproveTeamAsync(null, team.TeamId));

        Assert.Equal(studentIsFirst ? ServiceOutcome.Ok : ServiceOutcome.BadRequest, added.Outcome);
        Assert.Equal(ServiceOutcome.Ok, approved.Outcome);
        Assert.Equal(studentIsFirst ? 4 : 3, await CountMembersAsync(team));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_invitation_is_either_accepted_or_withdrawn(bool studentIsFirst)
    {
        var (team, invitation) = await ArrangeAsync(c =>
        {
            var team = c.AddTeam();
            return (team, c.Invite(team, c.AddUser()));
        });

        var (accepted, withdrawn) = await MeetAsync(
            studentIsFirst,
            db => AcceptAsync(db, invitation),
            db => Matchmaking(db).CancelInvitationAsync(team.LeaderId, invitation.Id));

        Assert.Equal(studentIsFirst, accepted.Outcome == ServiceOutcome.Ok);
        Assert.Equal(!studentIsFirst, withdrawn.Outcome == ServiceOutcome.Ok);
        await using var stored = postgres.CreateContext();
        Assert.Equal(
            studentIsFirst ? InvitationStatus.Accepted : InvitationStatus.Cancelled,
            (await stored.TeamInvitations.FindAsync(invitation.Id))!.Status);
        Assert.Equal(studentIsFirst ? 2 : 1, await CountMembersAsync(team));
    }

    [Fact]
    public async Task A_leader_accepting_a_join_request_adds_the_person_who_asked()
    {
        var (team, request, elsewhere) = await ArrangeAsync(c =>
        {
            var (team, other, applicant) = (c.AddTeam(), c.AddTeam(), c.AddUser());
            return (team, c.AskToJoin(team, applicant), c.AskToJoin(other, applicant));
        });

        // Both leaders say yes at the same moment.
        Assert.Equal(OnlyTheFirst, await OverlapAsync(db => AcceptAsync(db, request), db => AcceptAsync(db, elsewhere)));

        await using var stored = postgres.CreateContext();
        Assert.Equal(team.TeamId, (await stored.TeamMembers.SingleAsync(m => m.UserId == request.InviterUserId)).TeamId);
    }

    // ---- Asking to join ----

    private static Task<ServiceResult> AskAsync(ApplicationDbContext db, Team team, ApplicationUser user) =>
        WithTeamServiceAsync(db, service => service.RequestToJoinTeamAsync(user.Id, team.TeamId));

    private static Task<ServiceResult> InviteAsync(ApplicationDbContext db, Team team, ApplicationUser user) =>
        WithTeamServiceAsync(db, service => service.InviteMemberAsync(
            team.LeaderId, new CreateInvitationRequest { TeamId = team.TeamId, InviteeUserId = user.Id }));

    private async Task<List<TeamInvitation>> StoredInvitationsAsync(Team team)
    {
        await using var db = postgres.CreateContext();
        return await db.TeamInvitations.Where(i => i.TeamId == team.TeamId).ToListAsync();
    }

    [Fact]
    public async Task Several_people_can_ask_to_join_the_same_team()
    {
        var (team, first, second) = await ArrangeAsync(c => (c.AddTeam(), c.AddUser(), c.AddUser()));

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.Ok),
            await OverlapAsync(db => AskAsync(db, team, first), db => AskAsync(db, team, second)));

        var requests = await StoredInvitationsAsync(team);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), requests.Select(r => r.JoiningUserId).Order());
        Assert.All(requests, r => Assert.True(r.IsJoinRequest));
        foreach (var request in requests)
            Assert.Equal(ServiceOutcome.Ok, await RunAsync(db => AcceptAsync(db, request)));
        Assert.Equal(3, await CountMembersAsync(team));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task One_person_and_one_team_have_one_open_question(bool firstAsks, bool secondAsks)
    {
        var (team, user) = await ArrangeAsync(c => (c.AddTeam(), c.AddUser()));
        Func<ApplicationDbContext, Task<ServiceResult>> Send(bool asks) =>
            asks ? db => AskAsync(db, team, user) : db => InviteAsync(db, team, user);

        Assert.Equal(OnlyTheFirst, await OverlapAsync(Send(firstAsks), Send(secondAsks)));

        Assert.Equal(firstAsks, Assert.Single(await StoredInvitationsAsync(team)).IsJoinRequest);
    }

    [Fact]
    public async Task A_team_that_was_approved_meanwhile_takes_no_request()
    {
        var (team, user) = await ArrangeAsync(c => (c.AddTeam(memberCount: 3), c.AddUser()));

        var (approved, asked) = await SaveGate.OverlapAsync(
            postgres,
            db => new AdminTeamService(
                    db, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<AdminTeamService>.Instance)
                .ApproveTeamAsync(null, team.TeamId),
            db => AskAsync(db, team, user));

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.BadRequest), (approved.Outcome, asked.Outcome));
        Assert.Empty(await StoredInvitationsAsync(team));
    }

    private sealed record Listed(Guid Id, bool IsJoinRequest, Guid InviteeUserId, string InviteeUserName);

    private static List<Listed> List(ServiceResult result) =>
        [.. ((IEnumerable<InvitationResponseDto>)result.Body!)
            .Select(i => new Listed(i.Id, i.IsJoinRequest, i.InviteeUserId, i.InviteeUserName))];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_leader_answers_the_requests_sent_to_the_old_one(bool accepts)
    {
        var (team, oldLeader, newLeader, applicant, request, invitation) = await ArrangeAsync(c =>
        {
            var (oldLeader, newLeader, applicant) = (c.AddUser(), c.AddUser(), c.AddUser());
            newLeader.FullName = "New leader";
            var team = c.AddTeam(leader: oldLeader);
            c.Add(new TeamMember { TeamId = team.TeamId, UserId = newLeader.Id, Role = "Member" });
            return (team, oldLeader, newLeader, applicant, c.AskToJoin(team, applicant), c.Invite(team, c.AddUser()));
        });
        Assert.Equal(ServiceOutcome.Ok, await RunAsync(db => WithTeamServiceAsync(db, s => s.TransferLeaderAsync(
            oldLeader.Id, team.TeamId, new TransferLeaderRequest { NewLeaderStudentCodeOrEmail = newLeader.Email! }))));

        await using (var db = postgres.CreateContext())
        {
            var service = Matchmaking(db);
            var asked = new Listed(request.Id, true, newLeader.Id, "New leader");
            Assert.Equal([asked], List(await service.GetReceivedInvitationsAsync(newLeader.Id)));
            Assert.Equal([asked], List(await service.GetSentInvitationsAsync(applicant.Id)));
            Assert.Empty(List(await service.GetReceivedInvitationsAsync(oldLeader.Id)));
            // What the team sent stays with the team.
            Assert.Equal(invitation.Id, Assert.Single(List(await service.GetSentInvitationsAsync(newLeader.Id))).Id);
        }

        Task<ServiceResult> Answer(ApplicationDbContext db, Guid userId) => accepts
            ? AcceptAsync(db, request, userId)
            : Matchmaking(db).RejectInvitationAsync(userId, request.Id);
        Assert.Equal(ServiceOutcome.Forbidden, await RunAsync(db => Answer(db, oldLeader.Id)));
        Assert.Equal(ServiceOutcome.Forbidden, await RunAsync(db => Answer(db, applicant.Id)));
        Assert.Equal(ServiceOutcome.Ok, await RunAsync(db => Answer(db, newLeader.Id)));

        await using var stored = postgres.CreateContext();
        Assert.Equal(accepts, await stored.TeamMembers.AnyAsync(m => m.TeamId == team.TeamId && m.UserId == applicant.Id));
        // The invitation is still the invited person's to answer.
        Assert.Equal(ServiceOutcome.Ok, await RunAsync(db => AcceptAsync(db, invitation)));
    }

    [Fact]
    public async Task Joining_a_team_keeps_the_invitations_this_person_sent_as_a_leader()
    {
        var (formerLeader, sent, own) = await ArrangeAsync(c =>
        {
            var formerLeader = c.AddUser();
            var sent = c.Invite(c.AddTeam(), c.AddUser());
            sent.InviterUserId = formerLeader.Id; // led that team once, and has left it
            return (formerLeader, sent, c.Invite(c.AddTeam(), formerLeader));
        });

        Assert.Equal(ServiceOutcome.Ok, await RunAsync(db => AcceptAsync(db, own, formerLeader.Id)));

        await using var db = postgres.CreateContext();
        Assert.Equal(InvitationStatus.Pending, (await db.TeamInvitations.FindAsync(sent.Id))!.Status);
    }

    [Theory]
    [InlineData("added", InvitationStatus.Accepted)]
    [InlineData("creates", InvitationStatus.Rejected)]
    public async Task Every_way_into_a_team_closes_the_open_invitations(string way, InvitationStatus forTheInvitingTeam)
    {
        var (team, user, inviting, other, elsewhere, category, members) = await ArrangeAsync(c =>
        {
            var (team, user) = (c.AddTeam(), c.AddUser());
            // The person takes part in another event as well, where nothing changes.
            var otherEvent = new Event
            {
                EventName = "Other", Status = EventStatus.Published, RegistrationStartDate = DateTime.UtcNow,
                RegistrationEndDate = DateTime.UtcNow, StartDate = DateTime.UtcNow, EndDate = DateTime.UtcNow
            };
            var otherCategory = new Category { CategoryName = "Web", EventId = otherEvent.EventId };
            c.Add(otherEvent);
            c.Add(otherCategory);
            var otherTeam = c.AddTeam();
            otherTeam.CategoryId = otherCategory.CategoryId;
            return (team, user, c.Invite(team, user), c.AskToJoin(c.AddTeam(), user), c.Invite(otherTeam, user),
                c.Category, new[] { c.AddUser().Id, c.AddUser().Id });
        });

        Assert.Equal(ServiceOutcome.Ok, await RunAsync(db => way == "added"
            ? AddMemberAsync(db, team, user)
            : CreateTeamAsync(db, user, category, "Own", members)));

        await using var db = postgres.CreateContext();
        async Task<InvitationStatus> StatusAsync(TeamInvitation i) => (await db.TeamInvitations.FindAsync(i.Id))!.Status;
        Assert.Equal(
            (forTheInvitingTeam, InvitationStatus.Rejected, InvitationStatus.Pending),
            (await StatusAsync(inviting), await StatusAsync(other), await StatusAsync(elsewhere)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Being_added_to_one_team_while_another_accepts_the_request_joins_only_one(bool addingIsFirst)
    {
        var (adding, accepting, user, request) = await ArrangeAsync(c =>
        {
            var (adding, accepting, user) = (c.AddTeam(), c.AddTeam(), c.AddUser());
            return (adding, accepting, user, c.AskToJoin(accepting, user));
        });
        Task<ServiceResult> Add(ApplicationDbContext db) => AddMemberAsync(db, adding, user);
        Task<ServiceResult> Accept(ApplicationDbContext db) => AcceptAsync(db, request);

        Assert.Equal(OnlyTheFirst, await OverlapAsync(addingIsFirst ? Add : Accept, addingIsFirst ? Accept : Add));

        await using var db = postgres.CreateContext();
        Assert.Equal((addingIsFirst ? adding : accepting).TeamId, (await db.TeamMembers.SingleAsync(m => m.UserId == user.Id)).TeamId);
        Assert.Equal(
            addingIsFirst ? InvitationStatus.Rejected : InvitationStatus.Accepted,
            (await db.TeamInvitations.FindAsync(request.Id))!.Status);
    }

    [Fact]
    public async Task Someone_removed_cannot_come_back_with_an_old_invitation()
    {
        var (team, user, invitation) = await ArrangeAsync(c =>
        {
            var (team, user) = (c.AddTeam(), c.AddUser());
            return (team, user, c.Invite(team, user));
        });

        Assert.Equal(ServiceOutcome.Ok, await RunAsync(db => AddMemberAsync(db, team, user)));
        Assert.Equal(ServiceOutcome.Ok, await RunAsync(db =>
            WithTeamServiceAsync(db, s => s.RemoveMemberAsync(team.LeaderId, team.TeamId, user.Id))));

        Assert.Equal(ServiceOutcome.BadRequest, await RunAsync(db => AcceptAsync(db, invitation)));
        Assert.Equal(1, await CountMembersAsync(team));
    }

    private static Task<ServiceResult> RenameAsync(ApplicationDbContext db, Team team, string name) =>
        WithTeamServiceAsync(db, s => s.UpdateTeamAsync(team.LeaderId, team.TeamId, new UpdateTeamRequest { TeamName = name }));

    [Theory]
    [InlineData("ĐỘI SAO", false)]
    [InlineData(" Đội Sao ", false)]
    [InlineData("ĐỘI SAO", true)]
    [InlineData(" Đội Sao ", true)]
    public async Task Two_teams_never_end_up_with_the_same_name(string name, bool secondIsNew)
    {
        var (one, two, leader, category, members) = await ArrangeAsync(c =>
            (c.AddTeam(), c.AddTeam(), c.AddUser(), c.Category, new[] { c.AddUser().Id, c.AddUser().Id }));
        Task<ServiceResult> Second(ApplicationDbContext db) =>
            secondIsNew ? CreateTeamAsync(db, leader, category, name, members) : RenameAsync(db, two, name);

        Assert.Equal(OnlyTheFirst, await OverlapAsync(db => RenameAsync(db, one, "Đội Sao"), Second));
        Assert.Equal(ServiceOutcome.BadRequest, await RunAsync(Second)); // nor later
        Assert.Equal(ServiceOutcome.Ok, await RunAsync(db => RenameAsync(db, one, " đội sao "))); // its own name

        await using var db = postgres.CreateContext();
        Assert.Equal("đội sao", (await db.Teams.FindAsync(one.TeamId))!.TeamName);
    }

    [Fact]
    public async Task A_new_team_is_stored_without_spaces_around_its_name()
    {
        var (leader, category, members) = await ArrangeAsync(c =>
            (c.AddUser(), c.Category, new[] { c.AddUser().Id, c.AddUser().Id }));

        Assert.Equal(ServiceOutcome.Ok, await RunAsync(db => CreateTeamAsync(db, leader, category, " Orion ", members)));

        await using var db = postgres.CreateContext();
        Assert.Equal("Orion", (await db.Teams.SingleAsync(t => t.CategoryId == category.CategoryId)).TeamName);
    }

    // ---- One team adds someone while another writes to them ----

    [Theory]
    [InlineData("invite", true)]
    [InlineData("ask", true)]
    [InlineData("create", true)]
    [InlineData("invite", false)]
    [InlineData("ask", false)]
    [InlineData("create", false)]
    public async Task Someone_who_joins_a_team_has_no_open_invitation_left(string kind, bool joiningIsFirst)
    {
        var (joined, other, user, leader, peer, category) = await ArrangeAsync(c =>
            (c.AddTeam(), c.AddTeam(), c.AddUser(), c.AddUser(), c.AddUser(), c.Category));
        Task<ServiceResult> Join(ApplicationDbContext db) => AddMemberAsync(db, joined, user);
        Task<ServiceResult> Write(ApplicationDbContext db) => kind switch
        {
            "invite" => InviteAsync(db, other, user),
            "ask" => AskAsync(db, other, user),
            _ => CreateTeamAsync(db, leader, category, "New", [user.Id, peer.Id])
        };

        var outcomes = await OverlapAsync(joiningIsFirst ? Join : Write, joiningIsFirst ? Write : Join);

        Assert.Equal(joiningIsFirst ? OnlyTheFirst : (ServiceOutcome.Ok, ServiceOutcome.Ok), outcomes);
        await using var db = postgres.CreateContext();
        Assert.Equal(
            joiningIsFirst ? [] : new[] { InvitationStatus.Rejected },
            await db.TeamInvitations.Where(i => i.JoiningUserId == user.Id).Select(i => i.Status).ToArrayAsync());
        Assert.Equal(2, await CountMembersAsync(joined));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Creating_a_team_while_being_added_to_another_leaves_the_leader_in_one(bool joiningIsFirst)
    {
        var (joined, user, members, category) = await ArrangeAsync(c =>
            (c.AddTeam(), c.AddUser(), new[] { c.AddUser().Id, c.AddUser().Id }, c.Category));
        Task<ServiceResult> Join(ApplicationDbContext db) => AddMemberAsync(db, joined, user);
        Task<ServiceResult> Create(ApplicationDbContext db) => CreateTeamAsync(db, user, category, "New", members);

        Assert.Equal(OnlyTheFirst, await OverlapAsync(joiningIsFirst ? Join : Create, joiningIsFirst ? Create : Join));

        await using var db = postgres.CreateContext();
        Assert.Equal(1, await db.TeamMembers.CountAsync(m => m.UserId == user.Id));
    }

    [Theory]
    [InlineData("cancel", true)]
    [InlineData("reject", true)]
    [InlineData("disband", true)]
    [InlineData("cancel", false)]
    [InlineData("reject", false)]
    [InlineData("disband", false)]
    public async Task An_invitation_keeps_the_first_answer_it_got(string kind, bool joiningIsFirst)
    {
        var (joined, other, user, invitation) = await ArrangeAsync(c =>
        {
            var (joined, other, user) = (c.AddTeam(), c.AddTeam(), c.AddUser());
            return (joined, other, user, c.Invite(other, user));
        });
        Task<ServiceResult> Join(ApplicationDbContext db) => AddMemberAsync(db, joined, user);
        Task<ServiceResult> Close(ApplicationDbContext db) => kind switch
        {
            "cancel" => Matchmaking(db).CancelInvitationAsync(other.LeaderId, invitation.Id),
            "reject" => Matchmaking(db).RejectInvitationAsync(user.Id, invitation.Id),
            _ => WithTeamServiceAsync(db, s => s.LeaveTeamAsync(other.LeaderId, other.TeamId))
        };

        var outcomes = await OverlapAsync(joiningIsFirst ? Join : Close, joiningIsFirst ? Close : Join);

        // A team can still be disbanded, but the invitation was settled before that.
        Assert.Equal(joiningIsFirst && kind != "disband" ? OnlyTheFirst : (ServiceOutcome.Ok, ServiceOutcome.Ok), outcomes);
        Assert.Equal(
            joiningIsFirst || kind == "reject" ? InvitationStatus.Rejected : InvitationStatus.Cancelled,
            (await StoredInvitationsAsync(other)).Single().Status);
    }

    [Fact]
    public async Task Several_people_are_locked_in_one_order()
    {
        // The higher id is stored first, and found first without an index, so only the query puts them in order.
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() }.OrderByDescending(id => id.ToString()).ToArray();
        foreach (var id in ids)
            await ArrangeAsync(c => c.AddUser().Id = id);
        await using var holder = postgres.CreateContext();
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlAsync(EventLock.People(ids[1]));

        await using var other = postgres.CreateContext();
        await using var waiting = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlRawAsync(
            "SET LOCAL enable_indexscan = off; SET LOCAL enable_indexonlyscan = off; SET LOCAL enable_bitmapscan = off");
        var both = other.Database.ExecuteSqlAsync(EventLock.People(ids));
        await SaveGate.UntilWaitingOrDoneAsync(postgres, both);

        // Whoever waits for the lower id does not hold the higher one yet.
        await holder.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Users" WHERE "Id" = {ids[0]} FOR NO KEY UPDATE NOWAIT""");
        await held.CommitAsync();
        await both;
    }
}
