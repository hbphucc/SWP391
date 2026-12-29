using System.Text.Json;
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

/// <summary>Lists whose filtering and counting is left to the database.</summary>
[Collection(PostgresCollection.Name)]
public class ListTests(PostgresFixture postgres)
{
    private static List<JsonElement> Rows(ServiceResult result) =>
        JsonSerializer.SerializeToElement(result.Body).EnumerateArray().ToList();

    [Fact]
    public async Task Events_are_counted_and_hidden_ones_stay_hidden()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var second = competition.AddRound();
        var first = competition.AddRound();
        (first.RoundOrder, second.RoundOrder) = (1, 2);
        competition.AddSubmission(competition.AddTeam(), first);
        competition.AddTeam();
        await competition.SaveAsync();
        var id = competition.Event.EventId;
        var events = new EventService(
            new EventRepository(db), db, new FakeAuditLogService(), NullLogger<EventService>.Instance);

        var listed = Assert.Single(await events.GetAllEventsAsync(includeNonPublic: false), e => e.EventId == id);
        var opened = await events.GetEventByIdAsync(id, includeNonPublic: false);

        Assert.Equal(JsonSerializer.Serialize(listed), JsonSerializer.Serialize(opened));
        Assert.True(listed.HasSubmissions);
        Assert.Equal("Ongoing", listed.Status);
        Assert.Equal(2, Assert.Single(listed.Categories).TeamCount);
        Assert.Equal([(first.RoundId, true), (second.RoundId, false)], listed.Rounds.Select(r => (r.RoundId, r.HasSubmissions)));

