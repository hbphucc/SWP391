using SEAL.NET.DTOs.Auth;
using SEAL.NET.Services.Common;

namespace SEAL.NET.Services.Interfaces
{
    /// <summary>Resets a forgotten password with a code sent by email.</summary>
    public interface IPasswordResetService
    {
        Task<ServiceResult> SendCodeAsync(ForgotPasswordRequest request);
        Task<ServiceResult> ResetAsync(ResetPasswordRequest request);
    }
}
