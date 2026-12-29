using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Event;
using SEAL.NET.DTOs.Round;
using SEAL.NET.DTOs.Score;
using SEAL.NET.DTOs.Submission;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Repositories.Implementations;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

/// <summary>What each state of an event and its rounds allows. The tables are in docs/BUSINESS_RULES.md.</summary>
[Collection(PostgresCollection.Name)]
public class EventLifecycleTests(PostgresFixture postgres)
{
    private sealed record Scene(
        Competition Competition, Round Round, Round Final, Team Team, Submission Submission,
        Criteria Criteria, ApplicationUser Judge)
    {
        public Event Event => Competition.Event;
    }

    /// <summary>A running event: one team has submitted to the first of two rounds.</summary>
    private async Task<Scene> ArrangeAsync(Action<Scene>? change = null, bool scored = false)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var round = competition.AddRound();
        var final = competition.AddRound();
        var criteria = competition.AddCriteria(round, weight: 100, maxScore: 10);
        competition.AddCriteria(final, weight: 100, maxScore: 10);
        var team = competition.AddTeam(memberCount: 3);
        team.Status = TeamStatus.Approved;
        team.CurrentRoundId = round.RoundId;
        var submission = competition.AddSubmission(team, round);
        var judge = competition.AddJudge(round);
        if (scored) competition.AddScore(submission, judge, criteria, 8);
        var scene = new Scene(competition, round, final, team, submission, criteria, judge);
        change?.Invoke(scene);
        await competition.SaveAsync();
        return scene;
    }

    private async Task<T> WithAsync<T>(Func<ApplicationDbContext, Task<T>> act)
    {
        await using var db = postgres.CreateContext();
        return await act(db);
    }

    private static string? CodeOf(ServiceResult result) => (result.Body as ApiError)?.Code;

    private static EventService Events(ApplicationDbContext db) =>
        new(new EventRepository(db), db, NullLogger<EventService>.Instance);

    private static RoundService Rounds(ApplicationDbContext db) =>
        new(db, new FakeNotificationService(), NullLogger<RoundService>.Instance);

    private static ScoreService Scores(ApplicationDbContext db) =>
        new(db, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<ScoreService>.Instance);

    private static Task<ServiceResult> SubmitAsync(ApplicationDbContext db, Scene scene, string project = "new") =>
        new SubmissionService(db, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<SubmissionService>.Instance)
            .SubmitProjectAsync(scene.Team.LeaderId, new CreateSubmissionRequest
            {
                TeamId = scene.Team.TeamId,
                RoundId = scene.Round.RoundId,
                RepositoryUrl = $"https://github.com/example/{project}",
                SlideUrl = "https://example.com/slides.pdf"
            });

    private static Task<ServiceResult> EvaluateAsync(ApplicationDbContext db, Scene scene, bool finalize = true) =>
        Scores(db).SaveEvaluationAsync(scene.Judge.Id, new SaveEvaluationRequest
        {
            SubmissionId = scene.Submission.SubmissionId, Finalize = finalize,
            Scores = [new SaveCriterionScoreDto { CriteriaId = scene.Criteria.CriteriaId, ScoreValue = 7 }]
        }, isAdmin: false);

    private static Task<ServiceResult> ScoreOneAsync(ApplicationDbContext db, Scene scene) =>
        Scores(db).SubmitScoreAsync(scene.Judge.Id, new CreateScoreRequest
        {
            SubmissionId = scene.Submission.SubmissionId, CriteriaId = scene.Criteria.CriteriaId, ScoreValue = 7
        });

    private Task<EventStatus> StatusAsync(Scene scene) =>
        WithAsync(db => db.Events.Where(e => e.EventId == scene.Event.EventId).Select(e => e.Status).SingleAsync());

    private Task<Team> StoredTeamAsync(Scene scene) =>
        WithAsync(db => db.Teams.SingleAsync(t => t.TeamId == scene.Team.TeamId));

    private Task<Round?> StoredRoundAsync(Round round) =>
        WithAsync(db => db.Rounds.SingleOrDefaultAsync(r => r.RoundId == round.RoundId));

    // ---- Events ----

    [Theory]
    [InlineData(EventStatus.Published, "EventNotStarted")]
    [InlineData(EventStatus.Completed, "EventEnded")]
    [InlineData(EventStatus.Cancelled, "EventCancelled")]
    public async Task Only_a_running_event_takes_projects_scores_and_results(EventStatus status, string code)
    {
        var scene = await ArrangeAsync(s =>
        {
            s.Event.Status = status;
            s.Competition.AddScore(s.Submission, s.Competition.AddJudge(s.Round), s.Criteria, 8);
        });

        Assert.Equal(code, CodeOf(await WithAsync(db => SubmitAsync(db, scene))));
        Assert.Equal(code, CodeOf(await WithAsync(db => ScoreOneAsync(db, scene))));
        Assert.Equal(code, CodeOf(await WithAsync(db => EvaluateAsync(db, scene))));
        Assert.Equal(code, CodeOf(await WithAsync(db => Rounds(db).AdvanceRoundAsync(scene.Round.RoundId))));

        Assert.Null(await WithAsync(db => db.Submissions
            .Where(s => s.SubmissionId == scene.Submission.SubmissionId).Select(s => s.RepositoryUrl).SingleAsync()));
        Assert.False(await WithAsync(db => db.Scores.AnyAsync(s => s.JudgeId == scene.Judge.Id)));
        Assert.Equal(scene.Round.RoundId, (await StoredTeamAsync(scene)).CurrentRoundId);
        Assert.Equal(status, await StatusAsync(scene));
    }

    [Theory]
    [InlineData(TeamStatus.Approved, false)]
    [InlineData(TeamStatus.Active, false)]
    [InlineData(TeamStatus.Eliminated, true)]
    public async Task An_event_is_completed_by_hand_only_when_nobody_is_left_to_rank(TeamStatus status, bool allowed)
    {
        var scene = await ArrangeAsync(s => s.Team.Status = status);

        var result = await WithAsync(db => Events(db).CompleteEventAsync(scene.Event.EventId));

        Assert.Equal(allowed ? null : "ResultsNotReady", CodeOf(result));
        Assert.Equal(allowed ? EventStatus.Completed : EventStatus.Ongoing, await StatusAsync(scene));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closing_the_final_while_another_admin_cancels_gives_one_result(bool closeIsFirst)
    {
        var scene = await ArrangeAsync(s => s.Final.IsCalibration = true, scored: true); // so the first round is the final

        Task<ServiceResult> Close(ApplicationDbContext db) => Rounds(db).AdvanceRoundAsync(scene.Round.RoundId);
        Task<ServiceResult> Cancel(ApplicationDbContext db) => Events(db).CancelEventAsync(scene.Event.EventId);
        var (first, second) = await SaveGate.OverlapAsync<ServiceResult>(
            postgres, closeIsFirst ? Close : Cancel, closeIsFirst ? Cancel : Close);

        Assert.Equal(ServiceOutcome.Ok, first.Outcome);
        Assert.NotEqual(ServiceOutcome.Ok, second.Outcome);
        var team = await StoredTeamAsync(scene);
        Assert.Equal(
            closeIsFirst ? (EventStatus.Completed, TeamStatus.Champion, 1) : (EventStatus.Cancelled, TeamStatus.Approved, (int?)null),
            (await StatusAsync(scene), team.Status, team.FinalRank));
    }

    public enum Work { Submit, Finalize }

    [Theory]
    [InlineData(Work.Submit)]
    [InlineData(Work.Finalize)]
    public async Task Work_that_arrives_while_the_event_is_cancelled_is_refused(Work kind)
    {
        var scene = await ArrangeAsync();

        var (cancel, work) = await SaveGate.OverlapAsync(
            postgres,
            db => Events(db).CancelEventAsync(scene.Event.EventId),
            db => kind == Work.Submit ? SubmitAsync(db, scene) : EvaluateAsync(db, scene));

        Assert.Equal((ServiceOutcome.Ok, "EventCancelled"), (cancel.Outcome, CodeOf(work)));
    }

    [Fact]
    public async Task A_finished_event_keeps_its_dates_but_can_still_be_described()
    {
        var scene = await ArrangeAsync(s => s.Event.Status = EventStatus.Completed);
        var stored = await WithAsync(db => db.Events.SingleAsync(e => e.EventId == scene.Event.EventId));
        UpdateEventRequest Request(DateTime endDate, params Guid[] tracks) => new()
        {
            EventName = stored.EventName, Description = "The winners",
            RegistrationStartDate = stored.RegistrationStartDate, RegistrationEndDate = stored.RegistrationEndDate,
            StartDate = stored.StartDate, EndDate = endDate, TrackIds = [.. tracks]
        };
        Task<ServiceResult> Update(UpdateEventRequest request) =>
            WithAsync(db => Events(db).UpdateEventAsync(scene.Event.EventId, request));

        Assert.Equal("EventEnded", CodeOf(await Update(Request(stored.EndDate.AddDays(1)))));
        Assert.Equal("EventEnded", CodeOf(await Update(Request(stored.EndDate, Guid.NewGuid()))));
        Assert.Equal(ServiceOutcome.Ok, (await Update(Request(stored.EndDate))).Outcome);
    }

    // ---- Rounds ----

    private static UpdateRoundRequest Unchanged(Scene scene, Action<UpdateRoundRequest>? change = null)
    {
        var request = new UpdateRoundRequest
        {
            RoundName = scene.Round.RoundName,
            RoundOrder = scene.Round.RoundOrder,
            SubmissionDeadline = scene.Event.StartDate,
            MaxTeamsAdvancing = scene.Round.MaxTeamsAdvancing,
            PassThreshold = scene.Round.PassThreshold,
            IsCalibration = scene.Round.IsCalibration,
            PromptDocumentId = scene.Round.PromptDocumentId
        };
        change?.Invoke(request);
        return request;
    }

    private Task<ServiceResult> UpdateAsync(Scene scene, UpdateRoundRequest request) =>
        WithAsync(db => Rounds(db).UpdateRoundAsync(scene.Event.EventId, scene.Round.RoundId, request));

    [Fact]
    public async Task Once_a_team_has_submitted_only_the_deadline_of_the_round_can_move()
    {
        var scene = await ArrangeAsync();
        Action<UpdateRoundRequest>[] rules =
        [
            r => r.RoundName = "Renamed", r => r.RoundOrder = 9, r => r.MaxTeamsAdvancing = 1,
            r => r.PassThreshold = 90, r => r.IsCalibration = true, r => r.PromptDocumentId = Guid.NewGuid()
        ];

        foreach (var rule in rules)
            Assert.Equal(ServiceOutcome.BadRequest, (await UpdateAsync(scene, Unchanged(scene, rule))).Outcome);

        var later = scene.Event.StartDate.AddHours(1);
        Assert.Equal(ServiceOutcome.Ok,
            (await UpdateAsync(scene, Unchanged(scene, r => r.SubmissionDeadline = later))).Outcome);
        Assert.Equal(later, (await StoredRoundAsync(scene.Round))!.SubmissionDeadline!.Value, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_round_edited_while_a_team_submits_keeps_the_rules_the_team_saw()
    {
        var scene = await ArrangeAsync(s => s.Competition.Remove(s.Submission));

        var (submit, edit) = await SaveGate.OverlapAsync(
            postgres,
            db => SubmitAsync(db, scene),
            db => Rounds(db).UpdateRoundAsync(
                scene.Event.EventId, scene.Round.RoundId, Unchanged(scene, r => r.PassThreshold = 90)));

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.BadRequest), (submit.Outcome, edit.Outcome));
        Assert.Null((await StoredRoundAsync(scene.Round))!.PassThreshold);
    }

    [Theory]
    [InlineData(EventStatus.Ongoing, "RoundClosed")]
    [InlineData(EventStatus.Completed, "EventEnded")]
    [InlineData(EventStatus.Cancelled, "EventCancelled")]
    public async Task The_rounds_behind_a_result_cannot_change(EventStatus status, string code)
    {
        var scene = await ArrangeAsync(s =>
        {
            s.Competition.Remove(s.Submission); // so nothing but the state protects the round
            s.Round.IsCompleted = true;
            s.Event.Status = status;
        });

        // Not even the deadline.
        Assert.Equal(code, CodeOf(await UpdateAsync(scene, Unchanged(scene))));
        Assert.Equal(code, CodeOf(await WithAsync(db =>
            Rounds(db).DeleteRoundAsync(scene.Event.EventId, scene.Round.RoundId))));
        Assert.Equal(code, CodeOf(await CreateRoundAsync(scene, order: 0)));
        Assert.NotNull(await StoredRoundAsync(scene.Round));

        var after = await CreateRoundAsync(scene, order: 3);
        Assert.Equal(status == EventStatus.Ongoing ? null : code, CodeOf(after));
        Assert.Equal(
            status == EventStatus.Ongoing ? 3 : 2,
            await WithAsync(db => db.Rounds.CountAsync(r => r.EventId == scene.Event.EventId)));
    }

    private Task<ServiceResult> CreateRoundAsync(Scene scene, int order) => WithAsync(db =>
        Rounds(db).CreateRoundAsync(scene.Event.EventId, new CreateRoundRequest
        {
            RoundName = "Extra", RoundOrder = order, SubmissionDeadline = scene.Event.StartDate
        }));

    [Fact]
    public async Task A_round_with_a_submission_cannot_be_deleted()
    {
        var scene = await ArrangeAsync();

        var result = await WithAsync(db => Rounds(db).DeleteRoundAsync(scene.Event.EventId, scene.Round.RoundId));

        Assert.Equal("RoundHasSubmissions", CodeOf(result));
        Assert.True(await WithAsync(db => db.Submissions.AnyAsync(s => s.TeamId == scene.Team.TeamId)));
    }

    [Fact]
    public async Task Teams_of_a_deleted_round_go_to_the_next_open_one()
    {
        var scene = await ArrangeAsync(s => s.Competition.Remove(s.Submission));

        var result = await WithAsync(db => Rounds(db).DeleteRoundAsync(scene.Event.EventId, scene.Round.RoundId));

        Assert.Equal(ServiceOutcome.Ok, result.Outcome);
        Assert.Null(await StoredRoundAsync(scene.Round));
        Assert.Equal(scene.Final.RoundId, (await StoredTeamAsync(scene)).CurrentRoundId);
    }

    [Theory]
    [InlineData(EventStatus.Ongoing, false)]
    [InlineData(EventStatus.Published, true)]
    public async Task A_running_event_keeps_a_scored_round_to_end_with(EventStatus status, bool allowed)
    {
        var scene = await ArrangeAsync(s =>
        {
            s.Competition.Remove(s.Submission);
            s.Final.IsCalibration = true;
            s.Event.Status = status;
        });

        var practice = await UpdateAsync(scene, Unchanged(scene, r => r.IsCalibration = true));
        if (allowed) await UpdateAsync(scene, Unchanged(scene));
        var delete = await WithAsync(db => Rounds(db).DeleteRoundAsync(scene.Event.EventId, scene.Round.RoundId));

        var expected = allowed ? null : "LastScoredRound";
        Assert.Equal((expected, expected), (CodeOf(practice), CodeOf(delete)));
    }

    [Theory]
    [InlineData(TeamStatus.Approved, "EarlierRoundOpen")]
    [InlineData(TeamStatus.Pending, null)] // it was never let in
    [InlineData(TeamStatus.Eliminated, null)]
    public async Task The_final_waits_for_teams_in_an_earlier_round(TeamStatus status, string? code)
    {
        var scene = await ArrangeAsync(s =>
        {
            s.Team.Status = status;
            var finalist = s.Competition.AddTeam();
            finalist.Status = TeamStatus.Approved;
            finalist.CurrentRoundId = s.Final.RoundId;
        });

        var result = await WithAsync(db => Rounds(db).AdvanceRoundAsync(scene.Final.RoundId));

        Assert.Equal(code, CodeOf(result));
        Assert.Equal(code == null ? EventStatus.Completed : EventStatus.Ongoing, await StatusAsync(scene));
    }

    [Fact]
    public async Task Teams_do_not_move_on_to_a_round_that_has_closed()
    {
        var scene = await ArrangeAsync(s =>
        {
            s.Final.IsCompleted = true;
            var last = s.Competition.AddRound();
            s.Competition.AddCriteria(last, weight: 100, maxScore: 10);
        }, scored: true);

        Assert.Equal(ServiceOutcome.Ok, (await WithAsync(db => Rounds(db).AdvanceRoundAsync(scene.Round.RoundId))).Outcome);

        Assert.Equal(3, await WithAsync(db => db.Teams
            .Where(t => t.TeamId == scene.Team.TeamId).Select(t => t.CurrentRound!.RoundOrder).SingleAsync()));
    }

    // ---- Submissions and scores ----

    [Fact]
    public async Task Scores_are_finalized_only_after_the_submission_deadline()
    {
        var scene = await ArrangeAsync(s => s.Round.SubmissionDeadline = DateTime.UtcNow.AddHours(1));

        Assert.Equal("SubmissionsOpen", CodeOf(await WithAsync(db => EvaluateAsync(db, scene))));
        Assert.Equal(ServiceOutcome.Ok, (await WithAsync(db => EvaluateAsync(db, scene, finalize: false))).Outcome);
        // A draft does not stop the team from improving its project.
        Assert.Equal(ServiceOutcome.Ok, (await WithAsync(db => SubmitAsync(db, scene))).Outcome);

        DateTime? justPassed = DateTime.UtcNow.AddMinutes(-1);
        await WithAsync(db => db.Rounds.Where(r => r.RoundId == scene.Round.RoundId)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.SubmissionDeadline, justPassed)));
        Assert.Equal(ServiceOutcome.Ok, (await WithAsync(db => EvaluateAsync(db, scene))).Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_finalized_score_belongs_to_the_project_the_judge_saw(bool judgeIsFirst)
    {
        // Without a deadline, a team and a judge can meet at any time.
        var scene = await ArrangeAsync();

        Task<ServiceResult> Finalize(ApplicationDbContext db) => EvaluateAsync(db, scene);
        Task<ServiceResult> Edit(ApplicationDbContext db) => SubmitAsync(db, scene, "edited");
        var (first, second) = await SaveGate.OverlapAsync<ServiceResult>(
            postgres, judgeIsFirst ? Finalize : Edit, judgeIsFirst ? Edit : Finalize);

        Assert.Equal((ServiceOutcome.Ok, judgeIsFirst ? "SubmissionScored" : null), (first.Outcome, CodeOf(second)));
        var url = await WithAsync(db => db.Submissions
            .Where(s => s.SubmissionId == scene.Submission.SubmissionId).Select(s => s.RepositoryUrl).SingleAsync());
        Assert.Equal(judgeIsFirst ? null : "https://github.com/example/edited", url);
    }
}
