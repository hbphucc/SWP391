using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Score;
using SEAL.NET.Models.Entities;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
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

    private ScoreService Service(ApplicationDbContext db) => new(db, _notifications, _audit);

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
