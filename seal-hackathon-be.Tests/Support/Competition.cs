using SEAL.NET.Data;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;

namespace SEAL.NET.Tests.Support;

/// <summary>Builds one event with its own users, teams and rounds. Call SaveAsync to store it.</summary>
public sealed class Competition
{
    private readonly ApplicationDbContext _db;
    private int _roundOrder;

    public Competition(ApplicationDbContext db)
    {
        _db = db;
        Event = new Event
        {
            EventName = "Test event",
            Status = EventStatus.Ongoing, // registration is still open, so every kind of test can use it
            RegistrationStartDate = DateTime.UtcNow.AddDays(-1),
            RegistrationEndDate = DateTime.UtcNow.AddDays(1),
            StartDate = DateTime.UtcNow.AddDays(2),
            EndDate = DateTime.UtcNow.AddDays(3)
        };
        Category = new Category { CategoryName = "Web", EventId = Event.EventId };
        _db.AddRange(Event, Category);
    }

    public Event Event { get; }
    public Category Category { get; }

    public void Add(object entity) => _db.Add(entity);

    /// <summary>Takes back something added before, for a scene that differs in one point.</summary>
    public void Remove(object entity) => _db.Remove(entity);

    public Task SaveAsync() => _db.SaveChangesAsync();

    public ApplicationUser AddUser()
    {
        var id = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = id,
            FullName = "Test user",
            UserName = $"{id:N}@test.local",
            NormalizedUserName = $"{id:N}@TEST.LOCAL",
            Email = $"{id:N}@test.local",
            NormalizedEmail = $"{id:N}@TEST.LOCAL",
            SecurityStamp = Guid.NewGuid().ToString(),
            IsApproved = true
        };
        _db.Add(user);
        return user;
    }

    /// <summary>Adds a team whose leader counts as one of its <paramref name="memberCount"/> members.</summary>
    public Team AddTeam(string name = "Team", int memberCount = 1, ApplicationUser? leader = null)
    {
        var team = new Team
        {
            TeamName = $"{name}-{Guid.NewGuid():N}",
            CategoryId = Category.CategoryId,
            LeaderId = (leader ?? AddUser()).Id
        };
        _db.Add(team);
        _db.Add(new TeamMember { TeamId = team.TeamId, UserId = team.LeaderId, Role = "Leader" });
        for (var i = 1; i < memberCount; i++)
            _db.Add(new TeamMember { TeamId = team.TeamId, UserId = AddUser().Id, Role = "Member" });

        return team;
    }

    public TeamInvitation Invite(Team team, ApplicationUser invitee)
    {
        var invitation = new TeamInvitation
        {
            TeamId = team.TeamId,
            InviterUserId = team.LeaderId,
            InviteeUserId = invitee.Id,
            JoiningUserId = invitee.Id
        };
        _db.Add(invitation);
        return invitation;
    }

    public TeamInvitation AskToJoin(Team team, ApplicationUser applicant)
    {
        var request = new TeamInvitation
        {
            TeamId = team.TeamId,
            InviterUserId = applicant.Id,
            InviteeUserId = team.LeaderId,
            JoiningUserId = applicant.Id
        };
        _db.Add(request);
        return request;
    }

    public Round AddRound(bool isCalibration = false)
    {
        var round = new Round
        {
            RoundName = $"Round {++_roundOrder}",
            RoundOrder = _roundOrder,
            IsCalibration = isCalibration,
            EventId = Event.EventId
        };
        _db.Add(round);
        return round;
    }

    public Criteria AddCriteria(Round round, decimal weight, decimal maxScore)
    {
        var criteria = new Criteria
        {
            CriteriaName = $"Weight {weight}",
            Weight = weight,
            MaxScore = maxScore,
            RoundId = round.RoundId
        };
        _db.Add(criteria);
        return criteria;
    }

    public Submission AddSubmission(Team team, Round round, DateTime? submittedAt = null)
    {
        var submission = new Submission
        {
            TeamId = team.TeamId,
            RoundId = round.RoundId,
            SubmittedAt = submittedAt ?? DateTime.UtcNow
        };
        _db.Add(submission);
        return submission;
    }

    /// <summary>Assigns a new judge to the whole category, or to one team when given.</summary>
    public ApplicationUser AddJudge(Round round, Team? onlyTeam = null) => AddJudge(round.RoundId, onlyTeam);

    public ApplicationUser AddJudge(Guid roundId, Team? onlyTeam = null)
    {
        var judge = AddUser();
        _db.Add(new JudgeAssignment
        {
            JudgeId = judge.Id,
            RoundId = roundId,
            CategoryId = Category.CategoryId,
            TeamId = onlyTeam?.TeamId
        });
        return judge;
    }

    public void AddMentor(ApplicationUser mentor, Team team, Round round, bool isActive = true)
    {
        _db.Add(new MentorAssignment
        {
            MentorUserId = mentor.Id,
            TeamId = team.TeamId,
            RoundId = round.RoundId,
            IsActive = isActive,
            Status = isActive ? InvitationStatus.Accepted : InvitationStatus.Pending
        });
    }

    public void AddScore(Submission submission, ApplicationUser judge, Criteria criteria, decimal value, bool isLocked = true)
    {
        _db.Add(new Score
        {
            SubmissionId = submission.SubmissionId,
            JudgeId = judge.Id,
            CriteriaId = criteria.CriteriaId,
            ScoreValue = value,
            SubmissionRevision = submission.Revision,
            IsLocked = isLocked
        });
    }
}
