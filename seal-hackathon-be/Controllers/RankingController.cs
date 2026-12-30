using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Controllers
{
    [Route("api/ranking")]
    [ApiController]
    [Authorize]
    public class RankingController : ControllerBase
    {
        private readonly IRankingService _rankingService;

        public RankingController(IRankingService rankingService)
        {
            _rankingService = rankingService;
        }

        [HttpGet("round/{roundId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetRoundRanking(Guid roundId)
            => Ok(await _rankingService.GetRoundRankingAsync(roundId, User.SeesNonPublicEvents()));

        [HttpGet("category/{categoryId}/round/{roundId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetCategoryRoundRanking(Guid categoryId, Guid roundId)
            => Ok(await _rankingService.GetCategoryRoundRankingAsync(categoryId, roundId, User.SeesNonPublicEvents()));

        [HttpGet("event/{eventId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetEventOverallRanking(Guid eventId)
            => Ok(await _rankingService.GetEventOverallRankingAsync(eventId, User.SeesNonPublicEvents()));

        [HttpGet("event/{eventId}/report")]
        [AllowAnonymous]
        public async Task<IActionResult> GetEventReport(Guid eventId)
            => Ok(await _rankingService.GetEventReportAsync(eventId, User.SeesNonPublicEvents()));

        [HttpGet("category/{categoryId}/event/{eventId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetCategoryEventOverallRanking(Guid categoryId, Guid eventId)
            => Ok(await _rankingService.GetCategoryEventOverallRankingAsync(categoryId, eventId, User.SeesNonPublicEvents()));
    }
}
