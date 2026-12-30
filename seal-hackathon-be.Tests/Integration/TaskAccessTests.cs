using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

/// <summary>Who gets the file with a round's task, and when.</summary>
[Collection(PostgresCollection.Name)]
public sealed class TaskAccessTests(PostgresFixture postgres)
{
    private static async Task<bool> DownloadsAsync(HttpClient client, Document task)
    {
        var response = await client.GetAsync($"/api/documents/{task.DocumentId}/download");
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        Assert.Equal(task.Content, await response.Content.ReadAsByteArrayAsync());
        return true;
    }

    private static async Task<bool> ShowsAsync(HttpClient client, string path, string text) =>
        (await client.GetStringAsync(path)).Contains(text, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task The_task_opens_to_approved_teams_when_the_event_starts()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var api = new ApiFactory(connectionString);
        var stranger = api.CreateBrowser();
        var (member, memberId) = await api.SignInAsync("Member");
        var (outsider, _) = await api.SignInAsync("Member");
        var staff = new List<HttpClient>();
        foreach (var role in new[] { "Admin", "Judge", "Mentor" })
            staff.Add((await api.SignInAsync(role)).Client);

        await using var db = PostgresFixture.CreateContext(connectionString);
        var competition = new Competition(db);
        var (first, final) = (competition.AddRound(), competition.AddRound());
        var task = new Document { FileName = "first-task.pdf", Content = [1, 2, 3] };
        var finalTask = new Document { FileName = "final-task.pdf", Content = [4, 5, 6] };
        competition.Add(task);
        competition.Add(finalTask);
        (first.PromptDocumentId, final.PromptDocumentId) = (task.DocumentId, finalTask.DocumentId);
        var team = competition.AddTeam(leader: await db.Users.SingleAsync(u => u.Id == memberId));
        team.CurrentRoundId = first.RoundId;
        await competition.SaveAsync();
        var eventId = competition.Event.EventId;

        async Task CheckAsync(EventStatus eventStatus, TeamStatus teamStatus, bool opens, bool named)
        {
            (competition.Event.Status, team.Status) = (eventStatus, teamStatus);
            await competition.SaveAsync();

            Assert.Equal(opens, await DownloadsAsync(member, task));
            Assert.Equal(opens, await ShowsAsync(member, "/api/documents", "first-task.pdf"));
            var mine = Assert.Single((await member.GetFromJsonAsync<JsonElement>("/api/teams/mine")).EnumerateArray());
            foreach (var page in new[] { mine, await member.GetFromJsonAsync<JsonElement>($"/api/teams/{team.TeamId}") })
            {
                Assert.Equal(opens ? task.DocumentId.ToString() : null, page.GetProperty("promptDocumentId").GetString());
                Assert.Equal(named ? "first-task.pdf" : null, page.GetProperty("promptFileName").GetString());
            }

            // The next round's task stays closed, and nobody outside the teams gets either.
            Assert.False(await DownloadsAsync(member, finalTask));
            Assert.False(await ShowsAsync(member, "/api/documents", "final-task.pdf"));
            Assert.False(await DownloadsAsync(outsider, task));
            Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync($"/api/documents/{task.DocumentId}/download")).StatusCode);

            foreach (var client in staff)
                Assert.True(await DownloadsAsync(client, task) && await DownloadsAsync(client, finalTask));
            var staffPage = await staff[0].GetFromJsonAsync<JsonElement>($"/api/teams/{team.TeamId}");
            Assert.Equal(named ? task.DocumentId.ToString() : null, staffPage.GetProperty("promptDocumentId").GetString());
        }

        await CheckAsync(EventStatus.Published, TeamStatus.Approved, opens: false, named: true);
        await CheckAsync(EventStatus.Ongoing, TeamStatus.Approved, opens: true, named: true);
        await CheckAsync(EventStatus.Ongoing, TeamStatus.Active, opens: true, named: true);
        await CheckAsync(EventStatus.Completed, TeamStatus.Champion, opens: true, named: true);
        await CheckAsync(EventStatus.Cancelled, TeamStatus.Approved, opens: false, named: true);
        foreach (var status in new[] { TeamStatus.Pending, TeamStatus.Rejected, TeamStatus.Eliminated, TeamStatus.Withdrawn })
            await CheckAsync(EventStatus.Ongoing, status, opens: false, named: false);

        // Once it moves on, the team gets the next task in place of the first.
        (team.Status, team.CurrentRoundId) = (TeamStatus.Approved, final.RoundId);
        await competition.SaveAsync();
        Assert.True(await DownloadsAsync(member, finalTask));
        Assert.False(await DownloadsAsync(member, task));

        // Pages about the event name its tasks to staff only, even while it runs.
        foreach (var path in new[]
                 {
                     "/api/events", $"/api/events/{eventId}", $"/api/events/{eventId}/rounds",
                     $"/api/events/{eventId}/rounds/{first.RoundId}"
                 })
            foreach (var text in new[] { "first-task.pdf", task.DocumentId.ToString() })
            {
                Assert.False(await ShowsAsync(stranger, path, text), path);
                Assert.False(await ShowsAsync(member, path, text), path);
                foreach (var client in staff)
                    Assert.True(await ShowsAsync(client, path, text), path);
            }
    }
}
