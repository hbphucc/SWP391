using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.DTOs.Judge;
using SEAL.NET.DTOs.Score;
using SEAL.NET.DTOs.Submission;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Services.Interfaces;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

[Collection(PostgresCollection.Name)]
public class AdvanceRoundTests(PostgresFixture postgres)
{
    private static readonly DateTime Deadline = DateTime.UtcNow;

    private sealed record Row(Guid teamId);

    private static Guid[] RankedTeams(object ranking) =>
        [.. JsonSerializer.Deserialize<List<Row>>(JsonSerializer.Serialize(ranking))!.Select(r => r.teamId)];

    /// <summary>Adds an approved team that submitted to the round and got this finalized score.</summary>
    private static Team Scored(
        Competition competition, Round round, Criteria criteria, ApplicationUser judge,
        decimal score, int minutesBeforeDeadline, string name = "Team")
    {
        var team = Approved(competition, round, name);
        var submission = competition.AddSubmission(team, round, Deadline.AddMinutes(-minutesBeforeDeadline));
        competition.AddScore(submission, judge, criteria, score);
        return team;
    }

    private static Team Approved(Competition competition, Round round, string name = "Team")
    {
        var team = competition.AddTeam(name);
        team.Status = TeamStatus.Approved;
        team.CurrentRoundId = round.RoundId;
        return team;
    }

    private async Task<(ServiceResult Result, FakeNotificationService Notifications)> AdvanceAsync(
        Round round, SaveBarrier? barrier = null)
    {
        await using var db = barrier == null ? postgres.CreateContext() : postgres.CreateContext(barrier);
        var notifications = new FakeNotificationService();
        var service = new RoundService(db, notifications, NullLogger<RoundService>.Instance);
        return (await service.AdvanceRoundAsync(round.RoundId), notifications);
    }

    private async Task<Team> StoredAsync(Team team)
    {
        await using var db = postgres.CreateContext();
        return await db.Teams.SingleAsync(t => t.TeamId == team.TeamId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_tie_for_the_last_place_goes_to_the_team_ranked_higher(bool earlyTeamIsAddedFirst)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        round.MaxTeamsAdvancing = 1;
        var next = competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var judge = competition.AddJudge(round);
        // Several late teams, so picking the right one by luck is unlikely.
        Team? early = null;
        if (earlyTeamIsAddedFirst) early = Scored(competition, round, criteria, judge, 8, minutesBeforeDeadline: 60);
        for (var i = 1; i <= 5; i++) Scored(competition, round, criteria, judge, 8, minutesBeforeDeadline: i);
        early ??= Scored(competition, round, criteria, judge, 8, minutesBeforeDeadline: 60);
        await competition.SaveAsync();
        var ranking = RankedTeams(await new RankingService(db).GetRoundRankingAsync(round.RoundId));

        Assert.Equal(ServiceOutcome.Ok, (await AdvanceAsync(round)).Result.Outcome);

        Assert.Equal(early.TeamId, ranking[0]);
        await using var after = postgres.CreateContext();
        var advanced = await after.Teams.Where(t => t.CurrentRoundId == next.RoundId).ToListAsync();
        Assert.Equal(early.TeamId, Assert.Single(advanced).TeamId);
    }

    [Fact]
    public async Task Final_ranks_and_the_champion_match_the_ranking_when_scores_tie()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var final = competition.AddRound();
        var criteria = competition.AddCriteria(final, weight: 100, maxScore: 10);
        var judge = competition.AddJudge(final);
        for (var i = 1; i <= 4; i++) Scored(competition, final, criteria, judge, 8, minutesBeforeDeadline: i);
        var early = Scored(competition, final, criteria, judge, 8, minutesBeforeDeadline: 60);
        await competition.SaveAsync();

        Assert.Equal(ServiceOutcome.Ok, (await AdvanceAsync(final)).Result.Outcome);

        await using var after = postgres.CreateContext();
        var byFinalRank = await after.Teams
            .Where(t => t.CategoryId == competition.Category.CategoryId)
            .OrderBy(t => t.FinalRank).ToListAsync();
        Assert.Equal(
            RankedTeams(await new RankingService(after).GetRoundRankingAsync(final.RoundId)),
            byFinalRank.Select(t => t.TeamId));
        Assert.Equal(early.TeamId, byFinalRank[0].TeamId);
        Assert.Equal(TeamStatus.Champion, byFinalRank[0].Status);
    }

