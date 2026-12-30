using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Repositories.Implementations;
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

        var row = Assert.Single(Rows(await new RankingService(db).GetRoundRankingAsync(round.RoundId, includeNonPublic: false)));

        Assert.Equal(73m, row.totalScore); // (70 + 76) / 2
        Assert.Equal(40m, row.passThreshold); // 40% of the total weight by default
    }

    [Fact]
    public async Task Every_overall_ranking_puts_a_team_without_a_submission_last()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var practice = competition.AddRound(isCalibration: true);
        var round = competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var absent = competition.AddTeam("absent"); // registered first, only took part in the practice
        absent.CreatedAt = DateTime.UtcNow.AddDays(-9);
        competition.AddSubmission(absent, practice, DateTime.UtcNow.AddDays(-8));
        var submitted = competition.AddTeam("submitted");
        competition.AddScore(competition.AddSubmission(submitted, round), competition.AddJudge(round), criteria, 0);
        absent.Status = submitted.Status = TeamStatus.Approved;
        await competition.SaveAsync();
        var rankings = new RankingService(db);
        var eventId = competition.Event.EventId;

        foreach (var (ranking, submittedAt) in new[]
        {
            (await rankings.GetEventOverallRankingAsync(eventId, includeNonPublic: false), "submittedAt"),
            (await rankings.GetCategoryEventOverallRankingAsync(competition.Category.CategoryId, eventId, includeNonPublic: false), "submittedAt"),
            (await rankings.GetEventReportAsync(eventId, includeNonPublic: false), "lastSubmittedAt")
        })
        {
            var rows = JsonSerializer.SerializeToElement(ranking).EnumerateArray().ToList();
            Assert.Equal([submitted.TeamId, absent.TeamId], rows.Select(r => r.GetProperty("teamId").GetGuid()));
            Assert.Equal(JsonValueKind.Null, rows[1].GetProperty(submittedAt).ValueKind);
        }
    }

    [Fact]
    public async Task The_calibration_chart_leaves_out_drafts()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound(isCalibration: true);
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var submission = competition.AddSubmission(competition.AddTeam(), round);
        competition.AddScore(submission, competition.AddJudge(round), criteria, 6);
        competition.AddScore(submission, competition.AddJudge(round), criteria, 1, isLocked: false);
        await competition.SaveAsync();

        var chart = await new AnalyticsService(db).GetCalibrationDistributionAsync(round.RoundId, null, isAdmin: true);

        Assert.Equal(1, chart!.JudgeCount);
        Assert.Equal(6m, Assert.Single(chart.ByCriterion).Min);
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

        var rows = Rows(await new RankingService(db).GetRoundRankingAsync(round.RoundId, includeNonPublic: false));

        Assert.Equal(
            [winner.TeamId, tiedEarly.TeamId, tiedLate.TeamId, lowest.TeamId],
            rows.Select(r => r.teamId));
        Assert.Equal([1, 2, 3, 4], rows.Select(r => r.rank));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_category_ranking_has_only_its_teams_and_no_drafts(bool isFinalRound)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        if (!isFinalRound) competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var team = competition.AddTeam();
        var submission = competition.AddSubmission(team, round);
        competition.AddScore(submission, competition.AddJudge(round), criteria, 6);
        competition.AddScore(submission, competition.AddJudge(round), criteria, 1, isLocked: false);
        var other = new Category { CategoryName = "Mobile", EventId = competition.Event.EventId };
        competition.Add(other);
        var elsewhere = competition.AddTeam();
        elsewhere.CategoryId = other.CategoryId;
        competition.AddSubmission(elsewhere, round);
        competition.AddTeam(); // did not submit
        await competition.SaveAsync();
        var rankings = new RankingService(db);

        var row = Assert.Single(Rows(await rankings.GetCategoryRoundRankingAsync(competition.Category.CategoryId, round.RoundId, includeNonPublic: false)));

        Assert.Equal((team.TeamId, 60m), (row.teamId, row.totalScore));
        Assert.Equal([team.TeamId, elsewhere.TeamId], Rows(await rankings.GetRoundRankingAsync(round.RoundId, includeNonPublic: false)).Select(r => r.teamId));
    }

    /// <summary>Does something just before the marks are read, when the teams already have been.</summary>
    private sealed class BeforeMarks(Func<Task> act) : DbCommandInterceptor
    {
        public bool Happened { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Happened && command.CommandText.Contains("\"Scores\""))
            {
                Happened = true;
                await act();
            }
            return result;
        }
    }

    [Fact]
    public async Task A_ranking_can_be_opened_while_its_event_is_deleted()
    {
        await using var setup = postgres.CreateContext();
        var competition = new Competition(setup);
        var round = competition.AddRound();
        competition.AddSubmission(competition.AddTeam(), round);
        await competition.SaveAsync();
        var deletion = new BeforeMarks(async () =>
        {
            await using var admin = postgres.CreateContext();
            await new EventRepository(admin).HardDeleteAsync(competition.Event.EventId);
        });
        await using var db = postgres.CreateContext(deletion);

        Assert.Empty(Rows(await new RankingService(db).GetRoundRankingAsync(round.RoundId, includeNonPublic: false)));
        Assert.True(deletion.Happened);
    }

    [Fact]
    public async Task The_last_round_shows_the_average_and_earlier_rounds_their_own_score()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var (qualifier, final) = (competition.AddRound(), competition.AddRound());
        var team = competition.AddTeam();
        foreach (var (round, score) in new[] { (qualifier, 6m), (final, 10m) })
            competition.AddScore(
                competition.AddSubmission(team, round), competition.AddJudge(round),
                competition.AddCriteria(round, weight: 100, maxScore: 10), score);
        await competition.SaveAsync();
        var rankings = new RankingService(db);

        Assert.Equal(60m, Assert.Single(Rows(await rankings.GetRoundRankingAsync(qualifier.RoundId, includeNonPublic: false))).totalScore);
        Assert.Equal(80m, Assert.Single(Rows(await rankings.GetRoundRankingAsync(final.RoundId, includeNonPublic: false))).totalScore);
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
            await new RankingService(db).GetEventOverallRankingAsync(competition.Event.EventId, includeNonPublic: false)));

        Assert.Equal(40m, row.totalScore); // (80 + 0) / 2
    }

    [Fact]
    public async Task Practice_rounds_do_not_count_as_submitted_rounds()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var (practice, played) = (competition.AddRound(isCalibration: true), competition.AddRound());
        competition.AddRound(); // not submitted to
        (practice.RoundName, played.RoundName) = ("Practice", "Qualifier");
        var team = competition.AddTeam();
        competition.AddSubmission(team, practice);
        competition.AddSubmission(team, played);
        await competition.SaveAsync();
        var rankings = new RankingService(db);
        var eventId = competition.Event.EventId;

        var overall = JsonSerializer.SerializeToElement(await rankings.GetEventOverallRankingAsync(eventId, includeNonPublic: false))[0];
        var report = JsonSerializer.SerializeToElement(await rankings.GetEventReportAsync(eventId, includeNonPublic: false))[0];

        foreach (var row in new[] { overall, report })
            Assert.Equal((1, 2), (row.GetProperty("submittedRounds").GetInt32(), row.GetProperty("totalRounds").GetInt32()));
        Assert.Equal("Qualifier", report.GetProperty("submittedRoundNames").GetString());
    }

    [Fact]
    public async Task A_category_of_another_event_has_no_overall_ranking()
    {
        await using var db = postgres.CreateContext();
        var (asked, other) = (new Competition(db), new Competition(db));
        asked.AddRound();
        asked.AddTeam();
        var team = other.AddTeam();
        await db.SaveChangesAsync();
        var rankings = new RankingService(db);

        Assert.Empty(Rows(await rankings.GetCategoryEventOverallRankingAsync(other.Category.CategoryId, asked.Event.EventId, includeNonPublic: false)));
        Assert.Equal(team.TeamId, Assert.Single(
            Rows(await rankings.GetCategoryEventOverallRankingAsync(other.Category.CategoryId, other.Event.EventId, includeNonPublic: false))).teamId);
    }

    [Fact]
    public async Task Draft_scores_are_left_out_of_every_ranking()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var submission = competition.AddSubmission(competition.AddTeam(), round);
        competition.AddScore(submission, competition.AddJudge(round), criteria, 6);
        competition.AddScore(submission, competition.AddJudge(round), criteria, 10, isLocked: false);
        await competition.SaveAsync();
        var service = new RankingService(db);

        Assert.Equal(60m, Assert.Single(Rows(await service.GetRoundRankingAsync(round.RoundId, includeNonPublic: false))).totalScore);
        Assert.Equal(60m, Assert.Single(Rows(
            await service.GetCategoryRoundRankingAsync(competition.Category.CategoryId, round.RoundId, includeNonPublic: false))).totalScore);
        Assert.Equal(60m, Assert.Single(Rows(
            await service.GetEventOverallRankingAsync(competition.Event.EventId, includeNonPublic: false))).totalScore);
    }

    [Fact]
    public async Task Judge_agreement_counts_finalized_scores_only()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var submission = competition.AddSubmission(competition.AddTeam(), round);
        competition.AddScore(submission, competition.AddJudge(round), criteria, 6);
        competition.AddScore(submission, competition.AddJudge(round), criteria, 10, isLocked: false);
        await competition.SaveAsync();

        var agreement = await new AnalyticsService(db).GetInterRaterAsync(competition.Event.EventId);

        Assert.Equal(1, agreement.JudgeCount);
    }
}
