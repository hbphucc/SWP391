using System.Text.Json;
using SEAL.NET.Models.Entities;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

[Collection(PostgresCollection.Name)]
public class RankingTests(PostgresFixture postgres)
{
    private sealed record Row(int rank, Guid teamId, decimal totalScore, decimal passThreshold);

    /// <summary>Reads the ranking the way a client does: through its JSON.</summary>
    private static List<Row> Rows(object ranking) =>
        JsonSerializer.Deserialize<List<Row>>(JsonSerializer.Serialize(ranking))!;

    [Fact]
    public async Task Round_score_applies_weights_then_averages_the_judges()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        competition.AddRound(); // so that the first round is not the final one
        var code = competition.AddCriteria(round, weight: 60, maxScore: 10);
        var pitch = competition.AddCriteria(round, weight: 40, maxScore: 5);
        var submission = competition.AddSubmission(competition.AddTeam(), round);
        var first = competition.AddJudge(round);
        var second = competition.AddJudge(round);
        competition.AddScore(submission, first, code, 5);    // 5/10 * 60 = 30
        competition.AddScore(submission, first, pitch, 5);   // 5/5  * 40 = 40
        competition.AddScore(submission, second, code, 10);  // 60
        competition.AddScore(submission, second, pitch, 2);  // 2/5  * 40 = 16
        await competition.SaveAsync();

        var row = Assert.Single(Rows(await new RankingService(db).GetRoundRankingAsync(round.RoundId)));

        Assert.Equal(73m, row.totalScore); // (70 + 76) / 2
        Assert.Equal(40m, row.passThreshold); // 40% of the total weight by default
    }

    [Fact]
    public async Task Teams_are_ordered_by_score_and_ties_go_to_the_earlier_submission()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var judge = competition.AddJudge(round);
        var deadline = DateTime.UtcNow;

        Team Scored(string name, decimal score, int minutesBeforeDeadline)
        {
            var team = competition.AddTeam(name);
            var submission = competition.AddSubmission(team, round, deadline.AddMinutes(-minutesBeforeDeadline));
            competition.AddScore(submission, judge, criteria, score);
            return team;
        }

        var tiedLate = Scored("tied-late", 7, minutesBeforeDeadline: 5);
        var lowest = Scored("lowest", 3, minutesBeforeDeadline: 90);
        var tiedEarly = Scored("tied-early", 7, minutesBeforeDeadline: 60);
        var winner = Scored("winner", 9, minutesBeforeDeadline: 1);
        await competition.SaveAsync();

        var rows = Rows(await new RankingService(db).GetRoundRankingAsync(round.RoundId));

        Assert.Equal(
            [winner.TeamId, tiedEarly.TeamId, tiedLate.TeamId, lowest.TeamId],
            rows.Select(r => r.teamId));
        Assert.Equal([1, 2, 3, 4], rows.Select(r => r.rank));
    }

    [Fact]
    public async Task Overall_score_counts_a_missed_round_as_zero_and_ignores_calibration()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var calibration = competition.AddRound(isCalibration: true);
        var played = competition.AddRound();
        competition.AddRound(); // never submitted to
        var team = competition.AddTeam();

        foreach (var (round, score) in new[] { (calibration, 10m), (played, 8m) })
        {
            var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
            competition.AddScore(
                competition.AddSubmission(team, round), competition.AddJudge(round), criteria, score);
        }
        await competition.SaveAsync();

        var row = Assert.Single(Rows(
            await new RankingService(db).GetEventOverallRankingAsync(competition.Event.EventId)));

        Assert.Equal(40m, row.totalScore); // (80 + 0) / 2
    }
}