        foreach (var hidden in new[] { EventStatus.Draft, EventStatus.Cancelled })
        {
            competition.Event.Status = hidden;
            await competition.SaveAsync();
            Assert.DoesNotContain(await events.GetAllEventsAsync(includeNonPublic: false), e => e.EventId == id);
            Assert.Null(await events.GetEventByIdAsync(id, includeNonPublic: false));
            Assert.Contains(await events.GetAllEventsAsync(includeNonPublic: true), e => e.EventId == id);
            Assert.NotNull(await events.GetEventByIdAsync(id, includeNonPublic: true));
        }
    }

    [Fact]
    public async Task Teams_to_join_are_those_with_room_that_the_student_is_not_in()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var student = competition.AddUser();
        var asked = competition.AddTeam(memberCount: 4);
        competition.AskToJoin(asked, student);
        var refused = competition.AddTeam();
        competition.AskToJoin(refused, student).Status = InvitationStatus.Rejected;
        var other = competition.AddTeam();
        competition.AskToJoin(other, competition.AddUser());
        competition.AddTeam(memberCount: 5);
        competition.AddTeam(leader: student);
        competition.AddTeam().Status = TeamStatus.Approved;
        await competition.SaveAsync();
        var leader = (await db.Users.FindAsync(asked.LeaderId))!;
        leader.FullName = "The leader";
        await competition.SaveAsync();

        var result = await new TeamService(
                db, new FakeNotificationService(), null!, NullLogger<TeamService>.Instance)
            .GetRecruitingTeamsAsync(student.Id);

        // Other tests leave teams of their own in the same database.
        var teams = ((List<RecruitingTeamDto>)result.Body!)
            .Where(t => db.Teams.Any(team => team.TeamId == t.TeamId && team.CategoryId == competition.Category.CategoryId))
            .ToDictionary(t => t.TeamId);
        Assert.Equal(new HashSet<Guid> { asked.TeamId, refused.TeamId, other.TeamId }, teams.Keys.ToHashSet());
        Assert.True(teams[asked.TeamId].HasPendingRequest);
        Assert.False(teams[refused.TeamId].HasPendingRequest);
        Assert.False(teams[other.TeamId].HasPendingRequest);
        Assert.Equal(("The leader", 4, 4), (teams[asked.TeamId].LeaderName, teams[asked.TeamId].MemberCount, teams[asked.TeamId].Members.Count));
    }

    [Fact]
    public async Task The_scoring_queue_shows_how_far_each_judge_is()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        var code = competition.AddCriteria(round, weight: 50, maxScore: 10);
        var pitch = competition.AddCriteria(round, weight: 50, maxScore: 10);
        var (judge, colleague) = (competition.AddJudge(round), competition.AddJudge(round));
        Submission Submitted() => competition.AddSubmission(competition.AddTeam(), round);
        var (untouched, drafted, locked, changed) = (Submitted(), Submitted(), Submitted(), Submitted());
        competition.AddScore(untouched, colleague, code, 5);
        competition.AddScore(drafted, judge, code, 5);
        competition.AddScore(drafted, judge, pitch, 5, isLocked: false);
        competition.AddScore(locked, judge, code, 5);
        competition.AddScore(locked, colleague, code, 5, isLocked: false);
        competition.AddScore(changed, judge, code, 5, isLocked: false);
        changed.Revision++; // after the draft
        await competition.SaveAsync();

        async Task<Dictionary<Guid, string>> QueueAsync(Guid userId, bool isAdmin) => Rows(
                await new SubmissionService(
                        db, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<SubmissionService>.Instance)
                    .GetScoringQueueAsync(userId, isAdmin))
            .Where(row => row.GetProperty("round").GetProperty("RoundId").GetGuid() == round.RoundId)
            .ToDictionary(row => row.GetProperty("SubmissionId").GetGuid(), row => row.GetProperty("status").GetString()!);

        Assert.Equal(
            new Dictionary<Guid, string>
            {
                [untouched.SubmissionId] = "pending",
                [drafted.SubmissionId] = "scored",
                [locked.SubmissionId] = "locked",
                [changed.SubmissionId] = "pending"
            },
            await QueueAsync(judge.Id, isAdmin: false));

        // An admin sees the marks of all judges.
        var all = await QueueAsync(Guid.NewGuid(), isAdmin: true);
        Assert.Equal(("locked", "scored"), (all[untouched.SubmissionId], all[locked.SubmissionId]));
        Assert.Empty(await QueueAsync(Guid.NewGuid(), isAdmin: false));
    }

    [Fact]
    public async Task An_admin_can_list_the_teams_of_one_event_or_in_one_state()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var pending = competition.AddTeam(memberCount: 2);
        var approved = competition.AddTeam();
        approved.Status = TeamStatus.Approved;
        await competition.SaveAsync();
        var elsewhere = new Competition(db);
        var another = elsewhere.AddTeam();
        await elsewhere.SaveAsync();

        async Task<HashSet<Guid>> TeamsAsync(Guid? eventId, TeamStatus? status) => Rows(
                await new AdminTeamService(
                        db, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<AdminTeamService>.Instance)
                    .GetTeamsAsync(eventId, status))
            .Select(row => row.GetProperty("TeamId").GetGuid()).ToHashSet();

        var eventId = competition.Event.EventId;
        Assert.Equal([pending.TeamId, approved.TeamId], await TeamsAsync(eventId, null));
        Assert.Equal([pending.TeamId], await TeamsAsync(eventId, TeamStatus.Pending));

        var waiting = await TeamsAsync(null, TeamStatus.Pending);
        Assert.Contains(another.TeamId, waiting);
        Assert.DoesNotContain(approved.TeamId, waiting);
        Assert.Contains(approved.TeamId, await TeamsAsync(null, null));
    }

    [Fact]
    public async Task A_broadcast_is_listed_once_with_everyone_it_reached()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var people = new[] { competition.AddUser(), competition.AddUser(), competition.AddUser() };
        var (older, newer) = (Guid.NewGuid(), Guid.NewGuid());
        void Broadcast(Guid id, DateTime sentAt, params ApplicationUser[] to)
        {
            foreach (var user in to)
                competition.Add(new Notification
                {
                    UserId = user.Id, Title = "The same title", Message = "The same message", Type = "info",
                    IsBroadcast = true, BroadcastId = id, CreatedAt = sentAt
                });
        }
        Broadcast(older, DateTime.UtcNow.AddMinutes(-5), people);
        Broadcast(newer, DateTime.UtcNow, people[0]);
        competition.Add(new Notification { UserId = people[0].Id, Title = "Only for one", Message = "Not a broadcast" });
        await competition.SaveAsync();

        var rows = Rows(await new NotificationInboxService(db, null!).GetBroadcastHistoryAsync());

        Assert.Equal(
            [(newer, 1), (older, 3)],
            rows.Select(r => (r.GetProperty("BroadcastId").GetGuid(), r.GetProperty("RecipientCount").GetInt32())));
        Assert.All(rows, r => Assert.Equal("The same title", r.GetProperty("Title").GetString()));
    }
}
