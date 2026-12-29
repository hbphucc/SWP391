using SEAL.NET.DTOs.Team;
using SEAL.NET.Services.Common;

namespace SEAL.NET.Services.Interfaces
{
    public interface IKickRequestService
    {
        Task<ServiceResult> CreateKickRequestAsync(Guid currentUserId, Guid teamId, Guid userId, CreateKickRequestRequest request);
        Task<ServiceResult> GetPendingKickRequestsForJudgeAsync(Guid judgeUserId);
        Task<ServiceResult> ApproveKickRequestAsync(Guid judgeUserId, Guid kickRequestId);
        Task<ServiceResult> RejectKickRequestAsync(Guid judgeUserId, Guid kickRequestId);
    }
}
