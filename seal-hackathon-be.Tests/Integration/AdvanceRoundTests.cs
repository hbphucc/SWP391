using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Criteria;
using SEAL.NET.DTOs.Judge;
using SEAL.NET.DTOs.Score;
using SEAL.NET.DTOs.Submission;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Repositories.Implementations;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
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

    private async Task<(ServiceResult Result, FakeNotificationService Notifications)> AdvanceAsync(Round round)
    {
        await using var db = postgres.CreateContext();
        return await AdvanceAsync(db, round);
    }

    private static async Task<(ServiceResult Result, FakeNotificationService Notifications)> AdvanceAsync(
        ApplicationDbContext db, Round round)
    {
        var notifications = new FakeNotificationService();
        var service = new RoundService(db, notifications, new FakeAuditLogService(), NullLogger<RoundService>.Instance);
        return (await service.AdvanceRoundAsync(null, round.RoundId), notifications);
    }

    private static Task<ServiceResult> SubmitProjectAsync(
        ApplicationDbContext db, Team team, Round round, string project = "project") =>
        new SubmissionService(
                db, new FakeNotificationService(), new AuditLogService(db), NullLogger<SubmissionService>.Instance)
            .SubmitProjectAsync(team.LeaderId, new CreateSubmissionRequest
            {
                TeamId = team.TeamId,
                RoundId = round.RoundId,
                RepositoryUrl = $"https://github.com/example/{project}",
                SlideUrl = "https://example.com/slides.pdf"
            });

    private async Task<List<Submission>> StoredSubmissionsAsync(Team team)
    {
        await using var db = postgres.CreateContext();
        return await db.Submissions.Where(s => s.TeamId == team.TeamId).ToListAsync();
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
        var ranking = RankedTeams(await new RankingService(db).GetRoundRankingAsync(round.RoundId, includeNonPublic: false));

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
            RankedTeams(await new RankingService(after).GetRoundRankingAsync(final.RoundId, includeNonPublic: false)),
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
        first.IsCompleted = true;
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

        var (first, second) = await SaveGate.OverlapAsync(
            postgres, own => AdvanceAsync(own, round), own => AdvanceAsync(own, round));

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.BadRequest), (first.Result.Outcome, second.Result.Outcome));
        Assert.Equal(team.LeaderId, Assert.Single(first.Notifications.Recipients));
        Assert.Empty(second.Notifications.Recipients);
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

        Task<ServiceResult> Finalize(ApplicationDbContext own) => new ScoreService(
                own, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<ScoreService>.Instance)
            .SaveEvaluationAsync(second.Id, new SaveEvaluationRequest
            {
                SubmissionId = chaser.Submissions.Single().SubmissionId, SubmissionRevision = 1, Finalize = true,
                Scores = [new SaveCriterionScoreDto { CriteriaId = criteria.CriteriaId, ScoreValue = 10 }]
            }, isAdmin: false);
        async Task<ServiceResult> Close(ApplicationDbContext own) => (await AdvanceAsync(own, round)).Result;

        var (starter, follower) = await SaveGate.OverlapAsync<ServiceResult>(
            postgres, judgeIsFirst ? Finalize : Close, judgeIsFirst ? Close : Finalize);

        Assert.Equal(ServiceOutcome.Ok, starter.Outcome);
        Assert.Equal(judgeIsFirst ? ServiceOutcome.Ok : ServiceOutcome.BadRequest, follower.Outcome);
        // 70 and 100 average to 85, enough to pass the leader's 80, but only if it was accepted.
        Assert.Equal(next.RoundId, (await StoredAsync(judgeIsFirst ? chaser : leader)).CurrentRoundId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_submission_saved_while_the_round_closes_either_counts_or_is_refused(bool studentIsFirst)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound(); // without a deadline, a team can submit until the round closes
        competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        Scored(competition, round, criteria, competition.AddJudge(round), 8, minutesBeforeDeadline: 5);
        var late = Approved(competition, round);
        await competition.SaveAsync();

        Task<ServiceResult> Submit(ApplicationDbContext own) => SubmitProjectAsync(own, late, round);
        async Task<ServiceResult> Close(ApplicationDbContext own) => (await AdvanceAsync(own, round)).Result;

        var (first, second) = await SaveGate.OverlapAsync<ServiceResult>(
            postgres, studentIsFirst ? Submit : Close, studentIsFirst ? Close : Submit);

        Assert.Equal(ServiceOutcome.Ok, first.Outcome);
        if (studentIsFirst)
        {
            // The new project still needs a score, so the round stays open for it.
            Assert.Equal(ServiceOutcome.Conflict, second.Outcome);
            Assert.Equal(TeamStatus.Approved, (await StoredAsync(late)).Status);
            Assert.Single(await StoredSubmissionsAsync(late));
        }
        else
        {
            Assert.Equal(ServiceOutcome.BadRequest, second.Outcome);
            Assert.Equal(TeamStatus.Eliminated, (await StoredAsync(late)).Status);
            Assert.Empty(await StoredSubmissionsAsync(late));
        }
    }

    [Fact]
    public async Task An_edit_that_arrives_while_the_round_closes_is_refused()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound(); // without a deadline, a team can submit until the round closes
        competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var team = Scored(competition, round, criteria, competition.AddJudge(round), 8, minutesBeforeDeadline: 5);
        await competition.SaveAsync();

        var (close, edit) = await SaveGate.OverlapAsync(
            postgres,
            async own => (await AdvanceAsync(own, round)).Result,
            own => SubmitProjectAsync(own, team, round));

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.BadRequest), (close.Outcome, edit.Outcome));
        Assert.Null(Assert.Single(await StoredSubmissionsAsync(team)).RepositoryUrl);
    }

    [Fact]
    public async Task Sending_a_first_submission_twice_at_once_keeps_one()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        round.SubmissionDeadline = DateTime.UtcNow.AddDays(1);
        var team = Approved(competition, round);
        await competition.SaveAsync();

        var (first, second) = await SaveGate.OverlapAsync(
            postgres,
            own => SubmitProjectAsync(own, team, round, "first"),
            own => SubmitProjectAsync(own, team, round, "second"));

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.Ok), (first.Outcome, second.Outcome));
        Assert.EndsWith("/second", Assert.Single(await StoredSubmissionsAsync(team)).RepositoryUrl);
    }

    [Fact]
    public async Task A_submission_is_reported_as_saved_even_if_notifying_fails()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        round.SubmissionDeadline = DateTime.UtcNow.AddDays(1);
        var team = Approved(competition, round);
        await competition.SaveAsync();

        var result = await new SubmissionService(
                db, new BrokenNotificationService(), new AuditLogService(db), NullLogger<SubmissionService>.Instance)
            .SubmitProjectAsync(team.LeaderId, new CreateSubmissionRequest
            {
                TeamId = team.TeamId, RoundId = round.RoundId,
                RepositoryUrl = "https://github.com/example/project", SlideUrl = "https://example.com/slides.pdf"
            });

        Assert.Equal(ServiceOutcome.Ok, result.Outcome);
        Assert.Single(await StoredSubmissionsAsync(team));
    }

    [Theory]
    [InlineData(true, 0, 0)] // no criteria at all
    [InlineData(true, 0, 10)] // criteria that weigh nothing
    [InlineData(true, 100, 0)] // criteria with a maximum of zero
    [InlineData(false, 0, 0)]
    public async Task A_round_that_gives_no_points_cannot_decide_anything(bool isFinal, int weight, int maxScore)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        if (!isFinal) competition.AddRound();
        if (weight + maxScore > 0) competition.AddCriteria(round, weight, maxScore);
        var team = Approved(competition, round);
        competition.AddSubmission(team, round);
        await competition.SaveAsync();

        var (result, notifications) = await AdvanceAsync(round);

        Assert.Equal(ServiceOutcome.Conflict, result.Outcome);
        Assert.Contains("InvalidScoringConfiguration", JsonSerializer.Serialize(result.Body));
        Assert.Empty(notifications.Recipients);
        Assert.Equal(TeamStatus.Approved, (await StoredAsync(team)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_a_practice_round_never_eliminates_teams(bool hasCriteria)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var practice = competition.AddRound(isCalibration: true);
        practice.MaxTeamsAdvancing = 1;
        practice.PassThreshold = 90;
        var next = competition.AddRound();
        var judge = competition.AddJudge(practice);
        var scored = Approved(competition, practice);
        var unscored = Approved(competition, practice);
        var absent = Approved(competition, practice);
        var pending = competition.AddTeam();
        pending.CurrentRoundId = practice.RoundId;
        var submission = competition.AddSubmission(scored, practice);
        competition.AddSubmission(unscored, practice);
        if (hasCriteria)
            competition.AddScore(submission, judge, competition.AddCriteria(practice, weight: 100, maxScore: 10), 1);
        await competition.SaveAsync();

        var (result, notifications) = await AdvanceAsync(practice);

        Assert.Equal(ServiceOutcome.Ok, result.Outcome);
        foreach (var team in new[] { scored, unscored, absent, pending })
        {
            var stored = await StoredAsync(team);
            Assert.Equal((next.RoundId, team.Status), (stored.CurrentRoundId, stored.Status));
        }
        // A team that is not approved yet is moved, but not told that it continues.
        Assert.Equal(
            new[] { scored.LeaderId, unscored.LeaderId, absent.LeaderId }.Order(), notifications.Recipients.Order());
        Assert.Equal(ServiceOutcome.BadRequest, (await AdvanceAsync(practice)).Result.Outcome);
    }

    [Fact]
    public async Task A_practice_round_cannot_end_the_competition()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var practice = competition.AddRound(isCalibration: true);
        competition.AddCriteria(practice, weight: 100, maxScore: 10);
        var team = Approved(competition, practice);
        await competition.SaveAsync();

        var (result, _) = await AdvanceAsync(practice);

        Assert.Equal(ServiceOutcome.Conflict, result.Outcome);
        var stored = await StoredAsync(team);
        Assert.Equal((practice.RoundId, TeamStatus.Approved, (int?)null), (stored.CurrentRoundId, stored.Status, stored.FinalRank));
    }

    [Fact]
    public async Task A_closed_round_is_not_closed_again_for_a_late_team()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        round.IsCompleted = true;
        var late = Scored(competition, round, criteria, competition.AddJudge(round), 9, minutesBeforeDeadline: 5);
        await competition.SaveAsync();

        var (result, notifications) = await AdvanceAsync(round);

        Assert.Equal(ServiceOutcome.BadRequest, result.Outcome);
        Assert.Empty(notifications.Recipients);
        Assert.Equal(round.RoundId, (await StoredAsync(late)).CurrentRoundId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_team_approved_while_its_round_closes_is_never_left_behind(bool approvalIsFirst)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        Scored(competition, round, criteria, competition.AddJudge(round), 9, minutesBeforeDeadline: 5);
        var late = competition.AddTeam(memberCount: 3);
        late.CurrentRoundId = round.RoundId;
        await competition.SaveAsync();

        Task<ServiceResult> Approve(ApplicationDbContext own) => new AdminTeamService(
                own, new BrokenNotificationService(), new AuditLogService(own), NullLogger<AdminTeamService>.Instance)
            .ApproveTeamAsync(null, late.TeamId);
        async Task<ServiceResult> Close(ApplicationDbContext own) => (await AdvanceAsync(own, round)).Result;

        var (first, second) = await SaveGate.OverlapAsync<ServiceResult>(
            postgres, approvalIsFirst ? Approve : Close, approvalIsFirst ? Close : Approve);

        Assert.Equal(ServiceOutcome.Ok, first.Outcome);
        Assert.Equal(approvalIsFirst ? ServiceOutcome.Ok : ServiceOutcome.BadRequest, second.Outcome);
        // Approved in time, it is judged like the others and has no submission. Too late, it is not approved.
        Assert.Equal(approvalIsFirst ? TeamStatus.Eliminated : TeamStatus.Pending, (await StoredAsync(late)).Status);
    }

    public enum RoundState { Empty, NoPoints, HasPoints, Finalized, Closed, EventCompleted, EventCancelled }

    [Theory]
    [InlineData(RoundState.Empty, true)]
    [InlineData(RoundState.NoPoints, true)]
    [InlineData(RoundState.HasPoints, false)]
    [InlineData(RoundState.Finalized, false)]
    [InlineData(RoundState.Closed, false)]
    [InlineData(RoundState.EventCompleted, false)]
    [InlineData(RoundState.EventCancelled, false)]
    public async Task Templates_can_only_rescue_a_running_round_that_gives_no_points(RoundState state, bool allowed)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        competition.Event.Status = state switch
        {
            RoundState.EventCompleted => EventStatus.Completed,
            RoundState.EventCancelled => EventStatus.Cancelled,
            _ => EventStatus.Ongoing
        };
        var round = competition.AddRound();
        round.IsCompleted = state == RoundState.Closed;
        if (state == RoundState.HasPoints) competition.AddCriteria(round, weight: 100, maxScore: 10);
        if (state is RoundState.NoPoints or RoundState.Finalized)
        {
            var worthless = competition.AddCriteria(round, weight: 0, maxScore: 10);
            competition.AddScore(
                competition.AddSubmission(Approved(competition, round), round),
                competition.AddJudge(round), worthless, 5, isLocked: state == RoundState.Finalized);
        }
        var template = AddTemplate(db);
        await competition.SaveAsync();

        await using var own = postgres.CreateContext();
        var before = await own.Criteria.CountAsync(c => c.RoundId == round.RoundId);
        var result = await ApplyAsync(own, round, template);

        Assert.Equal(allowed ? ServiceOutcome.Ok : ServiceOutcome.BadRequest, result.Outcome);
        Assert.Equal(before + (allowed ? 1 : 0), await own.Criteria.CountAsync(c => c.RoundId == round.RoundId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Criteria_added_while_a_judge_finalizes_are_never_left_unscored(bool judgeIsFirst)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        // Templates can be added to a running round only while it gives no points.
        var criteria = competition.AddCriteria(round, weight: judgeIsFirst ? 50 : 0, maxScore: 10);
        var judge = competition.AddJudge(round);
        var submission = competition.AddSubmission(Approved(competition, round), round);
        var template = AddTemplate(db);
        await competition.SaveAsync();

        Task<ServiceResult> Finalize(ApplicationDbContext own) => new ScoreService(
                own, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<ScoreService>.Instance)
            .SaveEvaluationAsync(judge.Id, new SaveEvaluationRequest
            {
                SubmissionId = submission.SubmissionId, SubmissionRevision = 1, Finalize = true,
                Scores = [new SaveCriterionScoreDto { CriteriaId = criteria.CriteriaId, ScoreValue = 7 }]
            }, isAdmin: false);
        Task<ServiceResult> Apply(ApplicationDbContext own) => ApplyAsync(own, round, template);

        var (first, second) = await SaveGate.OverlapAsync<ServiceResult>(
            postgres, judgeIsFirst ? Finalize : Apply, judgeIsFirst ? Apply : Finalize);

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.BadRequest), (first.Outcome, second.Outcome));
    }

    private static CriteriaTemplate AddTemplate(ApplicationDbContext db)
    {
        var template = new CriteriaTemplate { CriteriaName = $"Template {Guid.NewGuid()}", Weight = 50, MaxScore = 10 };
        db.Add(template);
        return template;
    }

    private static Task<ServiceResult> ApplyAsync(ApplicationDbContext db, Round round, CriteriaTemplate template) =>
        new CriteriaService(db, NullLogger<CriteriaService>.Instance).ApplyTemplatesAsync(
            round.RoundId, new ApplyCriteriaTemplateRequest { TemplateIds = [template.CriteriaTemplateId] });

    [Theory]
    [InlineData(EventStatus.Draft)]
    [InlineData(EventStatus.Published)]
    public async Task An_event_cannot_go_ahead_until_every_round_can_be_scored(EventStatus status)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        competition.Event.Status = status;
        competition.Event.StartDate = DateTime.UtcNow.AddHours(-1);
        competition.AddRound(isCalibration: true); // practice, so it needs no criteria
        await competition.SaveAsync();

        async Task<ServiceResult> ContinueAsync()
        {
            await using var own = postgres.CreateContext();
            var events = new EventService(
                new EventRepository(own), own, new FakeAuditLogService(), NullLogger<EventService>.Instance);
            return status == EventStatus.Draft
                ? await events.PublishEventAsync(null, competition.Event.EventId)
                : await events.StartEventAsync(null, competition.Event.EventId);
        }

        Assert.Equal(ServiceOutcome.BadRequest, (await ContinueAsync()).Outcome); // nothing would be scored

        competition.AddCriteria(competition.AddRound(), weight: 100, maxScore: 10);
        var unfinished = competition.AddRound();
        await competition.SaveAsync();
        var refused = await ContinueAsync();
        Assert.Equal(ServiceOutcome.BadRequest, refused.Outcome);
        Assert.EndsWith($"Missing: {unfinished.RoundName}.", ((ApiError)refused.Body!).Message);

        competition.AddCriteria(unfinished, weight: 100, maxScore: 10);
        await competition.SaveAsync();
        Assert.Equal(ServiceOutcome.Ok, (await ContinueAsync()).Outcome);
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
        var result = await new RoundService(
                request, new BrokenNotificationService(), new FakeAuditLogService(), NullLogger<RoundService>.Instance)
            .AdvanceRoundAsync(null, round.RoundId);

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

        var result = await SubmitProjectAsync(db, lateTeam, round);

        // Nobody could score it any more, and the round could never be settled.
        Assert.Equal(ServiceOutcome.BadRequest, result.Outcome);
        Assert.False(await db.Submissions.AnyAsync(s => s.TeamId == lateTeam.TeamId));
    }

    [Fact]
    public async Task A_judge_is_not_asked_to_score_a_round_that_has_closed()
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound(isCalibration: true); // the only kind that closes before its deadline
        round.SubmissionDeadline = DateTime.UtcNow.AddDays(1);
        competition.Event.Status = EventStatus.Ongoing;
        competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        Scored(competition, round, criteria, competition.AddJudge(round), 8, minutesBeforeDeadline: 5);
        var absent = competition.AddJudge(round);
        await competition.SaveAsync();

        async Task<(JudgeDashboardResponse Dashboard, int Listed)> SeenAsync()
        {
            await using var fresh = postgres.CreateContext();
            var service = new JudgeDashboardService(fresh);
            var listed = await service.GetAssignedTeamsAsync(absent.Id, null, null, "notjudged", null);
            return ((JudgeDashboardResponse)(await service.GetDashboardAsync(absent.Id)).Body!,
                ((List<JudgeAssignedTeamDto>)listed.Body!).Count);
        }

        var (before, listedBefore) = await SeenAsync();
        Assert.Equal((1, 1, 1), (before.Stats.NotJudgedTeams, before.Stats.OpenRounds, listedBefore));
        Assert.NotNull(before.Stats.NearestDeadline);
        Assert.Equal(round.RoundId, before.Events.Single().CurrentRoundId);

        Assert.Equal(ServiceOutcome.Ok, (await AdvanceAsync(round)).Result.Outcome); // before its deadline

        var (after, listedAfter) = await SeenAsync();
        Assert.Equal((0, 0, 0), (after.Stats.NotJudgedTeams, after.Stats.OpenRounds, listedAfter));
        Assert.Null(after.Stats.NearestDeadline);
    }
}