    [Fact]
    public async Task A_team_that_skipped_the_final_cannot_win_it()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var first = competition.AddRound();
        var final = competition.AddRound();
        var firstCriteria = competition.AddCriteria(first, weight: 100, maxScore: 10);
        var finalCriteria = competition.AddCriteria(final, weight: 100, maxScore: 10);
        var judge = competition.AddJudge(first);
        // Averages 50, which passes the default threshold of 40.
        var absent = Scored(competition, first, firstCriteria, judge, 10, minutesBeforeDeadline: 60);
        absent.CurrentRoundId = final.RoundId;
        var finalist = Scored(competition, final, finalCriteria, judge, 9, minutesBeforeDeadline: 5);
        await competition.SaveAsync();

        Assert.Equal(ServiceOutcome.Ok, (await AdvanceAsync(final)).Result.Outcome);

        Assert.Equal(TeamStatus.Champion, (await StoredAsync(finalist)).Status);
        var stored = await StoredAsync(absent);
        Assert.Equal(TeamStatus.Eliminated, stored.Status);
        Assert.Equal("Eliminated because no project was submitted.", stored.EliminationReason);
    }

    [Fact]
    public async Task Draft_scores_do_not_decide_who_advances()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        round.MaxTeamsAdvancing = 1;
        var next = competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var judge = competition.AddJudge(round);
        var better = Scored(competition, round, criteria, judge, 8, minutesBeforeDeadline: 5);
        var boosted = Approved(competition, round);
        var submission = competition.AddSubmission(boosted, round);
        competition.AddScore(submission, judge, criteria, 6);
        competition.AddScore(submission, competition.AddJudge(round), criteria, 10, isLocked: false);
        competition.AddScore(submission, competition.AddJudge(round), criteria, 10, isLocked: false);
        await competition.SaveAsync();

        Assert.Equal(ServiceOutcome.Ok, (await AdvanceAsync(round)).Result.Outcome);

        Assert.Equal(next.RoundId, (await StoredAsync(better)).CurrentRoundId);
        Assert.Equal(TeamStatus.Eliminated, (await StoredAsync(boosted)).Status);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_round_cannot_close_while_a_submission_has_no_finalized_score(bool hasDraft, bool isFinal)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        if (!isFinal) competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var judge = competition.AddJudge(round);
        Scored(competition, round, criteria, judge, 8, minutesBeforeDeadline: 5);
        var waiting = Approved(competition, round);
        var submission = competition.AddSubmission(waiting, round);
        if (hasDraft) competition.AddScore(submission, judge, criteria, 9, isLocked: false);
        await competition.SaveAsync();

        var (result, notifications) = await AdvanceAsync(round);

        Assert.Equal(ServiceOutcome.Conflict, result.Outcome);
        Assert.Empty(notifications.Recipients);
        Assert.Equal(TeamStatus.Approved, (await StoredAsync(waiting)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_admins_closing_a_round_together_announce_it_once(bool isFinal)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        if (!isFinal) competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var team = Scored(competition, round, criteria, competition.AddJudge(round), 8, minutesBeforeDeadline: 5);
        await competition.SaveAsync();
        var barrier = new SaveBarrier(participants: 2, patience: TimeSpan.FromMilliseconds(500));

        var attempts = await Task.WhenAll(AdvanceAsync(round, barrier), AdvanceAsync(round, barrier));

        Assert.Equal(
            [ServiceOutcome.Ok, ServiceOutcome.BadRequest],
            attempts.Select(a => a.Result.Outcome).Order());
        Assert.Equal(team.LeaderId, Assert.Single(attempts.SelectMany(a => a.Notifications.Recipients)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_score_saved_while_the_round_closes_either_counts_or_is_refused(bool judgeIsFirst)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        round.MaxTeamsAdvancing = 1;
        var next = competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var first = competition.AddJudge(round);
        var leader = Scored(competition, round, criteria, first, 8, minutesBeforeDeadline: 5);
        var chaser = Scored(competition, round, criteria, first, 7, minutesBeforeDeadline: 5);
        var second = competition.AddJudge(round);
        await competition.SaveAsync();

        // Whoever starts is held at the moment of saving while the other comes in.
        var hold = new SaveBarrier(participants: 2, patience: TimeSpan.FromMilliseconds(700));

        async Task<ServiceOutcome> FinalizeAsync(bool starts)
        {
            if (!starts) await Task.Delay(300);
            await using var own = starts ? postgres.CreateContext(hold) : postgres.CreateContext();
            var service = new ScoreService(
                own, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<ScoreService>.Instance);
            return (await service.SaveEvaluationAsync(second.Id, new SaveEvaluationRequest
            {
                SubmissionId = chaser.Submissions.Single().SubmissionId, Finalize = true,
                Scores = [new SaveCriterionScoreDto { CriteriaId = criteria.CriteriaId, ScoreValue = 10 }]
            }, isAdmin: false)).Outcome;
        }

        async Task<ServiceOutcome> CloseAsync(bool starts)
        {
            if (!starts) await Task.Delay(300);
            return (await AdvanceAsync(round, starts ? hold : null)).Result.Outcome;
        }

        var outcomes = await Task.WhenAll(FinalizeAsync(judgeIsFirst), CloseAsync(!judgeIsFirst));

        Assert.Equal([judgeIsFirst ? ServiceOutcome.Ok : ServiceOutcome.BadRequest, ServiceOutcome.Ok], outcomes);
        // 70 and 100 average to 85, enough to pass the leader's 80, but only if it was accepted.
        Assert.Equal(next.RoundId, (await StoredAsync(judgeIsFirst ? chaser : leader)).CurrentRoundId);
    }

    private sealed class BrokenNotifications : INotificationService
    {
        public Task CreateAsync(Guid userId, string title, string message, string type = "info") =>
            throw new InvalidOperationException("Notifications are down.");
        public Task CreateForUsersAsync(IEnumerable<Guid> userIds, string title, string message, string type = "info") =>
            throw new InvalidOperationException("Notifications are down.");
    }

    [Fact]
    public async Task Results_that_were_saved_are_reported_as_saved_even_if_notifying_fails()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        var next = competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var team = Scored(competition, round, criteria, competition.AddJudge(round), 8, minutesBeforeDeadline: 5);
        await competition.SaveAsync();

        await using var request = postgres.CreateContext();
        var result = await new RoundService(request, new BrokenNotifications(), NullLogger<RoundService>.Instance)
            .AdvanceRoundAsync(round.RoundId);

        Assert.Equal(ServiceOutcome.Ok, result.Outcome);
        Assert.Equal(next.RoundId, (await StoredAsync(team)).CurrentRoundId);
    }

    [Fact]
    public async Task A_closed_round_takes_no_submissions_even_before_its_deadline()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        round.SubmissionDeadline = DateTime.UtcNow.AddDays(1);
        round.IsCompleted = true;
        var lateTeam = Approved(competition, round); // approved after the round closed
        await competition.SaveAsync();

        var result = await new SubmissionService(db, new FakeNotificationService(), new FakeAuditLogService())
            .SubmitProjectAsync(lateTeam.LeaderId, new CreateSubmissionRequest
            {
                TeamId = lateTeam.TeamId,
                RoundId = round.RoundId,
                RepositoryUrl = "https://github.com/example/project",
                SlideUrl = "https://example.com/slides.pdf"
            });

        // Nobody could score it any more, and the round could never be settled.
        Assert.Equal(ServiceOutcome.BadRequest, result.Outcome);
        Assert.False(await db.Submissions.AnyAsync(s => s.TeamId == lateTeam.TeamId));
    }

    [Fact]
    public async Task A_judge_is_not_asked_to_score_a_round_that_has_closed()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        Scored(competition, round, criteria, competition.AddJudge(round), 8, minutesBeforeDeadline: 5);
        var absent = competition.AddJudge(round);
        await competition.SaveAsync();

        async Task<int> AwaitingAsync()
        {
            await using var fresh = postgres.CreateContext();
            var dashboard = await new JudgeDashboardService(fresh).GetDashboardAsync(absent.Id);
            return ((JudgeDashboardResponse)dashboard.Body!).Stats.NotJudgedTeams;
        }

        Assert.Equal(1, await AwaitingAsync());
        Assert.Equal(ServiceOutcome.Ok, (await AdvanceAsync(round)).Result.Outcome);
        Assert.Equal(0, await AwaitingAsync());
    }
}
