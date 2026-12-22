using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SEAL.NET.DTOs.Audit;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Controllers
{
    [Route("api/admin/audit-logs")]
    [ApiController]
    [Authorize(Roles = "Admin")]
    public class AdminAuditLogsController : ControllerBase
    {
        private readonly IAuditLogQueryService _auditLogQueryService;

        public AdminAuditLogsController(IAuditLogQueryService auditLogQueryService)
        {
            _auditLogQueryService = auditLogQueryService;
        }

        [HttpGet]
        public async Task<IActionResult> GetAuditLogs([FromQuery] AuditLogQuery query)
            => this.ToActionResult(await _auditLogQueryService.GetAuditLogsAsync(query));

        [HttpGet("filters")]
        public async Task<IActionResult> GetFilterOptions()
            => this.ToActionResult(await _auditLogQueryService.GetFilterOptionsAsync());
    }
}
