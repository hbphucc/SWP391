using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Judge;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Services.Interfaces;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

/// <summary>Two admins who change the same judge, from screens that were opened at different times.</summary>
[Collection(PostgresCollection.Name)]
public class JudgeAssignmentTests(PostgresFixture postgres)
{
    private readonly FakeNotificationService _notifications = new();

    private sealed record Scene(Guid RoundId, Guid CategoryId, Guid[] Teams, Guid JudgeId, Guid OtherJudgeId, Guid RosterId);

    private sealed record Services(JudgeAssignmentService Judges, RoundStaffService Roster, MentorAdminService Mentors);

    private ApplicationDbContext Open(string? database) =>
        database == null ? postgres.CreateContext() : PostgresFixture.CreateContext(database);

    /// <summary>Three teams in a round, and two people on its roster who may judge them.</summary>
    private async Task<Scene> ArrangeAsync(string? database = null)
    {
        await using var db = Open(database);
        var competition = new Competition(db);
        var round = competition.AddRound();
        var teams = Enumerable.Range(1, 3).Select(n => competition.AddTeam($"Team {n}")).ToList();
        teams.ForEach(t => t.CurrentRoundId = round.RoundId);

        var roleId = await db.Roles.Where(r => r.Name == "Judge").Select(r => (Guid?)r.Id).SingleOrDefaultAsync();
        if (roleId == null)
        {
            var role = new IdentityRole<Guid>("Judge") { Id = Guid.NewGuid(), NormalizedName = "JUDGE" };
            db.Add(role);
            roleId = role.Id;
        }

        var roster = new List<RoundStaffAssignment>();
        foreach (var judge in new[] { competition.AddUser(), competition.AddUser() })
        {
            db.Add(new IdentityUserRole<Guid> { UserId = judge.Id, RoleId = roleId.Value });
            competition.Event.RegisteredJudges.Add(judge);
            roster.Add(new RoundStaffAssignment { RoundId = round.RoundId, UserId = judge.Id, Role = RoundStaffRole.Judge });
        }
        db.AddRange(roster);
        await competition.SaveAsync();
        return new Scene(
            round.RoundId, competition.Category.CategoryId, [.. teams.Select(t => t.TeamId)],
            roster[0].UserId, roster[1].UserId, roster[0].Id);
    }

    private async Task AddToRosterAsync(Guid roundId, Guid userId, RoundStaffRole role)
    {
        await using var db = postgres.CreateContext();
        db.Add(new RoundStaffAssignment { RoundId = roundId, UserId = userId, Role = role });
        await db.SaveChangesAsync();
    }

