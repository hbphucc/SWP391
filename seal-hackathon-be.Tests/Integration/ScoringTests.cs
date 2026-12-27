using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Score;
using SEAL.NET.Models.Entities;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Services.Interfaces;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

[Collection(PostgresCollection.Name)]
public class ScoringTests(PostgresFixture postgres)
{
    private readonly FakeNotificationService _notifications = new();
    private readonly FakeAuditLogService _audit = new();

    private sealed record Scene(Competition Competition, Round Round, Team Team, Submission Submission, Criteria Criteria);

    private static Scene Arrange(ApplicationDbContext db)
    {
        var competition = new Competition(db);
        var round = competition.AddRound();
        var team = competition.AddTeam(memberCount: 2);
        var submission = competition.AddSubmission(team, round);
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        return new Scene(competition, round, team, submission, criteria);
    }

    private ScoreService Service(ApplicationDbContext db) => new(db, _notifications, _audit, NullLogger<ScoreService>.Instance);

    private Task<ServiceResult> SubmitAsync(ApplicationDbContext db, Scene scene, ApplicationUser judge, decimal value) =>
        Service(db).SubmitScoreAsync(judge.Id, new CreateScoreRequest
        {
            SubmissionId = scene.Submission.SubmissionId,
            CriteriaId = scene.Criteria.CriteriaId,
            ScoreValue = value
        });

    private Task<ServiceResult> SaveAsync(
        ApplicationDbContext db, Scene scene, ApplicationUser judge, decimal value, bool finalize) =>
        Service(db).SaveEvaluationAsync(judge.Id, new SaveEvaluationRequest
        {
            SubmissionId = scene.Submission.SubmissionId,
            Finalize = finalize,
            Scores = [new SaveCriterionScoreDto { CriteriaId = scene.Criteria.CriteriaId, ScoreValue = value }]
        }, isAdmin: false);

    /// <summary>Reads through a new context, so the answer comes from the database.</summary>
    private async Task<List<Score>> StoredScoresAsync(Scene scene)
    {
        await using var db = postgres.CreateContext();
        return await db.Scores.Where(s => s.SubmissionId == scene.Submission.SubmissionId).ToListAsync();
    }

    [Fact]
    public async Task Finalized_scores_cannot_be_changed_through_either_endpoint()
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        var judge = scene.Competition.AddJudge(scene.Round);
        await scene.Competition.SaveAsync();

        Assert.Equal(ServiceOutcome.Ok, (await SaveAsync(db, scene, judge, 6, finalize: false)).Outcome);
        Assert.Empty(_notifications.Recipients); // a draft is not announced
        Assert.Equal(ServiceOutcome.Ok, (await SaveAsync(db, scene, judge, 7, finalize: true)).Outcome);
        Assert.Equal(2, _notifications.Recipients.Count); // both team members

        Assert.Equal(ServiceOutcome.BadRequest, (await SaveAsync(db, scene, judge, 10, finalize: false)).Outcome);
        Assert.Equal(ServiceOutcome.BadRequest, (await SubmitAsync(db, scene, judge, 10)).Outcome);

