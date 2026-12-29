using SEAL.NET.DTOs.Team;
using SEAL.NET.Services.Common;

namespace SEAL.NET.Services.Interfaces
{
    public interface ITeamService
    {
        Task<ServiceResult> CreateTeamAsync(Guid currentUserId, CreateTeamRequest request);
        Task<ServiceResult> UpdateTeamAsync(Guid currentUserId, Guid teamId, UpdateTeamRequest request);
        Task<ServiceResult> TransferLeaderAsync(Guid currentUserId, Guid teamId, TransferLeaderRequest request);
        Task<ServiceResult> RemoveMemberAsync(Guid currentUserId, Guid teamId, Guid userId);
        Task<ServiceResult> LeaveTeamAsync(Guid currentUserId, Guid teamId);
    }
}
