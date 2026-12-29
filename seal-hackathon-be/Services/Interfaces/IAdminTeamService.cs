using SEAL.NET.DTOs.Team;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;

namespace SEAL.NET.Services.Interfaces
{
    /// <summary>Admin team lifecycle (list / approve / reject / eliminate).</summary>
    public interface IAdminTeamService
    {
        /// <summary>All teams, or those of one event or in one state.</summary>
        Task<ServiceResult> GetTeamsAsync(Guid? eventId, TeamStatus? status);
        Task<ServiceResult> ApproveTeamAsync(Guid? actorUserId, Guid teamId);
        Task<ServiceResult> RejectTeamAsync(Guid? actorUserId, Guid teamId);
        Task<ServiceResult> EliminateTeamAsync(Guid? actorUserId, Guid teamId, EliminateTeamRequest request);
    }
}
