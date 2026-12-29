using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Category;
using SEAL.NET.DTOs.Event;
using SEAL.NET.DTOs.Round;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Repositories.Interfaces;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    public class EventService : IEventService
    {
        private readonly IEventRepository _eventRepository;
        private readonly ApplicationDbContext _context;
        private readonly IAuditLogService _auditLogService;
        private readonly ILogger<EventService> _logger;

        // The repository and this context resolve to the same scoped DbContext, so
        // attaching track-categories here and saving via the repository is atomic.
        public EventService(
            IEventRepository eventRepository,
            ApplicationDbContext context,
            IAuditLogService auditLogService,
            ILogger<EventService> logger)
        {
            _eventRepository = eventRepository;
            _context = context;
            _auditLogService = auditLogService;
            _logger = logger;
        }

        private static bool HasValidDateChain(
            DateTime registrationStartDate,
            DateTime registrationEndDate,
            DateTime startDate,
            DateTime endDate)
        {
            return registrationStartDate < registrationEndDate &&
                   registrationEndDate <= startDate &&
                   startDate < endDate;
        }

        /// <summary>
        /// Materializes a per-event <see cref="Category"/> for each active track in
        /// <paramref name="trackIds"/> that isn't already attached to the event.
        /// Skips duplicates (by TrackId and by case-insensitive name). Does not save.
        /// </summary>
        private async Task AttachTracksAsync(Guid eventId, List<Guid> trackIds, HashSet<string> existingNames, HashSet<Guid> existingTrackIds)
        {
            var distinctIds = trackIds.Distinct().Where(id => !existingTrackIds.Contains(id)).ToList();
            if (distinctIds.Count == 0) return;

            var tracks = await _context.Tracks
                .Where(t => distinctIds.Contains(t.TrackId) && t.IsActive)
                .ToListAsync();

            foreach (var track in tracks)
            {
                // Guard against colliding with an existing category name (the per-event
                // unique (CategoryId, CategoryName) intent) and against double-adding.
                if (existingNames.Contains(track.Name.ToLower())) continue;

                _context.Categories.Add(new Category
                {
                    EventId = eventId,
                    CategoryName = track.Name,
                    Description = track.Description,
                    TrackId = track.TrackId
                });
                existingNames.Add(track.Name.ToLower());
                existingTrackIds.Add(track.TrackId);
            }
        }

        // Anonymous / non-Admin callers must not see Draft or Cancelled events.
        // Admins (and other privileged roles via the controller) get everything.
        private IQueryable<Event> VisibleEvents(bool includeNonPublic) =>
            _context.Events.Where(e => includeNonPublic ||
                (e.Status != EventStatus.Draft && e.Status != EventStatus.Cancelled));

        public Task<List<EventResponseDto>> GetAllEventsAsync(bool includeNonPublic) =>
            VisibleEvents(includeNonPublic)
                .OrderByDescending(e => e.CreatedAt)
                .Select(ToDto)
                .AsSplitQuery()
                .ToListAsync();

        public Task<EventResponseDto?> GetEventByIdAsync(Guid id, bool includeNonPublic) =>
            VisibleEvents(includeNonPublic)
                .Where(e => e.EventId == id)
                .Select(ToDto)
                .AsSplitQuery()
                .FirstOrDefaultAsync();

        public async Task<(bool Success, string Message, Guid? Id)> CreateEventAsync(CreateEventRequest request)
        {
            if (!HasValidDateChain(
                    request.RegistrationStartDate,
                    request.RegistrationEndDate,
                    request.StartDate,
                    request.EndDate))
            {
                return (false, "Dates must satisfy RegistrationStartDate < RegistrationEndDate <= StartDate < EndDate.", null);
            }

            // Validate rounds against the in-memory request BEFORE any _context.Add so a
            // validation failure leaves no tracked entities behind in the scoped DbContext.
            if (request.Rounds.Count > 0)
            {
                foreach (var r in request.Rounds)
                {
                    if (r.SubmissionDeadline < request.StartDate || r.SubmissionDeadline > request.EndDate)
                        return (false, $"Round '{r.RoundName}' submission deadline must be within the event date range.", null);

                    if (r.RoundOrder < 1)
                        return (false, $"Round '{r.RoundName}' order must be a positive whole number.", null);

                    if (r.MaxTeamsAdvancing < 0)
                        return (false, $"Round '{r.RoundName}' MaxTeamsAdvancing cannot be negative.", null);
                }

                var orders = request.Rounds.Select(r => r.RoundOrder).ToList();
                if (orders.Distinct().Count() != orders.Count)
                    return (false, "Round order values must be unique within the event.", null);
            }

            foreach (var p in request.Prizes)
            {
                if (string.IsNullOrWhiteSpace(p.Title))
                    return (false, "Every prize needs a title.", null);
            }

            var newEvent = new Event
            {
                EventName = request.EventName,
                Description = request.Description,
                RegistrationStartDate = request.RegistrationStartDate,
                RegistrationEndDate = request.RegistrationEndDate,
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                Status = EventStatus.Draft,
                PosterUrl = request.PosterUrl,
                WinnerImageUrl = request.WinnerImageUrl
            };

            await _eventRepository.AddAsync(newEvent);

            // Attach selected catalog tracks as event categories in the same unit of work.
            if (request.TrackIds.Count > 0)
                await AttachTracksAsync(newEvent.EventId, request.TrackIds, new(), new());

            // Stage rounds on the same scoped DbContext so the single SaveChangesAsync
            // below commits the event, its categories, and its rounds atomically.
            foreach (var r in request.Rounds)
            {
                var newRound = new Round
                {
                    EventId = newEvent.EventId,
                    RoundName = r.RoundName,
                    SubmissionDeadline = r.SubmissionDeadline,
                    RoundOrder = r.RoundOrder,
                    MaxTeamsAdvancing = r.MaxTeamsAdvancing,
                    PassThreshold = r.PassThreshold,
                    IsCalibration = r.IsCalibration,
                    PromptDocumentId = r.PromptDocumentId
                };
                _context.Rounds.Add(newRound);

                foreach (var c in r.Criteria)
                {
                    _context.Criteria.Add(new Criteria
                    {
                        RoundId = newRound.RoundId,
                        CriteriaName = c.CriteriaName,
                        Weight = c.Weight,
                        MaxScore = c.MaxScore
                    });
                }
            }

            // Stage prizes the same way. Track stays null: prizes created here apply
            // event-wide across every track, per product requirement.
            foreach (var p in request.Prizes)
            {
                _context.Prizes.Add(new Prize
                {
                    EventId = newEvent.EventId,
                    Title = p.Title,
                    Amount = p.Amount,
                    Track = null,
                    Description = p.Description,
                    Rank = p.Rank
                });
            }

            await _eventRepository.SaveChangesAsync();
            return (true, "Created successfully.", newEvent.EventId);
        }

        public Task<ServiceResult> UpdateEventAsync(Guid? actorUserId, Guid id, UpdateEventRequest request) =>
            ChangeEventAsync(
                id, eventItem => TryUpdateEventAsync(eventItem, request),
                actorUserId, "update_event", $"Updated event {request.EventName}.");

        private async Task<ServiceResult> TryUpdateEventAsync(Event eventItem, UpdateEventRequest request)
        {
            var id = eventItem.EventId;
            var datesChange =
                request.RegistrationStartDate != eventItem.RegistrationStartDate ||
                request.RegistrationEndDate != eventItem.RegistrationEndDate ||
                request.StartDate != eventItem.StartDate ||
                request.EndDate != eventItem.EndDate;

            // Its text and pictures stay open, for example to add a photo of the winners.
            if (datesChange || request.TrackIds.Count > 0)
            {
                var over = EventRules.RefuseIfOver(eventItem.Status);
                if (over != null) return over;
            }

            if (!HasValidDateChain(
                    request.RegistrationStartDate,
                    request.RegistrationEndDate,
                    request.StartDate,
                    request.EndDate))
            {
                return ServiceResult.BadRequest("Dates must satisfy RegistrationStartDate < RegistrationEndDate <= StartDate < EndDate.");
            }

            // Its registration deadline cannot be after the start, so a later start would let it open again.
            if (eventItem.Status == EventStatus.Ongoing && request.StartDate != eventItem.StartDate)
                return ServiceResult.BadRequest("The start time cannot be changed while the event is running.");

            var hasSubmissions = await _eventRepository.HasSubmissionsAsync(id);
            if (hasSubmissions && request.StartDate != eventItem.StartDate)
                return ServiceResult.BadRequest("The start time cannot be changed after a submission has been made. Only the end time can be updated.");

            var hasRegisteredTeams = await _context.Teams.AnyAsync(t => t.Category.EventId == id);
            if (hasRegisteredTeams &&
                request.RegistrationEndDate != eventItem.RegistrationEndDate &&
                request.RegistrationEndDate < DateTime.UtcNow)
            {
                return ServiceResult.BadRequest("RegistrationEndDate cannot be moved into the past after teams have registered.");
            }

            // Once the event has actually started, the registration window is frozen — admins
            // cannot extend (or shorten) it. Lets ongoing events stay predictable for teams.
            if (request.RegistrationEndDate != eventItem.RegistrationEndDate &&
                (eventItem.Status == EventStatus.Ongoing || eventItem.StartDate <= DateTime.UtcNow))
            {
                return ServiceResult.BadRequest("RegistrationEndDate cannot be changed after the event has started.");
            }

            if (eventItem.Rounds.Any(r => r.SubmissionDeadline < request.StartDate || r.SubmissionDeadline > request.EndDate))
                return ServiceResult.BadRequest("All round deadlines must remain within the event date range.");

            eventItem.EventName = request.EventName;
            eventItem.Description = request.Description;
            eventItem.RegistrationStartDate = request.RegistrationStartDate;
            eventItem.RegistrationEndDate = request.RegistrationEndDate;
            eventItem.StartDate = request.StartDate;
            eventItem.EndDate = request.EndDate;
            eventItem.PosterUrl = request.PosterUrl;
            eventItem.WinnerImageUrl = request.WinnerImageUrl;

            // Additively attach any newly-selected tracks (never removes categories).
            if (request.TrackIds.Count > 0)
            {
                var existingNames = eventItem.Categories
                    .Select(c => c.CategoryName.ToLower()).ToHashSet();
                var existingTrackIds = eventItem.Categories
                    .Where(c => c.TrackId.HasValue).Select(c => c.TrackId!.Value).ToHashSet();
                await AttachTracksAsync(id, request.TrackIds, existingNames, existingTrackIds);
            }

            // GetEventDetailAsync returns a tracked entity. Calling Update here would
            // mark the entire loaded Event -> Categories/Rounds graph as
            // modified, which can make populated events fail while empty events work.
            // Changing the scalar properties above is enough for EF change tracking.
            await _eventRepository.SaveChangesAsync();
            return ServiceResult.OkMessage("Updated successfully.");
        }

        public async Task<(bool Success, string Message)> DeleteEventAsync(Guid id)
        {
            var eventItem = await _eventRepository.GetEventDetailAsync(id);
            if (eventItem == null) return (false, "Event not found.");

            await _eventRepository.HardDeleteAsync(id);
            return (true, "Deleted successfully.");
        }

        /// <summary>
        /// Criteria can no longer be edited once the event starts, and a round without them
        /// cannot be closed, so a missing rubric has to be caught before then.
        /// </summary>
        private async Task<string?> RefuseIfRoundsCannotBeScoredAsync(Guid eventId)
        {
            var rounds = await _context.Rounds.AsNoTracking()
                .Include(r => r.CriteriaList)
                .Where(r => r.EventId == eventId && !r.IsCalibration)
                .OrderBy(r => r.RoundOrder)
                .ToListAsync();
            if (rounds.Count == 0)
                return "The event needs at least one round that is not a practice round.";

            var missing = rounds.Where(r => !ScoreRules.CanGivePoints(r.CriteriaList)).Select(r => r.RoundName).ToList();

            return missing.Count == 0
                ? null
                : $"Every round needs scoring criteria that give points. Missing: {string.Join(", ", missing)}.";
        }

        /// <summary>
        /// Loads the event while nobody else can change it, its rounds, or anything its
        /// results depend on. Two admins pressing different buttons take turns this way. The
        /// audit entry is saved in the same transaction, so no change is ever missing from it.
        /// </summary>
        private Task<ServiceResult> ChangeEventAsync(
            Guid id, Func<Event, Task<ServiceResult>> change, Guid? actorUserId, string action, string description) =>
            LockedTransaction.RunAsync(_context, _logger, EventLock.ToChangeEvent(id), async () =>
            {
                var eventItem = await _eventRepository.GetEventDetailAsync(id);
                if (eventItem == null)
                    return ServiceResult.NotFound("Event not found.");

                var result = await change(eventItem);
                if (result.Outcome == ServiceOutcome.Ok)
                    await _auditLogService.LogAsync(actorUserId, action, "Event", id.ToString(), description);
                return result;
            });

        private async Task<ServiceResult> MoveToAsync(Event eventItem, EventStatus status, string message)
        {
            eventItem.Status = status;
            await _context.SaveChangesAsync();
            return ServiceResult.OkMessage(message);
        }

        public Task<ServiceResult> PublishEventAsync(Guid? actorUserId, Guid id) => ChangeEventAsync(id, async eventItem =>
        {
            if (eventItem.Status != EventStatus.Draft)
                return ServiceResult.BadRequest("Only Draft events can be published.");

            if (eventItem.Categories.Count == 0)
                return ServiceResult.BadRequest("Cannot publish an event without at least one category.");

            if (eventItem.Rounds.Count == 0)
                return ServiceResult.BadRequest("Cannot publish an event without at least one round.");

            var refusal = await RefuseIfRoundsCannotBeScoredAsync(id);
            if (refusal != null) return ServiceResult.BadRequest(refusal);

            return await MoveToAsync(eventItem, EventStatus.Published, "Event published successfully.");
        }, actorUserId, "publish_event", $"Published event {id}.");

        public Task<ServiceResult> StartEventAsync(Guid? actorUserId, Guid id) => ChangeEventAsync(id, async eventItem =>
        {
            if (eventItem.Status != EventStatus.Published)
                return ServiceResult.BadRequest("Only Published events can be started.");

            if (DateTime.UtcNow < eventItem.StartDate)
                return ServiceResult.BadRequest("Event cannot be started before its StartDate.");

            var refusal = await RefuseIfRoundsCannotBeScoredAsync(id);
            if (refusal != null) return ServiceResult.BadRequest(refusal);

            return await MoveToAsync(eventItem, EventStatus.Ongoing, "Event started successfully.");
        }, actorUserId, "start_event", $"Started event {id}.");

        /// <summary>
        /// An event with teams left ends when its final round is closed, because only that
        /// ranks them and awards the prizes. This is for an event where nobody is left, for
        /// example when every team was eliminated before the final.
        /// </summary>
        public Task<ServiceResult> CompleteEventAsync(Guid? actorUserId, Guid id) => ChangeEventAsync(id, async eventItem =>
        {
            if (eventItem.Status != EventStatus.Ongoing)
                return ServiceResult.BadRequest("Only Ongoing events can be completed.");

            var competing = await _context.Teams.CountAsync(t =>
                t.Category.EventId == id && EventRules.Competing.Contains(t.Status));
            if (competing > 0)
                return ServiceResult.Conflict(
                    "ResultsNotReady",
                    $"{competing} team(s) are still competing. Close the final round to rank them and end the event, or cancel the event.");

            return await MoveToAsync(eventItem, EventStatus.Completed, "Event completed successfully.");
        }, actorUserId, "complete_event", $"Completed event {id}.");

        public Task<ServiceResult> CancelEventAsync(Guid? actorUserId, Guid id, string? reason) => ChangeEventAsync(id, async eventItem =>
        {
            if (eventItem.Status == EventStatus.Completed)
                return ServiceResult.BadRequest("Completed events cannot be cancelled.");

            if (eventItem.Status == EventStatus.Cancelled)
                return ServiceResult.BadRequest("Event is already cancelled.");

            return await MoveToAsync(eventItem, EventStatus.Cancelled, "Event cancelled successfully.");
        }, actorUserId, "cancel_event", $"Cancelled event {id}. Reason: {reason ?? "No reason provided"}.");

        public async Task<(bool Success, string Message)> RegisterForEventAsync(Guid eventId, Guid userId, string role)
        {
            var eventItem = await _context.Events
                .Include(e => e.RegisteredMentors)
                .Include(e => e.RegisteredJudges)
                .FirstOrDefaultAsync(e => e.EventId == eventId);

            if (eventItem == null) return (false, "Event not found.");

            var user = await _context.Users.FindAsync(userId);
            if (user == null) return (false, "User not found.");

            if (role == "Mentor")
            {
                if (eventItem.RegisteredMentors.Any(u => u.Id == userId))
                    return (false, "You have already registered as a Mentor for this event.");
                eventItem.RegisteredMentors.Add(user);
            }
            else if (role == "Judge")
            {
                if (eventItem.RegisteredJudges.Any(u => u.Id == userId))
                    return (false, "You have already registered as a Judge for this event.");
                eventItem.RegisteredJudges.Add(user);
            }
            else
            {
                return (false, "Invalid role for event registration.");
            }

            await _context.SaveChangesAsync();
            return (true, "Registered successfully.");
        }

        public async Task<List<Guid>> GetMyRegisteredEventIdsAsync(Guid userId)
        {
            var mentorEvents = await _context.Events
                .Where(e => e.RegisteredMentors.Any(u => u.Id == userId))
                .Select(e => e.EventId)
                .ToListAsync();

            var judgeEvents = await _context.Events
                .Where(e => e.RegisteredJudges.Any(u => u.Id == userId))
                .Select(e => e.EventId)
                .ToListAsync();

            return mentorEvents.Union(judgeEvents).Distinct().ToList();
        }

        /// <summary>
        /// The database does the counting. Every visitor opens this list, and loading all
        /// teams and submissions of all events to count them made it slower with each event.
        /// </summary>
        private static readonly Expression<Func<Event, EventResponseDto>> ToDto = e => new EventResponseDto
        {
            EventId = e.EventId,
            EventName = e.EventName,
            Description = e.Description,
            RegistrationStartDate = e.RegistrationStartDate,
            RegistrationEndDate = e.RegistrationEndDate,
            StartDate = e.StartDate,
            EndDate = e.EndDate,
            Status = e.Status.ToString(),
            PosterUrl = e.PosterUrl,
            WinnerImageUrl = e.WinnerImageUrl,
            HasSubmissions = e.Rounds.Any(r => r.Submissions.Any()),
            Categories = e.Categories.Select(c => new CategoryDto
            {
                CategoryId = c.CategoryId,
                CategoryName = c.CategoryName,
                Description = c.Description,
                TeamCount = c.Teams.Count
            }).ToList(),
            Rounds = e.Rounds
                .OrderBy(r => r.RoundOrder)
                .Select(r => new RoundDto
                {
                    RoundId = r.RoundId,
                    RoundName = r.RoundName,
                    RoundOrder = r.RoundOrder,
                    MaxTeamsAdvancing = r.MaxTeamsAdvancing,
                    SubmissionDeadline = r.SubmissionDeadline,
                    HasSubmissions = r.Submissions.Any(),
                    PassThreshold = r.PassThreshold,
                    IsCalibration = r.IsCalibration,
                    IsCompleted = r.IsCompleted,
                    PromptDocumentId = r.PromptDocumentId,
                    PromptFileName = r.PromptDocument == null ? null : r.PromptDocument.FileName
                }).ToList()
        };
    }
}
