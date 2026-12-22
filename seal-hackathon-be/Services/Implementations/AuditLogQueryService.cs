using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Audit;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    public class AuditLogQueryService : IAuditLogQueryService
    {
        private readonly ApplicationDbContext _context;

        public AuditLogQueryService(ApplicationDbContext context)
        {
            _context = context;
        }

        public async Task<ServiceResult> GetAuditLogsAsync(AuditLogQuery query)
        {
            var logs = _context.AuditLogs.AsNoTracking();

            if (!string.IsNullOrWhiteSpace(query.Action))
                logs = logs.Where(log => log.Action == query.Action);

            if (!string.IsNullOrWhiteSpace(query.EntityType))
                logs = logs.Where(log => log.EntityType == query.EntityType);

            if (query.From != null)
            {
                // A value sent without an offset has no kind, which PostgreSQL refuses.
                var from = DateTime.SpecifyKind(query.From.Value, DateTimeKind.Utc);
                logs = logs.Where(log => log.CreatedAt >= from);
            }

            if (!string.IsNullOrWhiteSpace(query.Search))
            {
                var term = query.Search.Trim().ToLower();
                logs = logs.Where(log =>
                    log.Action.ToLower().Contains(term) ||
                    (log.EntityType != null && log.EntityType.ToLower().Contains(term)) ||
                    (log.Description != null && log.Description.ToLower().Contains(term)) ||
                    (log.ActorUser != null &&
                        (log.ActorUser.FullName.ToLower().Contains(term) ||
                         (log.ActorUser.Email != null && log.ActorUser.Email.ToLower().Contains(term)))));
            }

            var page = await logs
                .OrderByDescending(log => log.CreatedAt).ThenBy(log => log.Id)
                .Select(log => new
                {
                    log.Id,
                    log.ActorUserId,
                    actorName = log.ActorUser == null ? null : log.ActorUser.FullName,
                    actorEmail = log.ActorUser == null ? null : log.ActorUser.Email,
                    log.Action,
                    log.EntityType,
                    log.EntityId,
                    log.Description,
                    log.CreatedAt
                })
                .ToPageAsync(query);

            return ServiceResult.Ok(page);
        }

        /// <summary>Every action and target type on record, for the filter lists.</summary>
        public async Task<ServiceResult> GetFilterOptionsAsync()
        {
            var actions = await _context.AuditLogs
                .Select(log => log.Action).Distinct().OrderBy(action => action).ToListAsync();
            var entityTypes = await _context.AuditLogs
                .Where(log => log.EntityType != null)
                .Select(log => log.EntityType!).Distinct().OrderBy(type => type).ToListAsync();

            return ServiceResult.Ok(new { actions, entityTypes });
        }
    }
}