        var stored = Assert.Single(await StoredScoresAsync(scene));
        Assert.Equal(7m, stored.ScoreValue);
        Assert.True(stored.IsLocked);
        Assert.Equal(["save_score_draft", "finalize_score"], _audit.Actions);
    }

    [Fact]
    public async Task Finalizing_needs_a_score_for_every_criterion()
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        var judge = scene.Competition.AddJudge(scene.Round);
        var second = scene.Competition.AddCriteria(scene.Round, weight: 50, maxScore: 10);
        await scene.Competition.SaveAsync();

        Assert.Equal(ServiceOutcome.BadRequest, (await SaveAsync(db, scene, judge, 7, finalize: true)).Outcome);
        Assert.Empty(await StoredScoresAsync(scene));

        // One criterion from an earlier draft, the other sent now: complete, so both lock.
        await Service(db).SubmitScoreAsync(judge.Id, new CreateScoreRequest
        {
            SubmissionId = scene.Submission.SubmissionId, CriteriaId = second.CriteriaId, ScoreValue = 4
        });
        Assert.Equal(ServiceOutcome.Ok, (await SaveAsync(db, scene, judge, 7, finalize: true)).Outcome);
        Assert.All(await StoredScoresAsync(scene), s => Assert.True(s.IsLocked));
    }

    [Fact]
    public async Task Scores_cannot_change_once_the_round_is_closed()
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        var judge = scene.Competition.AddJudge(scene.Round);
        scene.Round.IsCompleted = true;
        await scene.Competition.SaveAsync();

        Assert.Equal(ServiceOutcome.BadRequest, (await SubmitAsync(db, scene, judge, 5)).Outcome);
        Assert.Equal(ServiceOutcome.BadRequest, (await SaveAsync(db, scene, judge, 5, finalize: true)).Outcome);
        Assert.Empty(await StoredScoresAsync(scene));
    }

    [Fact]
    public async Task An_admin_sees_the_average_the_ranking_uses()
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        scene.Competition.AddScore(scene.Submission, scene.Competition.AddJudge(scene.Round), scene.Criteria, 6);
        var drafting = scene.Competition.AddJudge(scene.Round);
        scene.Competition.AddScore(scene.Submission, drafting, scene.Criteria, 10, isLocked: false);
        await scene.Competition.SaveAsync();

        async Task<decimal?> SeenByAsync(Guid userId, bool isAdmin) =>
            ((ScoreEvaluationResponse)(await Service(db).GetEvaluationAsync(
                userId, scene.Submission.SubmissionId, isAdmin)).Body!).Criteria.Single().ScoreValue;

        Assert.Equal(6m, await SeenByAsync(Guid.NewGuid(), isAdmin: true));
        Assert.Equal(10m, await SeenByAsync(drafting.Id, isAdmin: false)); // their own draft
    }

    public enum Rival { Draft, SingleScore, Finalize }

    [Theory]
    [InlineData(Rival.Draft, true)]
    [InlineData(Rival.Draft, false)]
    [InlineData(Rival.SingleScore, true)]
    [InlineData(Rival.SingleScore, false)]
    [InlineData(Rival.Finalize, true)]
    [InlineData(Rival.Finalize, false)]
    public async Task A_finalized_score_survives_another_save_at_the_same_moment(Rival kind, bool finalizeIsFirst)
    {
        await using var arrange = postgres.CreateContext();
        var scene = Arrange(arrange);
        var judge = scene.Competition.AddJudge(scene.Round);
        scene.Competition.AddScore(scene.Submission, judge, scene.Criteria, 1, isLocked: false);
        await scene.Competition.SaveAsync();

        Task<ServiceResult> Finalize(ApplicationDbContext db) => SaveAsync(db, scene, judge, 7, finalize: true);
        Task<ServiceResult> Other(ApplicationDbContext db) => kind == Rival.SingleScore
            ? SubmitAsync(db, scene, judge, 2)
            : SaveAsync(db, scene, judge, 2, finalize: kind == Rival.Finalize);

        var (first, second) = await SaveGate.OverlapAsync<ServiceResult>(
            postgres, finalizeIsFirst ? Finalize : Other, finalizeIsFirst ? Other : Finalize);

        // Whatever locks first stays. Only a draft or a single score can still be replaced.
        var firstLocks = finalizeIsFirst || kind == Rival.Finalize;
        Assert.Equal(ServiceOutcome.Ok, first.Outcome);
        Assert.Equal(firstLocks ? ServiceOutcome.BadRequest : ServiceOutcome.Ok, second.Outcome);
        var stored = Assert.Single(await StoredScoresAsync(scene));
        Assert.True(stored.IsLocked);
        Assert.Equal(!finalizeIsFirst && kind == Rival.Finalize ? 2m : 7m, stored.ScoreValue);
        Assert.Equal(2, _notifications.Recipients.Count); // one announcement to two members
    }

    [Fact]
    public async Task Scores_cannot_be_finalized_while_the_round_gives_no_points()
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        scene.Criteria.Weight = 0;
        var judge = scene.Competition.AddJudge(scene.Round);
        await scene.Competition.SaveAsync();

        Assert.Equal(ServiceOutcome.BadRequest, (await SaveAsync(db, scene, judge, 7, finalize: true)).Outcome);
        Assert.Empty(await StoredScoresAsync(scene));
        Assert.Equal(ServiceOutcome.Ok, (await SaveAsync(db, scene, judge, 7, finalize: false)).Outcome);
    }

    [Fact]
    public async Task Two_first_drafts_at_the_same_moment_keep_one_score()
    {
        await using var arrange = postgres.CreateContext();
        var scene = Arrange(arrange);
        var judge = scene.Competition.AddJudge(scene.Round);
        await scene.Competition.SaveAsync();

        var (first, second) = await SaveGate.OverlapAsync(
            postgres,
            db => SaveAsync(db, scene, judge, 4, finalize: false),
            db => SaveAsync(db, scene, judge, 6, finalize: false));

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.Ok), (first.Outcome, second.Outcome));
        Assert.Equal(6m, Assert.Single(await StoredScoresAsync(scene)).ScoreValue);
    }

    [Fact]
    public async Task Finalized_scores_are_reported_as_saved_even_if_notifying_fails()
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        var judge = scene.Competition.AddJudge(scene.Round);
        await scene.Competition.SaveAsync();

        var result = await new ScoreService(
                db, new BrokenNotificationService(), new AuditLogService(db), NullLogger<ScoreService>.Instance)
            .SaveEvaluationAsync(judge.Id, new SaveEvaluationRequest
            {
                SubmissionId = scene.Submission.SubmissionId, Finalize = true,
                Scores = [new SaveCriterionScoreDto { CriteriaId = scene.Criteria.CriteriaId, ScoreValue = 7 }]
            }, isAdmin: false);

        Assert.Equal(ServiceOutcome.Ok, result.Outcome);
        Assert.True(Assert.Single(await StoredScoresAsync(scene)).IsLocked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_score_is_not_saved_without_its_audit_entry(bool wholeEvaluation)
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        var judge = scene.Competition.AddJudge(scene.Round);
        await scene.Competition.SaveAsync();
        var service = new ScoreService(db, _notifications, new BrokenAuditLog(), NullLogger<ScoreService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => wholeEvaluation
            ? service.SaveEvaluationAsync(judge.Id, new SaveEvaluationRequest
            {
                SubmissionId = scene.Submission.SubmissionId, Finalize = true,
                Scores = [new SaveCriterionScoreDto { CriteriaId = scene.Criteria.CriteriaId, ScoreValue = 7 }]
            }, isAdmin: false)
            : service.SubmitScoreAsync(judge.Id, new CreateScoreRequest
            {
                SubmissionId = scene.Submission.SubmissionId, CriteriaId = scene.Criteria.CriteriaId, ScoreValue = 7
            }));

        Assert.Empty(await StoredScoresAsync(scene));
        Assert.Empty(_notifications.Recipients);
    }

    private sealed class BrokenAuditLog : IAuditLogService
    {
        public Task LogAsync(Guid? actorUserId, string action, string entityType, string? entityId, string? description) =>
            throw new InvalidOperationException("The audit log is down.");
    }

    [Fact]
    public async Task Many_judges_saving_at_the_same_moment_all_succeed()
    {
        await using var arrange = postgres.CreateContext();
        var competition = new Competition(arrange);
        var round = competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        var work = Enumerable.Range(0, 30).Select(_ =>
        {
            var team = competition.AddTeam();
            return new { Judge = competition.AddJudge(round), Submission = competition.AddSubmission(team, round) };
        }).ToList();
        await competition.SaveAsync();

        var outcomes = await Task.WhenAll(work.Select(async w =>
        {
            await using var db = postgres.CreateContext();
            return (await new ScoreService(db, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<ScoreService>.Instance)
                .SaveEvaluationAsync(w.Judge.Id, new SaveEvaluationRequest
                {
                    SubmissionId = w.Submission.SubmissionId, Finalize = true,
                    Scores = [new SaveCriterionScoreDto { CriteriaId = criteria.CriteriaId, ScoreValue = 7 }]
                }, isAdmin: false)).Outcome;
        }));

        Assert.All(outcomes, o => Assert.Equal(ServiceOutcome.Ok, o));
    }

    [Fact]
    public async Task Judges_without_an_assignment_for_the_team_are_refused()
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        var stranger = scene.Competition.AddUser();
        var otherTeamsJudge = scene.Competition.AddJudge(scene.Round, scene.Competition.AddTeam());
        await scene.Competition.SaveAsync();

        foreach (var judge in new[] { stranger, otherTeamsJudge })
        {
            Assert.Equal(ServiceOutcome.Forbidden, (await SubmitAsync(db, scene, judge, 5)).Outcome);
            Assert.Equal(ServiceOutcome.Forbidden, (await SaveAsync(db, scene, judge, 5, finalize: true)).Outcome);
        }
        Assert.Empty(await StoredScoresAsync(scene));
    }

    [Theory]
    [InlineData(-0.5, false)]
    [InlineData(0, true)]
    [InlineData(10, true)]
    [InlineData(10.5, false)]
    public async Task Scores_must_stay_between_zero_and_the_criterion_maximum(double value, bool accepted)
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        var judge = scene.Competition.AddJudge(scene.Round);
        await scene.Competition.SaveAsync();
        var expected = accepted ? ServiceOutcome.Ok : ServiceOutcome.BadRequest;

        Assert.Equal(expected, (await SubmitAsync(db, scene, judge, (decimal)value)).Outcome);
        Assert.Equal(expected, (await SaveAsync(db, scene, judge, (decimal)value, finalize: false)).Outcome);
        Assert.Equal(accepted ? 1 : 0, (await StoredScoresAsync(scene)).Count);
    }

    [Fact]
    public async Task A_mentor_cannot_submit_a_single_score_for_their_own_team()
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        // The assignment covers the whole category, so it includes the mentored team.
        var judge = scene.Competition.AddJudge(scene.Round);
        scene.Competition.AddMentor(judge, scene.Team, scene.Round);
        await scene.Competition.SaveAsync();

        Assert.Equal(ServiceOutcome.BadRequest, (await SubmitAsync(db, scene, judge, 10)).Outcome);
        Assert.Empty(await StoredScoresAsync(scene));
    }

    [Fact]
    public async Task A_mentor_cannot_save_an_evaluation_for_their_own_team()
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        var judge = scene.Competition.AddJudge(scene.Round);
        scene.Competition.AddMentor(judge, scene.Team, scene.Round);
        await scene.Competition.SaveAsync();

        Assert.Equal(ServiceOutcome.BadRequest, (await SaveAsync(db, scene, judge, 10, finalize: true)).Outcome);
        Assert.Empty(await StoredScoresAsync(scene));
    }

    [Fact]
    public async Task An_unanswered_mentor_invitation_does_not_block_judging()
    {
        await using var db = postgres.CreateContext();
        var scene = Arrange(db);
        var judge = scene.Competition.AddJudge(scene.Round);
        scene.Competition.AddMentor(judge, scene.Team, scene.Round, isActive: false);
        await scene.Competition.SaveAsync();

        Assert.Equal(ServiceOutcome.Ok, (await SubmitAsync(db, scene, judge, 8)).Outcome);
    }
}
