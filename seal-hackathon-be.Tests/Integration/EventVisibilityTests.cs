using System.Net;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

[Collection(PostgresCollection.Name)]
public sealed class EventVisibilityTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData(EventStatus.Draft, false)]
    [InlineData(EventStatus.Cancelled, false)]
    [InlineData(EventStatus.Published, true)]
    [InlineData(EventStatus.Ongoing, true)]
    [InlineData(EventStatus.Completed, true)]
    public async Task A_draft_or_cancelled_event_shows_nothing_except_to_staff(EventStatus status, bool isPublic)
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var api = new ApiFactory(connectionString);
        var stranger = api.CreateBrowser();

        await using var db = PostgresFixture.CreateContext(connectionString);
        var competition = new Competition(db);
        competition.Event.Status = status;
        var round = competition.AddRound();
        competition.AddCriteria(round, 1, 10);
        competition.AddSubmission(competition.AddTeam(), round);
        var prize = new Prize { EventId = competition.Event.EventId, Title = "First", Amount = "100", Rank = 1 };
        competition.Add(prize);
        await competition.SaveAsync();

        var (eventId, categoryId, roundId) = (competition.Event.EventId, competition.Category.CategoryId, round.RoundId);
        string[] pages =
        [
            "events",
            $"events/{eventId}",
            $"events/{eventId}/rounds",
            $"events/{eventId}/rounds/{roundId}",
            $"events/{eventId}/categories",
            $"events/{eventId}/categories/{categoryId}",
            $"rounds/{roundId}/criteria",
            "prizes",
            $"prizes?eventId={eventId}",
            $"prizes/{prize.PrizeId}",
            $"ranking/round/{roundId}",
            $"ranking/category/{categoryId}/round/{roundId}",
            $"ranking/event/{eventId}",
            $"ranking/category/{categoryId}/event/{eventId}",
            $"ranking/event/{eventId}/report"
        ];

        async Task<string[]> PagesShownTo(HttpClient client)
        {
            var shown = new List<string>();
            foreach (var page in pages)
            {
                var response = await client.GetAsync($"/api/{page}");
                if (response.StatusCode == HttpStatusCode.NotFound) continue;
                response.EnsureSuccessStatusCode();
                if (await response.Content.ReadAsStringAsync() != "[]") shown.Add(page);
            }

            return [.. shown];
        }

        string[] expected = isPublic ? pages : [];
        Assert.Equal(expected, await PagesShownTo(stranger));
        Assert.Equal(expected, await PagesShownTo((await api.SignInAsync("Member")).Client));
        foreach (var role in new[] { "Admin", "Judge", "Mentor" })
            Assert.Equal(pages, await PagesShownTo((await api.SignInAsync(role)).Client));
    }
}
