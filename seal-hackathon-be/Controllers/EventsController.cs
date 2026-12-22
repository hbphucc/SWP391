using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SEAL.NET.DTOs.Event;
using SEAL.NET.Services.Interfaces;
using System.Security.Claims;
using SEAL.NET.Services.Common;

namespace SEAL.NET.Controllers
{
    [ApiController]                   
    [Route("api/[controller]")]       
    public class EventsController : ControllerBase
    {
        private readonly IEventService _eventService;
        private readonly IAuditLogService _auditLogService;

        public EventsController(IEventService eventService, IAuditLogService auditLogService)
        {
            _eventService = eventService;
            _auditLogService = auditLogService;
        }

        private Guid? GetActorUserId()
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return Guid.TryParse(userId, out var parsed) ? parsed : null;
        }

        [HttpGet]
        public async Task<IActionResult> GetAllEvents()
        {
            // Anonymous and non-Admin callers see only Published/Ongoing/Completed events.
            // Admin and staff roles see everything including Draft/Cancelled.
            var includeNonPublic = User.IsInRole("Admin") || User.IsInRole("Judge") || User.IsInRole("Mentor");
            var result = await _eventService.GetAllEventsAsync(includeNonPublic);
            return Ok(result);
        }

        [HttpGet("{id:guid}")]
        public async Task<IActionResult> GetEventById(Guid id)
        {
            var includeNonPublic = User.IsInRole("Admin") || User.IsInRole("Judge") || User.IsInRole("Mentor");
            var result = await _eventService.GetEventByIdAsync(id, includeNonPublic);
            if (result == null) return this.ToActionResult(ServiceResult.NotFound("Event not found."));
            return Ok(result);
        }

        [HttpPost("{id:guid}/register")]
        [Authorize(Roles = "Mentor,Judge")]
        public async Task<IActionResult> RegisterForEvent(Guid id, [FromQuery] string role)
        {
            var actorId = GetActorUserId();
            if (actorId == null) return Unauthorized();

            // Validate that the user actually has the role they are requesting
            if (role != "Mentor" && role != "Judge")
                return this.ToActionResult(ServiceResult.BadRequest("Invalid role."));
            if (!User.IsInRole(role))
                return Forbid();

            var result = await _eventService.RegisterForEventAsync(id, actorId.Value, role);
            if (!result.Success) return this.ToActionResult(ServiceResult.BadRequest(result.Message));

            await _auditLogService.LogAsync(
                actorId,
                $"register_{role.ToLower()}",
                "Event",
                id.ToString(),
                $"Registered as {role} for event {id}.");
            return Ok(new { message = result.Message });
        }

        [HttpGet("my-registrations")]
        [Authorize(Roles = "Mentor,Judge")]
        public async Task<IActionResult> GetMyRegistrations()
        {
            var actorId = GetActorUserId();
            if (actorId == null) return Unauthorized();

            var result = await _eventService.GetMyRegisteredEventIdsAsync(actorId.Value);
            return Ok(result);
        }

        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> CreateEvent([FromBody] CreateEventRequest request)
        {
            var result = await _eventService.CreateEventAsync(request);
            if (!result.Success) return this.ToActionResult(ServiceResult.BadRequest(result.Message));
            await _auditLogService.LogAsync(
                GetActorUserId(),
                "create_event",
                "Event",
                result.Id?.ToString(),
                $"Created event {request.EventName} with {request.Rounds.Count} round(s), {request.TrackIds.Count} track(s), and {request.Prizes.Count} prize(s).");
            return CreatedAtAction(nameof(GetEventById), new { id = result.Id }, new { id = result.Id });
        }

        [HttpPut("{id:guid}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> UpdateEvent(Guid id, [FromBody] UpdateEventRequest request)
        {
            var result = await _eventService.UpdateEventAsync(id, request);
            if (!result.Success) return this.ToActionResult(ServiceResult.BadRequest(result.Message));
            await _auditLogService.LogAsync(
                GetActorUserId(),
                "update_event",
                "Event",
                id.ToString(),
                $"Updated event {request.EventName}.");
            return Ok(new { message = result.Message });
        }

        [HttpDelete("{id:guid}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> DeleteEvent(Guid id)
        {
            var result = await _eventService.DeleteEventAsync(id);
            if (!result.Success) return this.ToActionResult(ServiceResult.BadRequest(result.Message));
            await _auditLogService.LogAsync(
                GetActorUserId(),
                "delete_event",
                "Event",
                id.ToString(),
                $"Deleted event {id}.");
            return Ok(new { message = result.Message });
        }

        [HttpPost("{id:guid}/publish")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> PublishEvent(Guid id)
        {
            var actorId = GetActorUserId();
            var result = await _eventService.PublishEventAsync(id, actorId ?? Guid.Empty);
            if (!result.Success) return this.ToActionResult(ServiceResult.BadRequest(result.Message));

            await _auditLogService.LogAsync(
                actorId,
                "publish_event",
                "Event",
                id.ToString(),
                $"Published event {id}.");
            return Ok(new { message = result.Message });
        }

        [HttpPost("{id:guid}/start")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> StartEvent(Guid id)
        {
            var actorId = GetActorUserId();
            var result = await _eventService.StartEventAsync(id, actorId ?? Guid.Empty);
            if (!result.Success) return this.ToActionResult(ServiceResult.BadRequest(result.Message));

            await _auditLogService.LogAsync(
                actorId,
                "start_event",
                "Event",
                id.ToString(),
                $"Started event {id}.");
            return Ok(new { message = result.Message });
        }

        [HttpPost("{id:guid}/complete")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> CompleteEvent(Guid id)
        {
            var actorId = GetActorUserId();
            var result = await _eventService.CompleteEventAsync(id, actorId ?? Guid.Empty);
            if (!result.Success) return this.ToActionResult(ServiceResult.BadRequest(result.Message));

            await _auditLogService.LogAsync(
                actorId,
                "complete_event",
                "Event",
                id.ToString(),
                $"Completed event {id}.");
            return Ok(new { message = result.Message });
        }

        [HttpPost("{id:guid}/cancel")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> CancelEvent(Guid id, [FromBody] CancelEventRequest? request)
        {
            var actorId = GetActorUserId();
            var result = await _eventService.CancelEventAsync(id, actorId ?? Guid.Empty, request?.Reason);
            if (!result.Success) return this.ToActionResult(ServiceResult.BadRequest(result.Message));

            await _auditLogService.LogAsync(
                actorId,
                "cancel_event",
                "Event",
                id.ToString(),
                $"Cancelled event {id}. Reason: {request?.Reason ?? "No reason provided"}.");
            return Ok(new { message = result.Message });
        }
    }

    public class CancelEventRequest
    {
        public string? Reason { get; set; }
    }
}
