using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Prize;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    public class PrizeService : IPrizeService
    {
        private readonly ApplicationDbContext _context;

        public PrizeService(ApplicationDbContext context)
        {
            _context = context;
        }

        private IQueryable<Prize> VisiblePrizes(bool includeNonPublic) =>
            _context.Prizes.AsNoTracking()
                .Where(p => _context.Events.VisibleTo(includeNonPublic).Any(e => e.EventId == p.EventId));

        public async Task<ServiceResult> GetPrizesAsync(Guid? eventId, bool includeNonPublic)
        {
            var query = VisiblePrizes(includeNonPublic);

            if (eventId.HasValue)
                query = query.Where(p => p.EventId == eventId.Value);

            var prizes = await query
                .OrderBy(p => p.Rank)
                .ThenBy(p => p.Title)
                .Select(p => new PrizeDto
                {
                    PrizeId = p.PrizeId,
                    EventId = p.EventId,
                    EventName = p.Event!.EventName,
                    Title = p.Title,
                    Amount = p.Amount,
                    Track = p.Track,
                    Description = p.Description,
                    Rank = p.Rank
                })
                .ToListAsync();

            return ServiceResult.Ok(prizes);
        }

        public async Task<ServiceResult> GetPrizeByIdAsync(Guid id, bool includeNonPublic)
        {
            var prize = await VisiblePrizes(includeNonPublic)
                .Where(p => p.PrizeId == id)
                .Select(p => new PrizeDto
                {
                    PrizeId = p.PrizeId,
                    EventId = p.EventId,
                    EventName = p.Event!.EventName,
                    Title = p.Title,
                    Amount = p.Amount,
                    Track = p.Track,
                    Description = p.Description,
                    Rank = p.Rank
                })
                .FirstOrDefaultAsync();

            if (prize == null) return ServiceResult.NotFound("Prize not found.");
            return ServiceResult.Ok(prize);
        }

        public async Task<ServiceResult> CreatePrizeAsync(CreatePrizeRequest request)
        {
            var eventItem = await _context.Events.FirstOrDefaultAsync(e => e.EventId == request.EventId);
            if (eventItem == null) return ServiceResult.BadRequest("Event not found.");

            if (IsEventLocked(eventItem))
                return ServiceResult.BadRequest("Cannot modify prizes after the event has started or finished.");

            var prize = new Prize
            {
                EventId = request.EventId,
                Title = request.Title,
                Amount = request.Amount,
                Track = request.Track,
                Description = request.Description,
                Rank = request.Rank
            };

            _context.Prizes.Add(prize);
            await _context.SaveChangesAsync();

            return ServiceResult.Created(
                "GetPrizeById",
                new { id = prize.PrizeId },
                new { id = prize.PrizeId });
        }

        public async Task<ServiceResult> UpdatePrizeAsync(Guid id, UpdatePrizeRequest request)
        {
            var prize = await _context.Prizes.Include(p => p.Event).FirstOrDefaultAsync(p => p.PrizeId == id);
            if (prize == null) return ServiceResult.NotFound("Prize not found.");

            if (IsEventLocked(prize.Event))
                return ServiceResult.BadRequest("Cannot modify prizes after the event has started or finished.");

            prize.Title = request.Title;
            prize.Amount = request.Amount;
            prize.Track = request.Track;
            prize.Description = request.Description;
            prize.Rank = request.Rank;

            await _context.SaveChangesAsync();
            return ServiceResult.OkMessage("Prize updated successfully.");
        }

        public async Task<ServiceResult> DeletePrizeAsync(Guid id)
        {
            var prize = await _context.Prizes.Include(p => p.Event).FirstOrDefaultAsync(p => p.PrizeId == id);
            if (prize == null) return ServiceResult.NotFound("Prize not found.");

            if (IsEventLocked(prize.Event))
                return ServiceResult.BadRequest("Cannot modify prizes after the event has started or finished.");

            _context.Prizes.Remove(prize);
            await _context.SaveChangesAsync();
            return ServiceResult.OkMessage("Prize deleted successfully.");
        }

        private static bool IsEventLocked(Event? eventItem)
        {
            if (eventItem == null) return false;
            return eventItem.Status == EventStatus.Ongoing ||
                   eventItem.Status == EventStatus.Completed ||
                   eventItem.Status == EventStatus.Cancelled ||
                   eventItem.StartDate <= DateTime.UtcNow;
        }
    }
}
