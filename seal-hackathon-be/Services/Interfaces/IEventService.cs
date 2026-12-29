using SEAL.NET.DTOs.Event;
using SEAL.NET.Services.Common;

namespace SEAL.NET.Services.Interfaces
{
    public interface IEventService
    {
        Task<List<EventResponseDto>> GetAllEventsAsync(bool includeNonPublic);
        Task<EventResponseDto?> GetEventByIdAsync(Guid id, bool includeNonPublic);
        Task<(bool Success, string Message, Guid? Id)> CreateEventAsync(CreateEventRequest request);
        Task<ServiceResult> UpdateEventAsync(Guid id, UpdateEventRequest request);
        Task<(bool Success, string Message)> DeleteEventAsync(Guid id);
        Task<ServiceResult> PublishEventAsync(Guid id);
        Task<ServiceResult> StartEventAsync(Guid id);
        Task<ServiceResult> CompleteEventAsync(Guid id);
        Task<ServiceResult> CancelEventAsync(Guid id);
        Task<(bool Success, string Message)> RegisterForEventAsync(Guid eventId, Guid userId, string role);
        Task<List<Guid>> GetMyRegisteredEventIdsAsync(Guid userId);
    }
}