    private async Task<ServiceResult> RunAsync(ApplicationDbContext db, Func<Services, Task<ServiceResult>> act)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(db);
        services.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole<Guid>>().AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        var users = provider.GetRequiredService<UserManager<ApplicationUser>>();
        return await act(new Services(
            new JudgeAssignmentService(db, users, _notifications, NullLogger<JudgeAssignmentService>.Instance),
            new RoundStaffService(db, users, NullLogger<RoundStaffService>.Instance),
            new MentorAdminService(db, NullLogger<MentorAdminService>.Instance)));
    }

    private async Task<ServiceResult> RunAsync(Func<Services, Task<ServiceResult>> act)
    {
        await using var db = postgres.CreateContext();
        return await RunAsync(db, act);
    }

    /// <summary>What an admin saves from a screen that showed the assignments <paramref name="seen"/>.</summary>
    private Func<Services, Task<ServiceResult>> Save(Scene scene, Guid judgeId, Guid[] seen, params int[] teams) =>
        s => s.Judges.CreateAssignmentAsync(new CreateJudgeAssignmentRequest
        {
            JudgeId = judgeId, RoundId = scene.RoundId, CategoryId = scene.CategoryId,
            TeamIds = [.. teams.Select(n => scene.Teams[n - 1])], ExpectedAssignmentIds = [.. seen]
        });

    /// <summary>The assignments as the screen gets them, and the numbers of the teams in them (0 is the whole track).</summary>
    private async Task<(Guid[] Ids, List<int> Teams)> StoredAsync(Scene scene, Guid? judgeId = null, string? database = null)
    {
        await using var db = Open(database);
        var stored = await db.JudgeAssignments
            .Where(a => a.RoundId == scene.RoundId && a.JudgeId == (judgeId ?? scene.JudgeId)).ToListAsync();
        return ([.. stored.Select(a => a.AssignmentId)],
            [.. stored.Select(a => a.TeamId == null ? 0 : Array.IndexOf(scene.Teams, a.TeamId.Value) + 1).Order()]);
    }

    private static string? CodeOf(ServiceResult result) => (result.Body as ApiError)?.Code;

    [Fact]
    public async Task The_second_admin_to_save_is_told_instead_of_undoing_the_first()
    {
        var scene = await ArrangeAsync();
        await RunAsync(Save(scene, scene.JudgeId, [], 1));
        var (seen, _) = await StoredAsync(scene); // both admins open the screen now
        Assert.Equal(ServiceOutcome.Ok, (await RunAsync(Save(scene, scene.JudgeId, seen, 1, 2))).Outcome);
        _notifications.Recipients.Clear();

        foreach (var teams in new int[][] { [1, 3], [] }) // some teams, or the whole track
            Assert.Equal("AssignmentChanged", CodeOf(await RunAsync(Save(scene, scene.JudgeId, seen, teams))));
        Assert.Equal([1, 2], (await StoredAsync(scene)).Teams);
        Assert.Empty(_notifications.Recipients);

        // After a refresh the second admin sees both teams and can add the third.
        (seen, _) = await StoredAsync(scene);
        Assert.Equal(ServiceOutcome.Ok, (await RunAsync(Save(scene, scene.JudgeId, seen, 1, 2, 3))).Outcome);
        Assert.Equal([1, 2, 3], (await StoredAsync(scene)).Teams);
        Assert.Equal([scene.JudgeId], _notifications.Recipients);
    }

    [Theory]
    [InlineData(true)]  // the judge has a team already
    [InlineData(false)] // or nothing, so there is no assignment to lock
    public async Task Of_two_admins_who_save_at_once_one_wins(bool hasTeam)
    {
        var scene = await ArrangeAsync();
        if (hasTeam) await RunAsync(Save(scene, scene.JudgeId, [], 1));
        var (seen, _) = await StoredAsync(scene);
        _notifications.Recipients.Clear();

        var (first, second) = await SaveGate.OverlapAsync(
            postgres,
            db => RunAsync(db, Save(scene, scene.JudgeId, seen, 1, 2)),
            db => RunAsync(db, Save(scene, scene.JudgeId, seen, 1, 3)));

        Assert.Equal((ServiceOutcome.Ok, "AssignmentChanged"), (first.Outcome, CodeOf(second)));
        Assert.Equal([1, 2], (await StoredAsync(scene)).Teams);
        Assert.Equal([scene.JudgeId], _notifications.Recipients);
    }

    [Fact]
    public async Task Two_admins_can_change_two_judges_at_once()
    {
        var scene = await ArrangeAsync();

        var (first, second) = await SaveGate.OverlapAsync(
            postgres,
            db => RunAsync(db, Save(scene, scene.JudgeId, [], 1)),
            db => RunAsync(db, Save(scene, scene.OtherJudgeId, [], 1, 2)));

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.Ok), (first.Outcome, second.Outcome));
        Assert.Equal([1], (await StoredAsync(scene)).Teams);
        Assert.Equal([1, 2], (await StoredAsync(scene, scene.OtherJudgeId)).Teams);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_assignment_removed_by_someone_else_does_not_come_back(bool throughTheRoster)
    {
        var scene = await ArrangeAsync();
        await RunAsync(Save(scene, scene.JudgeId, [], 1));
        var (seen, _) = await StoredAsync(scene);

        var (first, second) = await SaveGate.OverlapAsync(
            postgres,
            db => RunAsync(db, s => throughTheRoster
                ? s.Roster.DeactivateAsync(scene.RosterId)
                : s.Judges.DeleteAssignmentAsync(seen[0])),
            db => RunAsync(db, Save(scene, scene.JudgeId, seen, 1, 2)));

        Assert.Equal((ServiceOutcome.Ok, "AssignmentChanged"), (first.Outcome, CodeOf(second)));
        Assert.Empty((await StoredAsync(scene)).Teams);
    }

    [Fact]
    public async Task A_judge_taken_off_the_roster_keeps_nothing_that_was_being_saved()
    {
        var scene = await ArrangeAsync();

        var (first, second) = await SaveGate.OverlapAsync(
            postgres,
            db => RunAsync(db, Save(scene, scene.JudgeId, [], 1)),
            db => RunAsync(db, s => s.Roster.DeactivateAsync(scene.RosterId)));

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.Ok), (first.Outcome, second.Outcome));
        Assert.Empty((await StoredAsync(scene)).Teams);
        // And nobody can be given teams without being on the roster.
        Assert.Equal(ServiceOutcome.BadRequest, (await RunAsync(Save(scene, scene.JudgeId, [], 1))).Outcome);
    }

    [Fact]
    public async Task Removing_from_an_old_screen_does_not_remove_what_was_saved_since()
    {
        var scene = await ArrangeAsync();
        await RunAsync(Save(scene, scene.JudgeId, [], 1));
        var (seen, _) = await StoredAsync(scene);

        var (first, second) = await SaveGate.OverlapAsync(
            postgres,
            db => RunAsync(db, Save(scene, scene.JudgeId, seen, 1, 2)),
            db => RunAsync(db, s => s.Judges.DeleteAssignmentAsync(seen[0])));

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.NotFound), (first.Outcome, second.Outcome));
        Assert.Equal([1, 2], (await StoredAsync(scene)).Teams);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Nobody_becomes_judge_and_mentor_of_a_team_at_once(bool judgeIsFirst, bool wholeTrack)
    {
        var scene = await ArrangeAsync();
        await AddToRosterAsync(scene.RoundId, scene.JudgeId, RoundStaffRole.Mentor);

        Task<ServiceResult> Judge(ApplicationDbContext db) => RunAsync(db, Save(scene, scene.JudgeId, [], 1));
        Task<ServiceResult> Mentor(ApplicationDbContext db) => RunAsync(db, s => wholeTrack
            ? s.Mentors.AssignMentorToCategoryAsync(null, scene.JudgeId, scene.RoundId, scene.CategoryId)
            : s.Mentors.AssignMentorAsync(null, scene.JudgeId, scene.RoundId, scene.Teams[0]));
        var (first, second) = await SaveGate.OverlapAsync<ServiceResult>(
            postgres, judgeIsFirst ? Judge : Mentor, judgeIsFirst ? Mentor : Judge);

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.BadRequest), (first.Outcome, second.Outcome));
    }

    [Theory]
    [InlineData("this team", false)]
    [InlineData("another team", true)]
    [InlineData("another track", true)]
    [InlineData("the whole track", false)]
    [InlineData("the whole track in the next round", false)] // the team may get there, and could not be scored
    public async Task A_judge_can_mentor_only_a_team_they_do_not_judge(string judges, bool allowed)
    {
        var scene = await ArrangeAsync();
        await AddToRosterAsync(scene.RoundId, scene.JudgeId, RoundStaffRole.Mentor);
        await AddToRosterAsync(scene.RoundId, scene.OtherJudgeId, RoundStaffRole.Mentor);
        var judged = scene;
        if (judges.EndsWith("next round"))
        {
            await using var db = postgres.CreateContext();
            var eventId = (await db.Rounds.FindAsync(scene.RoundId))!.EventId;
            var next = new Round { RoundName = "Next", RoundOrder = 2, EventId = eventId };
            db.Add(next);
            await db.SaveChangesAsync();
            await AddToRosterAsync(next.RoundId, scene.JudgeId, RoundStaffRole.Judge);
            judged = scene with { RoundId = next.RoundId };
        }
        if (judges == "another track")
        {
            await using var db = postgres.CreateContext();
            var track = new Category { CategoryName = "Mobile", EventId = (await db.Rounds.FindAsync(scene.RoundId))!.EventId };
            db.Add(track);
            await db.SaveChangesAsync();
            judged = scene with { CategoryId = track.CategoryId };
        }
        int[] teams = judges switch { "this team" => [1], "another team" => [2], _ => [] };
        Assert.Equal(ServiceOutcome.Ok, (await RunAsync(Save(judged, scene.JudgeId, [], teams))).Outcome);
        Task<ServiceResult> Mentor(Guid userId) =>
            RunAsync(s => s.Mentors.AssignMentorAsync(null, userId, scene.RoundId, scene.Teams[0]));
        Assert.Equal(ServiceOutcome.Ok, (await Mentor(scene.OtherJudgeId)).Outcome);

        Assert.Equal(allowed ? ServiceOutcome.Ok : ServiceOutcome.BadRequest, (await Mentor(scene.JudgeId)).Outcome);

        // A refusal leaves the mentor the team had.
        await using var check = postgres.CreateContext();
        var mentor = await check.MentorAssignments.SingleAsync(a => a.TeamId == scene.Teams[0] && a.IsActive);
        Assert.Equal(allowed ? scene.JudgeId : scene.OtherJudgeId, mentor.MentorUserId);
    }

    [Fact]
    public async Task Someone_added_to_the_roster_twice_at_once_is_on_it_once()
    {
        var scene = await ArrangeAsync();
        await RunAsync(s => s.Roster.DeactivateAsync(scene.RosterId));
        await using (var db = postgres.CreateContext())
            await db.RoundStaffAssignments.Where(a => a.Id == scene.RosterId).ExecuteDeleteAsync();
        Task<ServiceResult> Add(ApplicationDbContext db) =>
            RunAsync(db, s => s.Roster.AssignAsync(null, scene.JudgeId, scene.RoundId, RoundStaffRole.Judge));

        var (first, second) = await SaveGate.OverlapAsync(postgres, Add, Add);

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.Ok), (first.Outcome, second.Outcome));
        await using var check = postgres.CreateContext();
        Assert.Equal(1, await check.RoundStaffAssignments.CountAsync(a => a.RoundId == scene.RoundId && a.UserId == scene.JudgeId));
    }

    [Fact]
    public async Task The_api_wants_to_know_what_the_screen_showed_and_answers_409_when_it_is_old()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var app = new ApiFactory(database);
        var (admin, _) = await app.SignInAsync("Admin");
        var scene = await ArrangeAsync(database);
        Task<HttpResponseMessage> Post(object? expected) => admin.PostAsJsonAsync("/api/admin/judge-assignments", new
        {
            scene.JudgeId, scene.RoundId, scene.CategoryId, teamIds = new[] { scene.Teams[0] }, expectedAssignmentIds = expected
        });

        Assert.Equal(HttpStatusCode.BadRequest, (await Post(null)).StatusCode);
        Assert.Empty((await StoredAsync(scene, database: database)).Teams);
        Assert.Equal(HttpStatusCode.OK, (await Post(Array.Empty<Guid>())).StatusCode);

        var old = await Post(Array.Empty<Guid>());
        Assert.Equal(HttpStatusCode.Conflict, old.StatusCode);
        Assert.Equal("AssignmentChanged", (await old.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        var listed = await admin.GetFromJsonAsync<JsonElement>($"/api/admin/judge-assignments?roundId={scene.RoundId}");
        var shown = listed[0].GetProperty("assignmentIds").EnumerateArray().Select(id => id.GetGuid()).ToArray();
        Assert.Equal(HttpStatusCode.OK, (await Post(shown)).StatusCode);
    }
}
