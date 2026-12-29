using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Event;
using SEAL.NET.DTOs.Judge;
using SEAL.NET.DTOs.Round;
using SEAL.NET.DTOs.Score;
using SEAL.NET.DTOs.Submission;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Repositories.Implementations;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Services.Interfaces;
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

    private static EventService Events(ApplicationDbContext db, IAuditLogService? audit = null) =>
        new(new EventRepository(db), db, audit ?? new FakeAuditLogService(), NullLogger<EventService>.Instance);

    private static RoundService Rounds(ApplicationDbContext db, IAuditLogService? audit = null) =>
        new(db, new FakeNotificationService(), audit ?? new FakeAuditLogService(), NullLogger<RoundService>.Instance);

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

    private static Task<ServiceResult> EvaluateAsync(
        ApplicationDbContext db, Scene scene, bool finalize = true, int? seen = null) =>
        Scores(db).SaveEvaluationAsync(scene.Judge.Id, new SaveEvaluationRequest
        {
            SubmissionId = scene.Submission.SubmissionId, SubmissionRevision = seen ?? scene.Submission.Revision, Finalize = finalize,
            Scores = [new SaveCriterionScoreDto { CriteriaId = scene.Criteria.CriteriaId, ScoreValue = 7 }]
        }, isAdmin: false);

    private static Task<ServiceResult> ScoreOneAsync(ApplicationDbContext db, Scene scene, int? seen = null) =>
        Scores(db).SubmitScoreAsync(scene.Judge.Id, new CreateScoreRequest
        {
            SubmissionId = scene.Submission.SubmissionId, SubmissionRevision = seen ?? scene.Submission.Revision, CriteriaId = scene.Criteria.CriteriaId, ScoreValue = 7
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
        Assert.Equal(code, CodeOf(await WithAsync(db => Rounds(db).AdvanceRoundAsync(null, scene.Round.RoundId))));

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

        var result = await WithAsync(db => Events(db).CompleteEventAsync(null, scene.Event.EventId));

        Assert.Equal(allowed ? null : "ResultsNotReady", CodeOf(result));
        Assert.Equal(allowed ? EventStatus.Completed : EventStatus.Ongoing, await StatusAsync(scene));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closing_the_final_while_another_admin_cancels_gives_one_result(bool closeIsFirst)
    {
        var scene = await ArrangeAsync(s => s.Final.IsCalibration = true, scored: true); // so the first round is the final

        Task<ServiceResult> Close(ApplicationDbContext db) => Rounds(db).AdvanceRoundAsync(null, scene.Round.RoundId);
        Task<ServiceResult> Cancel(ApplicationDbContext db) => Events(db).CancelEventAsync(null, scene.Event.EventId, null);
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
            db => Events(db).CancelEventAsync(null, scene.Event.EventId, null),
            db => kind == Work.Submit ? SubmitAsync(db, scene) : EvaluateAsync(db, scene));

        Assert.Equal((ServiceOutcome.Ok, "EventCancelled"), (cancel.Outcome, CodeOf(work)));
    }

    private static UpdateEventRequest UpdateOf(Event stored, Action<UpdateEventRequest> change)
    {
        var request = new UpdateEventRequest
        {
            EventName = stored.EventName,
            RegistrationStartDate = stored.RegistrationStartDate, RegistrationEndDate = stored.RegistrationEndDate,
            StartDate = stored.StartDate, EndDate = stored.EndDate, TrackIds = []
        };
        change(request);
        return request;
    }

    [Fact]
    public async Task A_finished_event_keeps_its_dates_but_can_still_be_described()
    {
        var scene = await ArrangeAsync(s => s.Event.Status = EventStatus.Completed);
        var stored = await WithAsync(db => db.Events.SingleAsync(e => e.EventId == scene.Event.EventId));
        UpdateEventRequest Request(DateTime endDate, params Guid[] tracks) =>
            UpdateOf(stored, r => (r.Description, r.EndDate, r.TrackIds) = ("The winners", endDate, [.. tracks]));
        Task<ServiceResult> Update(UpdateEventRequest request) =>
            WithAsync(db => Events(db).UpdateEventAsync(null, scene.Event.EventId, request));

        Assert.Equal("EventEnded", CodeOf(await Update(Request(stored.EndDate.AddDays(1)))));
        Assert.Equal("EventEnded", CodeOf(await Update(Request(stored.EndDate, Guid.NewGuid()))));
        Assert.Equal(ServiceOutcome.Ok, (await Update(Request(stored.EndDate))).Outcome);
    }

    [Theory]
    [InlineData(EventStatus.Ongoing, false)]
    [InlineData(EventStatus.Published, true)] // it can still be postponed
    public async Task Registration_cannot_open_again_once_the_event_runs(EventStatus status, bool canMove)
    {
        // The start is still to come in this scene, so only the status can tell that it runs.
        var scene = await ArrangeAsync(s =>
        {
            s.Event.Status = status;
            s.Competition.Remove(s.Submission);
        });
        async Task<ServiceOutcome> UpdateAsync(Action<UpdateEventRequest> change)
        {
            var stored = await WithAsync(db => db.Events.SingleAsync(e => e.EventId == scene.Event.EventId));
            return (await WithAsync(db =>
                Events(db).UpdateEventAsync(null, scene.Event.EventId, UpdateOf(stored, change)))).Outcome;
        }

        var expected = canMove ? ServiceOutcome.Ok : ServiceOutcome.BadRequest;
        Assert.Equal(expected, await UpdateAsync(r => r.StartDate = r.StartDate.AddMinutes(-1)));
        Assert.Equal(expected, await UpdateAsync(r => r.RegistrationEndDate = r.RegistrationEndDate.AddHours(1)));
        // A team has registered, so it cannot be made to look as if registration ended earlier.
        Assert.Equal(ServiceOutcome.BadRequest, await UpdateAsync(r => r.RegistrationEndDate = DateTime.UtcNow.AddMinutes(-1)));
        Assert.Equal(ServiceOutcome.Ok, await UpdateAsync(r => r.EndDate = r.EndDate.AddDays(1)));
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

    private Task<ServiceResult> CreateRoundAsync(Scene scene, int order, bool isPractice = false) => WithAsync(db =>
        Rounds(db).CreateRoundAsync(scene.Event.EventId, new CreateRoundRequest
        {
            RoundName = "Extra", RoundOrder = order, IsCalibration = isPractice, SubmissionDeadline = scene.Event.StartDate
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
    [InlineData(TeamStatus.Approved, false, "EarlierRoundOpen")]
    [InlineData(TeamStatus.Eliminated, false, "EarlierRoundOpen")] // it would count as zero for the finalist
    [InlineData(TeamStatus.Approved, true, "EarlierRoundOpen")]
    [InlineData(TeamStatus.Pending, true, null)] // it was never let in
    [InlineData(TeamStatus.Eliminated, true, null)]
    public async Task The_final_waits_for_earlier_rounds_and_their_teams(TeamStatus status, bool earlierIsClosed, string? code)
    {
        var scene = await ArrangeAsync(s =>
        {
            s.Competition.AddRound(isCalibration: true).RoundOrder = 0; // practice never holds anything up
            s.Team.Status = status;
            s.Round.IsCompleted = earlierIsClosed;
            var finalist = s.Competition.AddTeam();
            finalist.Status = TeamStatus.Approved;
            finalist.CurrentRoundId = s.Final.RoundId;
        });

        var result = await WithAsync(db => Rounds(db).AdvanceRoundAsync(null, scene.Final.RoundId));

        Assert.Equal(code, CodeOf(result));
        Assert.Equal(code == null ? EventStatus.Completed : EventStatus.Ongoing, await StatusAsync(scene));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_round_closes_early_only_if_nobody_can_lose_by_it(bool isPractice)
    {
        var scene = await ArrangeAsync(s =>
        {
            s.Competition.Remove(s.Submission);
            s.Round.IsCalibration = isPractice;
            s.Round.SubmissionDeadline = DateTime.UtcNow.AddHours(1);
        });
        Task<ServiceResult> Close() => WithAsync(db => Rounds(db).AdvanceRoundAsync(null, scene.Round.RoundId));

        Assert.Equal(isPractice ? null : "SubmissionsOpen", CodeOf(await Close()));
        Assert.Equal(TeamStatus.Approved, (await StoredTeamAsync(scene)).Status);
        if (isPractice) return;

        DateTime? justPassed = DateTime.UtcNow.AddMinutes(-1);
        await WithAsync(db => db.Rounds.Where(r => r.RoundId == scene.Round.RoundId)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.SubmissionDeadline, justPassed)));
        Assert.Equal(ServiceOutcome.Ok, (await Close()).Outcome);
        Assert.Equal(TeamStatus.Eliminated, (await StoredTeamAsync(scene)).Status);
    }

    public enum Reorder { MoveTheirs, MoveAnotherBefore, ScorePracticeBefore, AddBefore, AddPracticeBefore, AddAfter }

    [Theory]
    [InlineData(Reorder.MoveTheirs, TeamStatus.Approved, false)]
    [InlineData(Reorder.MoveTheirs, TeamStatus.Pending, false)] // it can still be approved
    [InlineData(Reorder.MoveTheirs, TeamStatus.Eliminated, true)]
    [InlineData(Reorder.MoveAnotherBefore, TeamStatus.Approved, false)]
    [InlineData(Reorder.MoveAnotherBefore, TeamStatus.Eliminated, true)]
    [InlineData(Reorder.ScorePracticeBefore, TeamStatus.Approved, false)]
    [InlineData(Reorder.AddBefore, TeamStatus.Approved, false)]
    [InlineData(Reorder.AddPracticeBefore, TeamStatus.Approved, true)]
    [InlineData(Reorder.AddAfter, TeamStatus.Approved, true)]
    public async Task No_team_is_made_to_skip_a_scored_round(Reorder change, TeamStatus status, bool allowed)
    {
        Round practice = null!;
        var scene = await ArrangeAsync(s =>
        {
            s.Competition.Remove(s.Submission);
            s.Team.Status = status;
            practice = s.Competition.AddRound(isCalibration: true);
            practice.RoundOrder = -1;
            s.Competition.AddTeam(); // in no round yet, so it cannot skip one
        });
        Task<ServiceResult> Update(Round round, Action<UpdateRoundRequest> set) => WithAsync(db =>
            Rounds(db).UpdateRoundAsync(scene.Event.EventId, round.RoundId, Unchanged(scene with { Round = round }, set)));

        var result = change switch
        {
            Reorder.MoveTheirs => await Update(scene.Round, r => r.RoundOrder = 3),
            Reorder.MoveAnotherBefore => await Update(scene.Final, r => r.RoundOrder = 0),
            Reorder.ScorePracticeBefore => await Update(practice, r => r.IsCalibration = false),
            _ => await CreateRoundAsync(
                scene, change == Reorder.AddAfter ? 3 : 0, isPractice: change == Reorder.AddPracticeBefore)
        };

        Assert.Equal(allowed ? null : "TeamsWouldSkipRound", CodeOf(result));
        Assert.Equal(allowed, result.Outcome is ServiceOutcome.Ok or ServiceOutcome.Created);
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

        Assert.Equal(ServiceOutcome.Ok, (await WithAsync(db => Rounds(db).AdvanceRoundAsync(null, scene.Round.RoundId))).Outcome);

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
        Assert.Equal(ServiceOutcome.Ok, (await WithAsync(db => EvaluateAsync(db, scene, seen: 2))).Outcome);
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

        Assert.Equal((ServiceOutcome.Ok, judgeIsFirst ? "SubmissionScored" : "SubmissionChanged"), (first.Outcome, CodeOf(second)));
        var url = await WithAsync(db => db.Submissions
            .Where(s => s.SubmissionId == scene.Submission.SubmissionId).Select(s => s.RepositoryUrl).SingleAsync());
        Assert.Equal(judgeIsFirst ? null : "https://github.com/example/edited", url);
    }

    [Fact]
    public async Task A_judge_cannot_finalize_a_submission_that_changed_after_review()
    {
        var scene = await ArrangeAsync();
        var seen = (await SeenAsync(scene)).SubmissionRevision;
        Assert.Equal(ServiceOutcome.Ok, (await WithAsync(db => SubmitAsync(db, scene))).Outcome);

        Assert.Equal("SubmissionChanged", CodeOf(await WithAsync(db => EvaluateAsync(db, scene, seen: seen))));
        // Drafts too, or the next check would take them for marks of the new version.
        Assert.Equal("SubmissionChanged", CodeOf(await WithAsync(db => EvaluateAsync(db, scene, finalize: false, seen))));
        Assert.Equal("SubmissionChanged", CodeOf(await WithAsync(db => ScoreOneAsync(db, scene, seen))));
        Assert.False(await WithAsync(db => db.Scores.AnyAsync(s => s.JudgeId == scene.Judge.Id)));

        seen = (await SeenAsync(scene)).SubmissionRevision;
        Assert.Equal(ServiceOutcome.Ok, (await WithAsync(db => EvaluateAsync(db, scene, seen: seen))).Outcome);
    }

    [Fact]
    public async Task Draft_scores_are_not_reused_for_a_new_submission_revision()
    {
        Criteria second = null!;
        var scene = await ArrangeAsync(s => second = s.Competition.AddCriteria(s.Round, weight: 50, maxScore: 10));
        Task<ServiceResult> SaveAsync(bool finalize, int seen, params Criteria[] marked) =>
            WithAsync(db => Scores(db).SaveEvaluationAsync(scene.Judge.Id, new SaveEvaluationRequest
            {
                SubmissionId = scene.Submission.SubmissionId, SubmissionRevision = seen, Finalize = finalize,
                Scores = [.. marked.Select(c => new SaveCriterionScoreDto { CriteriaId = c.CriteriaId, ScoreValue = 7, Comment = "Good" })]
            }, isAdmin: false));
        async Task<(bool Outdated, decimal?[] Marks, string Queue, int ToJudge)> ShownAsync()
        {
            var form = await SeenAsync(scene);
            Assert.All(form.Criteria, c => Assert.Equal("Good", c.Comment)); // still there to check
            var queue = JsonSerializer.SerializeToElement((await WithAsync(db =>
                new SubmissionService(db, new FakeNotificationService(), new FakeAuditLogService(), NullLogger<SubmissionService>.Instance)
                    .GetScoringQueueAsync(scene.Judge.Id, isAdmin: false))).Body);
            var toJudge = (List<JudgeAssignedTeamDto>)(await WithAsync(db =>
                new JudgeDashboardService(db).GetAssignedTeamsAsync(scene.Judge.Id, null, null, "notjudged", null))).Body!;
            return (form.HasOutdatedDraft, [.. form.Criteria.Select(c => c.ScoreValue)],
                queue[0].GetProperty("status").GetString()!, toJudge.Count);
        }

        Assert.Equal(ServiceOutcome.Ok, (await SaveAsync(finalize: false, 1, scene.Criteria, second)).Outcome);
        var before = await ShownAsync();
        Assert.Equal((false, "scored", 0), (before.Outdated, before.Queue, before.ToJudge));
        Assert.Equal([7m, 7m], before.Marks);

        Assert.Equal(ServiceOutcome.Ok, (await WithAsync(db => SubmitAsync(db, scene))).Outcome);
        var after = await ShownAsync();
        Assert.Equal((true, "pending", 1), (after.Outdated, after.Queue, after.ToJudge));
        Assert.Equal([null, null], after.Marks);

        // Marking one criterion again does not bring back the old mark of the other.
        Assert.Equal(ServiceOutcome.BadRequest, (await SaveAsync(finalize: true, 2, scene.Criteria)).Outcome);
        Assert.Equal(ServiceOutcome.Ok, (await WithAsync(db => ScoreOneAsync(db, scene, seen: 2))).Outcome);
        Assert.True((await SeenAsync(scene)).HasOutdatedDraft);
        Assert.Equal(ServiceOutcome.BadRequest, (await SaveAsync(finalize: true, 2)).Outcome);

        Assert.Equal(ServiceOutcome.Ok, (await SaveAsync(finalize: true, 2, second)).Outcome);
        Assert.Equal([(2, true), (2, true)], await WithAsync(async db =>
            (await db.Scores.Where(s => s.JudgeId == scene.Judge.Id).ToListAsync()).Select(s => (s.SubmissionRevision, s.IsLocked)).ToList()));
    }

    private Task<ScoreEvaluationResponse> SeenAsync(Scene scene) => WithAsync(async db =>
        (ScoreEvaluationResponse)(await Scores(db).GetEvaluationAsync(
            scene.Judge.Id, scene.Submission.SubmissionId, isAdmin: false)).Body!);

    // ---- Audit log ----

    [Theory]
    [InlineData("update_event", EventStatus.Published)]
    [InlineData("publish_event", EventStatus.Draft)]
    [InlineData("start_event", EventStatus.Published)]
    [InlineData("complete_event", EventStatus.Ongoing)]
    [InlineData("cancel_event", EventStatus.Ongoing)]
    [InlineData("close_round", EventStatus.Ongoing)]
    public async Task Changing_an_event_and_recording_who_did_it_happen_together(string action, EventStatus status)
    {
        var admin = Guid.Empty;
        var scene = await ArrangeAsync(s =>
        {
            s.Event.Status = status;
            if (action == "start_event") s.Event.StartDate = DateTime.UtcNow.AddHours(-1);
            if (action == "complete_event") s.Team.Status = TeamStatus.Eliminated;
            admin = s.Competition.AddUser().Id;
        }, scored: true);
        var id = scene.Event.EventId;
        var stored = await WithAsync(db => db.Events.SingleAsync(e => e.EventId == id));
        Task<ServiceResult> Act(ApplicationDbContext db, IAuditLogService audit) => action switch
        {
            "update_event" => Events(db, audit).UpdateEventAsync(admin, id, UpdateOf(stored, r => r.EventName = "Renamed")),
            "publish_event" => Events(db, audit).PublishEventAsync(admin, id),
            "start_event" => Events(db, audit).StartEventAsync(admin, id),
            "complete_event" => Events(db, audit).CompleteEventAsync(admin, id),
            "cancel_event" => Events(db, audit).CancelEventAsync(admin, id, "Storm"),
            _ => Rounds(db, audit).AdvanceRoundAsync(admin, scene.Round.RoundId)
        };
        async Task<(EventStatus, string, bool)> StateAsync() => await WithAsync(async db =>
        {
            var now = await db.Events.Include(e => e.Rounds).SingleAsync(e => e.EventId == id);
            return (now.Status, now.EventName, now.Rounds.Any(r => r.IsCompleted));
        });

        var before = await StateAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => WithAsync(db => Act(db, new BrokenAuditLog())));
        Assert.Equal(before, await StateAsync());

        Assert.Equal(ServiceOutcome.Ok, (await WithAsync(db => Act(db, new AuditLogService(db)))).Outcome);
        Assert.NotEqual(before, await StateAsync());
        var entry = await WithAsync(db => db.AuditLogs.SingleAsync(l => l.ActorUserId == admin));
        Assert.Equal((action, action == "close_round" ? scene.Round.RoundId : id), (entry.Action, Guid.Parse(entry.EntityId!)));
        if (action == "cancel_event") Assert.Contains("Storm", entry.Description);
    }

    [Fact]
    public async Task A_refused_change_is_not_recorded()
    {
        var scene = await ArrangeAsync(s => s.Event.Status = EventStatus.Completed);
        var audit = new FakeAuditLogService();

        Assert.Equal(ServiceOutcome.BadRequest, (await WithAsync(db =>
            Events(db, audit).CancelEventAsync(null, scene.Event.EventId, null))).Outcome);
        Assert.Equal("EventEnded", CodeOf(await WithAsync(db =>
            Rounds(db, audit).AdvanceRoundAsync(null, scene.Round.RoundId))));

        Assert.Empty(audit.Actions);
    }
}
