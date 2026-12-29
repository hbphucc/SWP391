using SEAL.NET.DTOs.Team;
using SEAL.NET.Services.Common;

namespace SEAL.NET.Services.Interfaces
{
    public interface ITeamJoiningService
    {
        Task<ServiceResult> InviteMemberAsync(Guid currentUserId, CreateInvitationRequest request);
        Task<ServiceResult> RequestToJoinTeamAsync(Guid currentUserId, Guid teamId);
        Task<ServiceResult> AddMemberAsync(Guid currentUserId, Guid teamId, AddTeamMemberRequest request);
    }
}
