using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

/// <summary>What people see of a team, and what they are told when they cannot do something to it.</summary>
[Collection(PostgresCollection.Name)]
public sealed class TeamApiTests(PostgresFixture postgres)
{
    /// <summary>An application with one event, its own database, and a way to sign people in.</summary>
    private sealed class Site(ApiFactory api, ApplicationDbContext db) : IAsyncDisposable
    {
        public ApplicationDbContext Db => db;
        public Competition Event { get; } = new(db);

        public async Task<(HttpClient Client, ApplicationUser User)> SignInAsync(string role = "Member")
        {
            var (client, id) = await api.SignInAsync(role);
            return (client, await db.Users.SingleAsync(u => u.Id == id));
        }

        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            await api.DisposeAsync();
        }
    }

    private async Task<Site> StartAsync()
    {
        var database = await postgres.CreateDatabaseAsync();
        var api = new ApiFactory(database);
        api.CreateBrowser(); // starts it, which creates the tables and the roles
        return new Site(api, PostgresFixture.CreateContext(database));
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task RefusedAsync(HttpStatusCode status, string message, Task<HttpResponseMessage> request)
    {
        var response = await request;
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((status, message), (response.StatusCode, body.GetProperty("message").GetString()));
    }

    private static string? Text(JsonElement row, string property) => row.GetProperty(property).GetString();

    /// <summary>Everything in the answer, to compare two. The members come in no particular order.</summary>
    private static IEnumerable<string> Parts(JsonElement team) =>
        team.EnumerateObject()
            .Select(p => p.Name == "members"
                ? string.Join(",", p.Value.EnumerateArray().Select(m => m.GetRawText()).Order())
                : $"{p.Name}: {p.Value.GetRawText()}");

    private static bool IsNull(JsonElement row, string property) =>
        row.GetProperty(property).ValueKind == JsonValueKind.Null;

    [Fact]
    public async Task Team_page_shows_its_people_to_members_and_staff_only()
    {
        await using var site = await StartAsync();
        var (leader, leaderUser) = await site.SignInAsync();
        var (outsider, _) = await site.SignInAsync();
        var (admin, _) = await site.SignInAsync("Admin");
        var round = site.Event.AddRound();
        var task = new Document { FileName = "task.pdf", EventId = site.Event.Event.EventId };
        site.Event.Add(task);
        round.PromptDocumentId = task.DocumentId;
        var team = site.Event.AddTeam(memberCount: 3, leader: leaderUser);
        (team.Status, team.CurrentRoundId) = (TeamStatus.Approved, round.RoundId);
        var (mentor, invited) = (site.Event.AddUser(), site.Event.AddUser());
        site.Event.AddMentor(mentor, team, round);
        site.Event.Add(new MentorAssignment { MentorUserId = invited.Id, TeamId = team.TeamId });
        site.Event.AddJudge(round);
        var ownJudge = site.Event.AddJudge(round, team);
        site.Event.AddSubmission(team, round).RepositoryUrl = "https://example.com/repo";
        await site.Event.SaveAsync();
        site.Db.MentorAssignments.Local.Single(a => a.MentorUserId == mentor.Id).Notes = "Well done";
        await site.Event.SaveAsync();
        var path = $"/api/teams/{team.TeamId}";

        var page = await GetAsync(leader, path);

        Assert.Equal(("Approved", team.TeamName), (Text(page, "status"), Text(page, "teamName")));
        Assert.Equal(site.Event.Event.EventId, page.GetProperty("category").GetProperty("eventId").GetGuid());
        Assert.Equal("Round 1", Text(page.GetProperty("currentRound"), "roundName"));
        Assert.Equal(3, page.GetProperty("members").GetArrayLength());
        Assert.Equal("Leader", Text(page.GetProperty("members").EnumerateArray().Single(m => m.GetProperty("id").GetGuid() == leaderUser.Id), "role"));
        var work = Assert.Single(page.GetProperty("submissions").EnumerateArray());
        Assert.Equal(("https://example.com/repo", "Round 1"), (Text(work, "repositoryUrl"), Text(work, "roundName")));
        Assert.Equal(mentor.Id, page.GetProperty("mentor").GetProperty("id").GetGuid());
        Assert.Equal("Well done", Text(page, "mentorNotes"));
        Assert.Equal(invited.FullName, Text(page.GetProperty("pendingMentorInvite"), "mentorName"));
        // Of the two judges, the one who has only this team.
        Assert.Equal(ownJudge.Id, page.GetProperty("judge").GetProperty("id").GetGuid());
        Assert.Equal(("Ongoing", "task.pdf"), (Text(page, "eventStatus"), Text(page, "promptFileName")));
        Assert.Equal(task.DocumentId, page.GetProperty("promptDocumentId").GetGuid());

        Assert.Equal(Parts(page), Parts(await GetAsync(admin, path)));
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path)).StatusCode);
        await RefusedAsync(HttpStatusCode.NotFound, "Team not found.", admin.GetAsync($"/api/teams/{Guid.NewGuid()}"));

        foreach (var (status, seesTask, seesStaff) in new[]
                 {
                     (TeamStatus.Pending, false, true), (TeamStatus.Active, true, true), (TeamStatus.Champion, true, true),
                     (TeamStatus.Rejected, false, false), (TeamStatus.Eliminated, false, false), (TeamStatus.Withdrawn, false, false)
                 })
        {
            team.Status = status;
            await site.Event.SaveAsync();
            page = await GetAsync(leader, path);
            Assert.All(["promptDocumentId", "promptFileName"], name => Assert.Equal(!seesTask, IsNull(page, name)));
            Assert.All(
                ["mentor", "mentorNotes", "pendingMentorInvite", "judge"], name => Assert.Equal(!seesStaff, IsNull(page, name)));
        }
    }

    [Fact]
    public async Task Mentors_and_judges_list_the_teams_they_were_given()
    {
        await using var site = await StartAsync();
        var (mentor, mentorUser) = await site.SignInAsync("Mentor");
        var (judge, judgeUser) = await site.SignInAsync("Judge");
        var (first, second) = (site.Event.AddRound(), site.Event.AddRound());
        var task = new Document { FileName = "task.pdf", EventId = site.Event.Event.EventId };
        site.Event.Add(task);
        first.PromptDocumentId = task.DocumentId;
        var otherCategory = new Category { CategoryName = "Games", EventId = site.Event.Event.EventId };
        site.Event.Add(otherCategory);
        Team Add(string name, Round round, Category? category = null)
        {
            var team = site.Event.AddTeam(name, memberCount: 2);
            (team.Status, team.CurrentRoundId) = (TeamStatus.Approved, round.RoundId);
            team.CategoryId = (category ?? site.Event.Category).CategoryId;
            return team;
        }
        var (inRound, moved) = (Add("In round", first), Add("Moved on", second));
        var (single, elsewhere) = (Add("Single", second, otherCategory), Add("Elsewhere", first, otherCategory));
        site.Event.AddMentor(mentorUser, inRound, first);
        site.Event.AddMentor(mentorUser, moved, second, isActive: false);
        site.Event.AddMentor(site.Event.AddUser(), elsewhere, first);
        site.Event.Add(new JudgeAssignment { JudgeId = judgeUser.Id, RoundId = first.RoundId, CategoryId = site.Event.Category.CategoryId });
        site.Event.Add(new JudgeAssignment
        {
            JudgeId = judgeUser.Id, RoundId = first.RoundId, CategoryId = otherCategory.CategoryId, TeamId = single.TeamId
        });
        await site.Event.SaveAsync();

        var mentored = Assert.Single((await GetAsync(mentor, "/api/teams/mentoring")).EnumerateArray());
        var judged = (await GetAsync(judge, "/api/teams/judging")).EnumerateArray()
            .ToDictionary(row => row.GetProperty("teamId").GetGuid());

        Assert.Equivalent(new[] { inRound.TeamId, single.TeamId }, judged.Keys, strict: true);
        var row = judged[inRound.TeamId];
        Assert.Equal(Parts(row), Parts(mentored));
        Assert.Equal((inRound.TeamName, "Approved"), (Text(row, "teamName"), Text(row, "status")));
        Assert.Equal(inRound.LeaderId, row.GetProperty("leaderId").GetGuid());
        Assert.Equal(("Web", "Test event"), (Text(row.GetProperty("category"), "categoryName"), Text(row.GetProperty("category"), "eventName")));
        Assert.Equal("Round 1", Text(row.GetProperty("currentRound"), "roundName"));
        Assert.Equal(["Leader", "Member"], row.GetProperty("members").EnumerateArray().Select(m => Text(m, "role")).Order());
        Assert.Equal(("Ongoing", "task.pdf"), (Text(row, "eventStatus"), Text(row, "promptFileName")));

        inRound.Status = TeamStatus.Eliminated;
        await site.Event.SaveAsync();
        mentored = Assert.Single((await GetAsync(mentor, "/api/teams/mentoring")).EnumerateArray());
        Assert.True(IsNull(mentored, "promptDocumentId") && IsNull(mentored, "promptFileName"));
    }

    [Fact]
    public async Task Judges_list_the_open_removal_requests_they_can_answer()
    {
        await using var site = await StartAsync();
        var (judge, judgeUser) = await site.SignInAsync("Judge");
        var (first, second) = (site.Event.AddRound(), site.Event.AddRound());
        KickRequest Ask(Team team, int minutesAgo, string status = "Pending")
        {
            var request = new KickRequest
            {
                TeamId = team.TeamId, UserId = site.Event.AddUser().Id, Reason = "Never came", Status = status,
                RequestedAt = DateTime.UtcNow.AddMinutes(-minutesAgo)
            };
            site.Event.Add(request);
            return request;
        }
        var (own, moved) = (site.Event.AddTeam(), site.Event.AddTeam());
        (own.CurrentRoundId, moved.CurrentRoundId) = (first.RoundId, second.RoundId);
        var (older, newer) = (Ask(own, 9), Ask(own, 1));
        Ask(own, 5, "Rejected");
        Ask(moved, 2);
        var assignment = new JudgeAssignment
        {
            JudgeId = judgeUser.Id, RoundId = first.RoundId, CategoryId = site.Event.Category.CategoryId
        };
        site.Event.Add(assignment);
        await site.Event.SaveAsync();

        var listed = (await GetAsync(judge, "/api/judge/kick-requests")).EnumerateArray().ToList();

        Assert.Equal([newer.KickRequestId, older.KickRequestId], listed.Select(r => r.GetProperty("kickRequestId").GetGuid()));
        Assert.Equal((own.TeamName, "Test user", "Never came"), (Text(listed[0], "teamName"), Text(listed[0], "userName"), Text(listed[0], "reason")));

        assignment.TeamId = moved.TeamId; // now only another team in the category
        await site.Event.SaveAsync();
        Assert.Empty((await GetAsync(judge, "/api/judge/kick-requests")).EnumerateArray());
    }

    [Fact]
    public async Task Registering_a_team_names_what_is_wrong_and_then_invites_everybody()
    {
        await using var site = await StartAsync();
        var (leader, leaderUser) = await site.SignInAsync();
        var (_, mentor) = await site.SignInAsync("Mentor");
        var (byCode, byEmail, byId, disabled) =
            (site.Event.AddUser(), site.Event.AddUser(), site.Event.AddUser(), site.Event.AddUser());
        byCode.StudentCode = "SE100";
        disabled.IsApproved = false;
        // Two people for one entry: a code that is somebody else's email.
        site.Event.AddUser().StudentCode = byId.Email;
        await site.Event.SaveAsync();
        Task<HttpResponseMessage> Register(
            string[] codes, Guid[] ids, Guid? mentorId = null, Guid? category = null) =>
            leader.PostAsJsonAsync("/api/teams", new
            {
                teamName = " Builders ", categoryId = category ?? site.Event.Category.CategoryId,
                memberStudentCodesOrEmails = codes, memberIds = ids, mentorId
            });
        string[] two = [" se100 ", byEmail.Email!];

        await RefusedAsync(HttpStatusCode.NotFound, "Category not found.", Register(two, [], category: Guid.NewGuid()));
        await RefusedAsync(HttpStatusCode.BadRequest, "No active user found for student code or email: nobody.", Register(["nobody"], []));
        await RefusedAsync(
            HttpStatusCode.BadRequest,
            "More than one user matches this student code or email. Please contact an administrator.",
            Register([byId.Email!], []));
        await RefusedAsync(HttpStatusCode.BadRequest, "A team must have 3 to 5 members including the leader.", Register(["SE100"], [leaderUser.Id]));
        await RefusedAsync(HttpStatusCode.BadRequest, "One or more members do not exist.", Register(two, [Guid.NewGuid()]));
        await RefusedAsync(
            HttpStatusCode.BadRequest, "One or more members' accounts are disabled or not allowed to access.", Register(two, [disabled.Id]));
        await RefusedAsync(HttpStatusCode.BadRequest, "Selected mentor was not found.", Register(two, [], Guid.NewGuid()));
        await RefusedAsync(HttpStatusCode.BadRequest, "Selected mentor's account is disabled.", Register(two, [], disabled.Id));
        await RefusedAsync(HttpStatusCode.BadRequest, "Selected user is not a mentor.", Register(two, [], byId.Id));
        await RefusedAsync(HttpStatusCode.BadRequest, "Selected mentor has not registered for this event.", Register(two, [], mentor.Id));
        Assert.False(await site.Db.Teams.AnyAsync());
        Assert.False(await site.Db.Notifications.AnyAsync());

        site.Event.Event.RegisteredMentors.Add(mentor);
        await site.Event.SaveAsync();
        var response = await Register(two, [byId.Id], mentor.Id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var team = await site.Db.Teams.Include(t => t.Members).SingleAsync();
        Assert.Equal(("Builders", leaderUser.Id), (team.TeamName, Assert.Single(team.Members).UserId));
        Guid[] invited = [byCode.Id, byEmail.Id, byId.Id];
        Assert.Equivalent(invited, await site.Db.TeamInvitations.Select(i => i.JoiningUserId).ToListAsync(), strict: true);
        Assert.Equivalent(
            invited.Select(id => (id, "Team Invitation")).Append((mentor.Id, "Mentor Invitation")),
            (await site.Db.Notifications.ToListAsync()).Select(n => (n.UserId, n.Title)), strict: true);
    }

    [Fact]
    public async Task Changing_the_members_is_refused_with_the_reason()
    {
        await using var site = await StartAsync();
        var (leader, leaderUser) = await site.SignInAsync();
        var (applicant, applicantUser) = await site.SignInAsync();
        var team = site.Event.AddTeam(memberCount: 2, leader: leaderUser);
        var (outsider, disabled, twin) = (site.Event.AddUser(), site.Event.AddUser(), site.Event.AddUser());
        disabled.IsApproved = false;
        twin.StudentCode = outsider.Email;
        await site.Event.SaveAsync();
        var path = $"/api/teams/{team.TeamId}";
        const string ambiguous = "More than one user matches this student code or email. Please contact an administrator.";
        Task<HttpResponseMessage> Invite(string who) =>
            leader.PostAsJsonAsync($"{path}/invitations", new { studentCodeOrEmail = who });
        Task<HttpResponseMessage> HandOver(string who) =>
            leader.PutAsJsonAsync($"{path}/transfer-leader", new { newLeaderStudentCodeOrEmail = who });
        Task<HttpResponseMessage> Add(Guid who) => leader.PostAsJsonAsync($"{path}/members", new { userId = who });
        Task<HttpResponseMessage> Join() => applicant.PostAsync($"{path}/join-request", null);

        await RefusedAsync(HttpStatusCode.BadRequest, ambiguous, Invite(outsider.Email!));
        await RefusedAsync(HttpStatusCode.NotFound, "No active user found for that student code or email.", Invite("nobody"));
        await RefusedAsync(HttpStatusCode.BadRequest, "You cannot add yourself to your own team.", Invite(leaderUser.Email!));
        await RefusedAsync(HttpStatusCode.BadRequest, ambiguous, HandOver(outsider.Email!));
        await RefusedAsync(HttpStatusCode.NotFound, "No team member found for that student code or email.", HandOver("nobody"));
        await RefusedAsync(HttpStatusCode.BadRequest, "New leader must be an existing team member.", HandOver(disabled.Email!));
        await RefusedAsync(HttpStatusCode.NotFound, "User not found.", Add(Guid.NewGuid()));
        await RefusedAsync(HttpStatusCode.BadRequest, "This user's account is disabled or not allowed to access.", Add(disabled.Id));
        await RefusedAsync(HttpStatusCode.BadRequest, "Leader cannot be removed from the team.", leader.DeleteAsync($"{path}/members/{leaderUser.Id}"));
        await RefusedAsync(HttpStatusCode.NotFound, "Member not found in this team.", leader.DeleteAsync($"{path}/members/{outsider.Id}"));
        await RefusedAsync(HttpStatusCode.NotFound, "Team not found.", leader.PostAsync($"/api/teams/{Guid.NewGuid()}/leave", null));

        foreach (var (status, starts, ends, message) in new[]
                 {
                     (EventStatus.Draft, -1, 1, "This event has not been published yet."),
                     (EventStatus.Published, 1, 2, "Registration for this event has not started yet."),
                     (EventStatus.Published, -2, -1, "Registration for this event has closed.")
                 })
        {
            site.Event.Event.Status = status;
            site.Event.Event.RegistrationStartDate = DateTime.UtcNow.AddDays(starts);
            site.Event.Event.RegistrationEndDate = DateTime.UtcNow.AddDays(ends);
            await site.Event.SaveAsync();
            await RefusedAsync(HttpStatusCode.Conflict, message, Invite("nobody"));
            await RefusedAsync(HttpStatusCode.Conflict, message, Add(outsider.Id));
            await RefusedAsync(HttpStatusCode.Conflict, message, Join());
        }

        site.Event.Event.RegistrationEndDate = DateTime.UtcNow.AddDays(1);
        site.Event.Add(new TeamMember { TeamId = team.TeamId, UserId = applicantUser.Id, Role = "Member" });
        await site.Event.SaveAsync();
        await RefusedAsync(HttpStatusCode.BadRequest, "You are already a member of this team.", Join());
        for (var i = 0; i < 2; i++)
            site.Event.Add(new TeamMember { TeamId = team.TeamId, UserId = site.Event.AddUser().Id, Role = "Member" });
        await site.Event.SaveAsync();
        await RefusedAsync(HttpStatusCode.BadRequest, "This team is already full.", Join());
        await RefusedAsync(HttpStatusCode.BadRequest, "A team can have maximum 5 members.", Add(outsider.Id));

        team.Status = TeamStatus.Approved;
        await site.Event.SaveAsync();
        Task<HttpResponseMessage> Kick(Guid who) =>
            leader.PostAsJsonAsync($"{path}/members/{who}/kick-request", new { reason = "Never came" });
        await RefusedAsync(HttpStatusCode.NotFound, "Member not found in this team.", Kick(outsider.Id));
        await RefusedAsync(HttpStatusCode.BadRequest, "You cannot kick yourself.", Kick(leaderUser.Id));
    }

    [Fact]
    public async Task Searching_for_nobody_or_in_no_category_finds_nobody()
    {
        await using var site = await StartAsync();
        var (member, _) = await site.SignInAsync();
        await site.Event.SaveAsync();

        await RefusedAsync(
            HttpStatusCode.NotFound, "Category not found.", member.GetAsync($"/api/teams/members/search?query=a&categoryId={Guid.NewGuid()}"));
    }
}
