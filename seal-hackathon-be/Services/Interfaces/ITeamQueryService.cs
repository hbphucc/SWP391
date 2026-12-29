using SEAL.NET.Services.Common;

namespace SEAL.NET.Services.Interfaces
{
    public interface ITeamQueryService
    {
        Task<ServiceResult> GetMyTeamsAsync(Guid currentUserId);
        Task<ServiceResult> GetTeamByIdAsync(Guid currentUserId, Guid teamId, bool isPrivileged);
        Task<ServiceResult> GetMentoringTeamsAsync(Guid currentUserId);
        Task<ServiceResult> GetJudgingTeamsAsync(Guid currentUserId);
        Task<ServiceResult> GetRecruitingTeamsAsync(Guid currentUserId);
        Task<ServiceResult> SearchMembersAsync(Guid currentUserId, string query, Guid categoryId);
    }
}
