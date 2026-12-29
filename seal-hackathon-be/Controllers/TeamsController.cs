using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SEAL.NET.DTOs.Team;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;
using System.Security.Claims;

namespace SEAL.NET.Controllers
{
    [Route("api/teams")]
    [ApiController]
    [Authorize]
    public class TeamsController : ControllerBase
    {
        private readonly ITeamService _teamService;
        private readonly ITeamQueryService _teamQueries;
        private readonly ITeamJoiningService _teamJoining;
        private readonly IKickRequestService _kickRequests;

        public TeamsController(
            ITeamService teamService,
            ITeamQueryService teamQueries,
            ITeamJoiningService teamJoining,
            IKickRequestService kickRequests)
        {
            _teamService = teamService;
            _teamQueries = teamQueries;
            _teamJoining = teamJoining;
            _kickRequests = kickRequests;
        }

        private Guid GetCurrentUserId()
        {
            var raw = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return Guid.TryParse(raw, out var id) ? id : Guid.Empty;
        }

        private bool IsPrivileged() =>
            User.IsInRole("Admin") || User.IsInRole("Judge") || User.IsInRole("Mentor");

        [HttpPost]
        [Authorize(Roles = "Member,TeamLeader")]
        public async Task<IActionResult> CreateTeam([FromBody] CreateTeamRequest request)
            => this.ToActionResult(await _teamService.CreateTeamAsync(GetCurrentUserId(), request));

        /// <summary>One team per event. Everything else about a team names it by id.</summary>
        [HttpGet("mine")]
        public async Task<IActionResult> GetMyTeams()
            => this.ToActionResult(await _teamQueries.GetMyTeamsAsync(GetCurrentUserId()));

        [HttpGet("mentoring")]
        [Authorize(Roles = "Mentor")]
        public async Task<IActionResult> GetMentoringTeams()
            => this.ToActionResult(await _teamQueries.GetMentoringTeamsAsync(GetCurrentUserId()));

        [HttpGet("judging")]
        [Authorize(Roles = "Judge")]
        public async Task<IActionResult> GetJudgingTeams()
            => this.ToActionResult(await _teamQueries.GetJudgingTeamsAsync(GetCurrentUserId()));

        [HttpPost("{teamId:guid}/invitations")]
        [Authorize(Roles = "Member,TeamLeader")]
        public async Task<IActionResult> InviteMember(Guid teamId, [FromBody] AddTeamMemberByStudentCodeRequest request)
            => this.ToActionResult(await _teamJoining.InviteMemberAsync(
                GetCurrentUserId(),
                new CreateInvitationRequest { TeamId = teamId, StudentCodeOrEmail = request.StudentCodeOrEmail }));

        [HttpPost("{teamId:guid}/members/{userId:guid}/kick-request")]
        [Authorize(Roles = "Member,TeamLeader")]
        public async Task<IActionResult> CreateKickRequest(Guid teamId, Guid userId, [FromBody] CreateKickRequestRequest request)
            => this.ToActionResult(await _kickRequests.CreateKickRequestAsync(GetCurrentUserId(), teamId, userId, request));

        [HttpPost("{teamId:guid}/leave")]
        [Authorize(Roles = "Member,TeamLeader")]
        public async Task<IActionResult> LeaveTeam(Guid teamId)
            => this.ToActionResult(await _teamService.LeaveTeamAsync(GetCurrentUserId(), teamId));

        [HttpPut("{teamId:guid}")]
        [Authorize(Roles = "Member,TeamLeader")]
        public async Task<IActionResult> UpdateTeam(Guid teamId, [FromBody] UpdateTeamRequest request)
            => this.ToActionResult(await _teamService.UpdateTeamAsync(GetCurrentUserId(), teamId, request));

        [HttpPut("{teamId:guid}/transfer-leader")]
        [Authorize(Roles = "Member,TeamLeader")]
        public async Task<IActionResult> TransferLeader(Guid teamId, [FromBody] TransferLeaderRequest request)
            => this.ToActionResult(await _teamService.TransferLeaderAsync(GetCurrentUserId(), teamId, request));

        [HttpPost("{teamId}/members")]
        [Authorize(Roles = "Member,TeamLeader")]
        public async Task<IActionResult> AddMember(Guid teamId, [FromBody] AddTeamMemberRequest request)
            => this.ToActionResult(await _teamJoining.AddMemberAsync(GetCurrentUserId(), teamId, request));

        [HttpDelete("{teamId}/members/{userId}")]
        [Authorize(Roles = "Member,TeamLeader")]
        public async Task<IActionResult> RemoveMember(Guid teamId, Guid userId)
            => this.ToActionResult(await _teamService.RemoveMemberAsync(GetCurrentUserId(), teamId, userId));

        // The mentor roster used to live here to feed a team leader's mentor picker,
        // open to any signed-in user. Allocation is an organiser's job now, and the
        // admin screen reads /api/admin/events/{id}/registered-mentors instead, so
        // this only stood to hand every student a list of mentor email addresses.

        [HttpGet("{id}")]
        public async Task<IActionResult> GetTeamById(Guid id)
            => this.ToActionResult(await _teamQueries.GetTeamByIdAsync(GetCurrentUserId(), id, IsPrivileged()));

        // The team-picks-its-own-mentor endpoints lived here. Allocation moved to
        // POST /api/admin/mentors/assignments/round and .../assignments, which an
        // organiser drives per round.

        [HttpGet("recruiting")]
        [Authorize(Roles = "Member,TeamLeader")]
        public async Task<IActionResult> GetRecruitingTeams()
            => this.ToActionResult(await _teamQueries.GetRecruitingTeamsAsync(GetCurrentUserId()));

        [HttpPost("{teamId}/join-request")]
        [Authorize(Roles = "Member,TeamLeader")]
        public async Task<IActionResult> RequestToJoinTeam(Guid teamId)
            => this.ToActionResult(await _teamJoining.RequestToJoinTeamAsync(GetCurrentUserId(), teamId));

        [HttpGet("members/search")]
        [Authorize(Roles = "Member,TeamLeader")]
        public async Task<IActionResult> SearchMembers([FromQuery] string query, [FromQuery] Guid categoryId)
            => this.ToActionResult(await _teamQueries.SearchMembersAsync(GetCurrentUserId(), query, categoryId));
    }
}
