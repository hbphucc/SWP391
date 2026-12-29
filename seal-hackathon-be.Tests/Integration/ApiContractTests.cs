using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

/// <summary>What a client sees over HTTP: one error shape, and lists that can be paged to the end.</summary>
[Collection(PostgresCollection.Name)]
public sealed class ApiContractTests(PostgresFixture postgres) : IAsyncLifetime
{
    private string _connectionString = "";
    private ApiFactory _api = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await postgres.CreateDatabaseAsync();
        _api = new ApiFactory(_connectionString);
    }

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private static async Task<JsonElement> AssertErrorAsync(
        HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("message").GetString()));
        return body;
    }

    [Fact]
    public async Task Every_kind_of_failure_has_the_same_shape()
    {
        var visitor = _api.CreateBrowser();
        var (member, _) = await _api.SignInAsync("Member");

        await AssertErrorAsync(await visitor.GetAsync("/api/teams/mine"), HttpStatusCode.Unauthorized, "Unauthorized");
        await AssertErrorAsync(await member.GetAsync("/api/admin/users"), HttpStatusCode.Forbidden, "Forbidden");
        await AssertErrorAsync(await member.GetAsync($"/api/documents/{Guid.NewGuid()}/download"), HttpStatusCode.NotFound, "NotFound");
        await AssertErrorAsync(await member.GetAsync("/api/nowhere"), HttpStatusCode.NotFound, "NotFound");
        await AssertErrorAsync(await member.GetAsync("/api/users/free-agents?role=Wizard"), HttpStatusCode.BadRequest, "BadRequest");

        var stranger = _api.CreateClient();
        await AssertErrorAsync(
            await stranger.PostAsJsonAsync("/api/auth/login", new { }), HttpStatusCode.Forbidden, "InvalidOrigin");
    }

    /// <summary>With the addresses and field names the frontend uses.</summary>
    [Fact]
    public async Task A_leader_manages_the_team_they_name()
    {
        var (leader, leaderId) = await _api.SignInAsync("Member");
        Team team;
        ApplicationUser candidate;
        await using (var db = PostgresFixture.CreateContext(_connectionString))
        {
            var competition = new Competition(db);
            team = competition.AddTeam(memberCount: 4, leader: await db.Users.SingleAsync(u => u.Id == leaderId));
            candidate = competition.AddUser();
            await competition.SaveAsync();
        }
        var members = team.Members.Where(m => m.UserId != leaderId).ToList();
        var address = $"/api/teams/{team.TeamId}";

        (await leader.PutAsJsonAsync(address, new { teamName = "Renamed" })).EnsureSuccessStatusCode();
        (await leader.PostAsJsonAsync($"{address}/invitations", new { studentCodeOrEmail = candidate.Email })).EnsureSuccessStatusCode();
        (await leader.DeleteAsync($"{address}/members/{members[0].UserId}")).EnsureSuccessStatusCode();
        await AssertErrorAsync(
            await leader.PostAsJsonAsync($"{address}/members/{members[1].UserId}/kick-request", new { reason = "Left" }),
            HttpStatusCode.BadRequest, "BadRequest"); // a pending team removes members itself

        var mine = await leader.GetFromJsonAsync<JsonElement>("/api/teams/mine");
        var shown = Assert.Single(mine.EnumerateArray());
        Assert.Equal(("Renamed", 3), (shown.GetProperty("teamName").GetString(), shown.GetProperty("members").GetArrayLength()));
        Assert.True(shown.GetProperty("category").TryGetProperty("eventId", out _));

        (await leader.GetAsync($"/api/matchmaking/suggestions?teamId={team.TeamId}")).EnsureSuccessStatusCode();
        (await leader.PutAsJsonAsync($"{address}/transfer-leader",
            new { newLeaderStudentCodeOrEmail = members[1].User!.Email })).EnsureSuccessStatusCode();
        (await leader.PostAsync($"{address}/leave", null)).EnsureSuccessStatusCode();
        Assert.Empty((await leader.GetFromJsonAsync<JsonElement>("/api/teams/mine")).EnumerateArray());
    }

    [Fact]
    public async Task Every_way_to_bring_someone_in_follows_the_registration_window()
    {
        var (leader, leaderId) = await _api.SignInAsync("Member");
        Team team;
        ApplicationUser[] people;
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var competition = new Competition(db);
        team = competition.AddTeam(leader: await db.Users.SingleAsync(u => u.Id == leaderId));
        people = [competition.AddUser(), competition.AddUser(), competition.AddUser()];
        await competition.SaveAsync();
        Task<HttpResponseMessage>[] BringIn() =>
        [
            leader.PostAsJsonAsync("/api/teams/invitations", new { teamId = team.TeamId, inviteeUserId = people[0].Id }),
            leader.PostAsJsonAsync($"/api/teams/{team.TeamId}/invitations", new { studentCodeOrEmail = people[1].Email }),
            leader.PostAsJsonAsync($"/api/teams/{team.TeamId}/members", new { userId = people[2].Id })
        ];

        async Task SetWindowAsync(int opensInDays, int closesInDays)
        {
            competition.Event.RegistrationStartDate = DateTime.UtcNow.AddDays(opensInDays);
            competition.Event.RegistrationEndDate = DateTime.UtcNow.AddDays(closesInDays);
            await db.SaveChangesAsync();
        }

        await SetWindowAsync(-3, -1);
        foreach (var refused in await Task.WhenAll(BringIn()))
            await AssertErrorAsync(refused, HttpStatusCode.Conflict, "RegistrationClosed");
        await SetWindowAsync(1, 2);
        foreach (var refused in await Task.WhenAll(BringIn()))
            await AssertErrorAsync(refused, HttpStatusCode.Conflict, "RegistrationNotStarted");
        Assert.Empty(await db.TeamInvitations.ToListAsync());
        Assert.Equal(1, await db.TeamMembers.CountAsync());

        await SetWindowAsync(-1, 1);
        Assert.All(await Task.WhenAll(BringIn()), sent => Assert.Equal(HttpStatusCode.OK, sent.StatusCode));
    }

    [Fact]
    public async Task The_audit_log_names_the_admin_who_changed_an_event_or_closed_a_round()
    {
        var (admin, adminId) = await _api.SignInAsync("Admin");
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var competition = new Competition(db);
        var round = competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var team = competition.AddTeam(memberCount: 3);
        (team.Status, team.CurrentRoundId) = (TeamStatus.Approved, round.RoundId);
        competition.AddScore(competition.AddSubmission(team, round), competition.AddJudge(round), criteria, 8);
        competition.Event.Status = EventStatus.Ongoing;
        await competition.SaveAsync();
        var other = new Competition(db);
        await other.SaveAsync();

        (await admin.PostAsync($"/api/admin/rounds/{round.RoundId}/advance", null)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/events/{other.Event.EventId}/cancel", new { reason = "Storm" })).EnsureSuccessStatusCode();
        await AssertErrorAsync(
            await admin.PostAsJsonAsync($"/api/events/{other.Event.EventId}/cancel", new { reason = new string('x', 501) }),
            HttpStatusCode.BadRequest, "ValidationFailed"); // more than an entry can hold

        var entries = await db.AuditLogs.Where(l => l.ActorUserId == adminId).OrderBy(l => l.CreatedAt).ToListAsync();
        Assert.Equal(["close_round", "cancel_event"], entries.Select(l => l.Action));
        Assert.Contains("ended the event", entries[0].Description);
        Assert.Contains("Storm", entries[1].Description);
    }

    [Fact]
    public async Task Invalid_input_names_each_field()
    {
        var response = await _api.CreateBrowser().PostAsJsonAsync("/api/auth/login", new { email = "nope", password = "" });

        var body = await AssertErrorAsync(response, HttpStatusCode.BadRequest, "ValidationFailed");

        Assert.Equal(["Email", "Password"], body.GetProperty("details").EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public async Task Too_many_logins_get_the_same_shape()
    {
        var visitor = _api.CreateBrowser();
        HttpResponseMessage last = null!;
        for (var i = 0; i < 11; i++)
            last = await visitor.PostAsJsonAsync("/api/auth/login", new { email = "a@test.local", password = "wrong" });

        await AssertErrorAsync(last, HttpStatusCode.TooManyRequests, "TooManyRequests");
    }

    [Fact]
    public async Task A_practice_round_stays_one_from_creation_to_editing()
    {
        var (admin, _) = await _api.SignInAsync("Admin");
        var start = DateTime.UtcNow.AddDays(3);
        object Round(string name, int order, bool isCalibration) => new
        {
            roundName = name, roundOrder = order, isCalibration, submissionDeadline = start.AddDays(order)
        };

        var created = await admin.PostAsJsonAsync("/api/events", new
        {
            eventName = "Event",
            registrationStartDate = start.AddDays(-2),
            registrationEndDate = start.AddDays(-1),
            startDate = start,
            endDate = start.AddDays(9),
            rounds = new[] { Round("Practice", 1, true), Round("Final", 2, false) }
        });
        created.EnsureSuccessStatusCode();

        // The edit form sends back what it was given, so the flag has to be in the answer.
        async Task<List<JsonElement>> RoundsAsync() =>
            (await admin.GetFromJsonAsync<JsonElement>("/api/events")).EnumerateArray().Single()
                .GetProperty("rounds").EnumerateArray().ToList();
        var rounds = await RoundsAsync();
        Assert.Equal([true, false], rounds.Select(r => r.GetProperty("isCalibration").GetBoolean()));
        Assert.All(rounds, r => Assert.False(r.GetProperty("isCompleted").GetBoolean()));

        await using (var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(_connectionString).Options))
        {
            await db.Rounds.Where(r => r.RoundOrder == 1).ExecuteUpdateAsync(r => r.SetProperty(x => x.IsCompleted, true));
        }
        Assert.Equal([true, false], (await RoundsAsync()).Select(r => r.GetProperty("isCompleted").GetBoolean()));
    }

    [Fact]
    public async Task Audit_log_pages_reach_every_row_once()
    {
        var (admin, adminId) = await _api.SignInAsync("Admin");
        await AddAsync(Enumerable.Range(0, 5).Select(i => new AuditLog
        {
            // The same time on purpose: ties are what break paging.
            Action = "tie", EntityType = "Event", Description = $"Row {i}", ActorUserId = adminId, CreatedAt = DateTime.UtcNow
        }));

        var seen = new List<string?>();
        for (var page = 1; page <= 3; page++)
        {
            var body = await admin.GetFromJsonAsync<JsonElement>($"/api/admin/audit-logs?action=tie&pageSize=2&page={page}");
            Assert.Equal(5, body.GetProperty("total").GetInt32());
            seen.AddRange(body.GetProperty("items").EnumerateArray().Select(l => l.GetProperty("description").GetString()));
        }

        Assert.Equal(["Row 0", "Row 1", "Row 2", "Row 3", "Row 4"], seen.Order());
    }

    [Fact]
    public async Task Audit_log_filters_run_on_the_server()
    {
        var (admin, adminId) = await _api.SignInAsync("Admin");
        await AddAsync(
        [
            new AuditLog { Action = "old", Description = "Alpha", ActorUserId = adminId, CreatedAt = DateTime.UtcNow.AddDays(-10) },
            new AuditLog { Action = "new", EntityType = "Team", Description = "Beta", CreatedAt = DateTime.UtcNow }
        ]);

        Assert.Equal(["Beta"], await FindAsync($"from={DateTime.UtcNow.AddDays(-1):O}"));
        Assert.Equal(["Beta"], await FindAsync($"from={DateTime.UtcNow.AddDays(-1):yyyy-MM-dd}"));
        Assert.Equal(["Alpha"], await FindAsync("search=ALPH"));
        Assert.Equal(["Alpha"], await FindAsync("search=test%20admin"));
        Assert.Equal(["Beta"], await FindAsync("entityType=Team"));

        var options = await admin.GetFromJsonAsync<JsonElement>("/api/admin/audit-logs/filters");
        Assert.Equal(["new", "old"], options.GetProperty("actions").EnumerateArray().Select(a => a.GetString()));

        async Task<IEnumerable<string?>> FindAsync(string query) =>
            (await admin.GetFromJsonAsync<JsonElement>($"/api/admin/audit-logs?{query}"))
                .GetProperty("items").EnumerateArray().Select(l => l.GetProperty("description").GetString()).ToList();
    }

    [Fact]
    public async Task Notifications_report_all_unread_not_just_this_page()
    {
        var (member, userId) = await _api.SignInAsync("Member");
        await AddAsync(Enumerable.Range(0, 25).Select(i => new Notification
        {
            UserId = userId, Title = "T", Message = "M", Type = "team", IsRead = i < 2, CreatedAt = DateTime.UtcNow.AddMinutes(-i)
        }));

        var page = await member.GetFromJsonAsync<JsonElement>("/api/notifications?page=2");

        Assert.Equal(5, page.GetProperty("items").GetArrayLength());
        Assert.Equal(25, page.GetProperty("total").GetInt32());
        Assert.Equal(23, page.GetProperty("unread").GetInt32());
    }

    [Fact]
    public async Task User_list_filters_and_refuses_oversized_pages()
    {
        var (admin, _) = await _api.SignInAsync("Admin");
        await _api.SignInAsync("Judge");

        var judges = await admin.GetFromJsonAsync<JsonElement>("/api/admin/users?search=test+judge&approved=true");
        var user = Assert.Single(judges.GetProperty("items").EnumerateArray());
        Assert.Equal("Judge", user.GetProperty("roles")[0].GetString());

        var pending = await admin.GetFromJsonAsync<JsonElement>("/api/admin/users?approved=false");
        Assert.Equal(0, pending.GetProperty("total").GetInt32());

        await AssertErrorAsync(
            await admin.GetAsync("/api/admin/users?pageSize=5000"), HttpStatusCode.BadRequest, "ValidationFailed");
    }

    private async Task AddAsync(IEnumerable<object> rows)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }
}
