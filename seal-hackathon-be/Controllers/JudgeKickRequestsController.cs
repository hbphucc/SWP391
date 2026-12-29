using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;
using System.Security.Claims;

namespace SEAL.NET.Controllers
{
    [Route("api/judge/kick-requests")]
    [ApiController]
    [Authorize(Roles = "Admin,Judge")]
    public class JudgeKickRequestsController : ControllerBase
    {
        private readonly IKickRequestService _kickRequests;

        public JudgeKickRequestsController(IKickRequestService kickRequests)
        {
            _kickRequests = kickRequests;
        }

        private Guid GetCurrentUserId()
        {
            var raw = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return Guid.TryParse(raw, out var id) ? id : Guid.Empty;
        }

        [HttpGet]
        public async Task<IActionResult> GetPendingKickRequests()
            => this.ToActionResult(await _kickRequests.GetPendingKickRequestsForJudgeAsync(GetCurrentUserId()));

        [HttpPost("{kickRequestId}/approve")]
        public async Task<IActionResult> ApproveKickRequest(Guid kickRequestId)
            => this.ToActionResult(await _kickRequests.ApproveKickRequestAsync(GetCurrentUserId(), kickRequestId));

        [HttpPost("{kickRequestId}/reject")]
        public async Task<IActionResult> RejectKickRequest(Guid kickRequestId)
            => this.ToActionResult(await _kickRequests.RejectKickRequestAsync(GetCurrentUserId(), kickRequestId));
    }
}
