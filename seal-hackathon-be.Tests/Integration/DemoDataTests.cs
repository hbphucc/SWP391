using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.Data;
using SEAL.NET.Helpers;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

[Collection(PostgresCollection.Name)]
public sealed class DemoDataTests(PostgresFixture postgres)
{
    private const string Password = "Demo-password-1";

    private static ApiFactory Start(string connectionString, string? password = Password) =>
        new(connectionString, builder =>
        {
            builder.UseSetting("DemoData:Enabled", "true");
            builder.UseSetting("DemoData:Password", password);
        });

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/auth/login", new { email = "demo.judge1@example.com", password = Password });

    [Fact]
    public async Task Stored_results_match_what_the_ranking_page_calculates()
    {
        await using var api = Start(await postgres.CreateDatabaseAsync());
        var client = api.CreateBrowser();
        (await LoginAsync(client)).EnsureSuccessStatusCode();

        var ranking = await client.GetFromJsonAsync<JsonElement>($"/api/ranking/event/{DemoSeeder.FinishedEventId}");

        var byCategory = ranking.EnumerateArray().GroupBy(t => t.GetProperty("categoryName").GetString()).ToList();
        Assert.Equal(2, byCategory.Count);
        foreach (var teams in byCategory)
        {
            // Rows arrive best first; the team eliminated in round one has no final rank.
            Assert.Equal(new int?[] { 1, 2, null }, teams.Select(t =>
                t.GetProperty("finalRank") is { ValueKind: JsonValueKind.Number } rank ? rank.GetInt32() : (int?)null));
            Assert.Equal(["Champion", "Approved", "Eliminated"], teams.Select(t => t.GetProperty("status").GetString()));
        }
    }

    [Fact]
    public async Task The_walkthrough_in_the_README_works()
    {
        await using var api = Start(await postgres.CreateDatabaseAsync());
        var client = api.CreateBrowser();
        (await LoginAsync(client)).EnsureSuccessStatusCode();

        async Task<JsonElement[]> RankingAsync() => [.. (await client.GetFromJsonAsync<JsonElement>(
            $"/api/ranking/event/{DemoSeeder.JudgingEventId}")).EnumerateArray()];

        // Level on score, so the earlier submission leads. Fit Folk's high draft marks do not count.
        var before = await RankingAsync();
        Assert.Equal(
            ["Pulse Point", "Med Minders", "Calm Corner", "Fit Folk"],
            before.Select(t => t.GetProperty("teamName").GetString()));

        await using var db = api.Services.CreateAsyncScope().ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var submission = await db.Submissions.Include(s => s.Round.CriteriaList).SingleAsync(s => s.Team!.TeamName == "Calm Corner");
        var response = await client.PostAsJsonAsync("/api/judge/scores/evaluation", new
        {
            submissionId = submission.SubmissionId,
            submissionRevision = submission.Revision,
            finalize = true,
            scores = submission.Round.CriteriaList.Select(c => new { criteriaId = c.CriteriaId, scoreValue = 10 })
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        Assert.Equal(["Calm Corner", "Pulse Point", "Med Minders", "Fit Folk"],
            (await RankingAsync()).Select(t => t.GetProperty("teamName").GetString()));

        var rounds = new RoundService(db, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<RoundService>.Instance);
        Assert.Equal(ServiceOutcome.Ok, (await rounds.AdvanceRoundAsync(null, submission.RoundId)).Outcome);
        Assert.Equal(["Calm Corner", "Pulse Point"], await db.Teams.AsNoTracking()
            .Where(t => t.CurrentRound!.EventId == DemoSeeder.JudgingEventId && t.CurrentRound.RoundName == "Final")
            .OrderBy(t => t.TeamName).Select(t => t.TeamName).ToListAsync());
    }

    [Fact]
    public async Task The_judge_page_shows_no_deadline_once_all_have_passed()
    {
        await using var api = Start(await postgres.CreateDatabaseAsync());
        var client = api.CreateBrowser();
        (await LoginAsync(client)).EnsureSuccessStatusCode();

        var dashboard = await client.GetFromJsonAsync<JsonElement>("/api/judge/dashboard");

        Assert.Equal(JsonValueKind.Null, dashboard.GetProperty("stats").GetProperty("nearestDeadline").ValueKind);
    }

    [Fact]
    public async Task Data_follows_the_rules_the_app_enforces()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using (var api = Start(connectionString)) api.CreateBrowser();
        await using var db = PostgresFixture.CreateContext(connectionString);

        Assert.All(await db.Teams.Select(t => t.Members.Count).ToListAsync(), size => Assert.InRange(size, 3, 5));
        Assert.All(await db.Scores.Select(s => new { s.ScoreValue, s.Criteria!.MaxScore }).ToListAsync(),
            s => Assert.InRange(s.ScoreValue, 0, s.MaxScore));
        Assert.All(await db.Users.ToListAsync(), u =>
        {
            Assert.EndsWith("@example.com", u.Email);
            Assert.False(u.EmailNotificationsEnabled);
            Assert.True(DeveloperProfileOptions.TryNormalizeLanguages(u.ProgrammingLanguages?.Split(','), out _, out _));
        });

        // Whoever was eliminated really was below the bar, and nobody else was.
        var qualifiers = await db.Submissions
            .Where(s => s.Round.RoundOrder == 1 && s.Round.EventId == DemoSeeder.FinishedEventId)
            .Select(s => new
            {
                s.Team.Status,
                Average = s.Scores.Sum(x => x.ScoreValue / x.Criteria!.MaxScore * x.Criteria.Weight) / 2,
                s.Round.PassThreshold
            }).ToListAsync();
        Assert.All(qualifiers, q => Assert.Equal(q.Average < q.PassThreshold, q.Status == TeamStatus.Eliminated));
    }

    [Fact]
    public async Task Restarting_does_not_add_it_twice()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using (var first = Start(connectionString)) first.CreateBrowser();
        await using (var second = Start(connectionString)) second.CreateBrowser();

        await using var db = PostgresFixture.CreateContext(connectionString);
        Assert.Equal(3, await db.Events.CountAsync());
    }

    [Fact]
    public async Task Nobody_can_sign_in_when_no_password_is_set()
    {
        await using var api = Start(await postgres.CreateDatabaseAsync(), password: null);

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(api.CreateBrowser())).StatusCode);
    }
}
