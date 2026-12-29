using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SEAL.NET.DTOs.Auth;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;
using System.Security.Claims;

namespace SEAL.NET.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AuthController : ControllerBase
    {
        private readonly IAuthService _authService;
        private readonly IPasswordResetService _passwordResetService;

        public AuthController(IAuthService authService, IPasswordResetService passwordResetService)
        {
            _authService = authService;
            _passwordResetService = passwordResetService;
        }

        private string? CurrentUserId() => User.FindFirstValue(ClaimTypes.NameIdentifier);

        [HttpPost("register")]
        [EnableRateLimiting(RateLimitPolicies.Auth)]
        public async Task<IActionResult> Register([FromBody] RegisterRequest model)
            => this.ToActionResult(await _authService.RegisterAsync(model));

        [HttpPost("login")]
        [EnableRateLimiting(RateLimitPolicies.Auth)]
        public async Task<IActionResult> Login([FromBody] LoginRequest model)
            => this.ToActionResult(await _authService.LoginAsync(model));

        [HttpPost("google-login")]
        [EnableRateLimiting(RateLimitPolicies.Auth)]
        public async Task<IActionResult> GoogleLogin([FromBody] GoogleLoginRequest model)
            => this.ToActionResult(await _authService.GoogleLoginAsync(model));

        [HttpPost("logout")]
        public IActionResult Logout()
            => this.ToActionResult(_authService.Logout());

        [HttpGet("me")]
        [Authorize]
        public async Task<IActionResult> Me()
            => this.ToActionResult(await _authService.GetMeAsync(CurrentUserId()));

        [HttpPut("profile")]
        [Authorize]
        public async Task<IActionResult> UpdateProfile([FromBody] UpdateProfileRequest request)
            => this.ToActionResult(await _authService.UpdateProfileAsync(CurrentUserId(), request));

        [HttpPost("avatar")]
        [Authorize]
        [RequestSizeLimit(3 * 1024 * 1024)]
        public async Task<IActionResult> UpdateAvatar(IFormFile file)
        {
            if (file == null || file.Length == 0)
                return this.ToActionResult(ServiceResult.BadRequest("No file uploaded."));

            using var stream = file.OpenReadStream();
            return this.ToActionResult(await _authService.UpdateAvatarAsync(
                CurrentUserId(), file.FileName, file.ContentType, file.Length, stream));
        }

        [HttpGet("notification-preferences")]
        [Authorize]
        public async Task<IActionResult> GetNotificationPreferences()
            => this.ToActionResult(await _authService.GetNotificationPreferencesAsync(CurrentUserId()));

        [HttpPut("notification-preferences")]
        [Authorize]
        public async Task<IActionResult> UpdateNotificationPreferences([FromBody] NotificationPreferencesRequest request)
            => this.ToActionResult(await _authService.UpdateNotificationPreferencesAsync(CurrentUserId(), request));

        [HttpPost("change-password")]
        [Authorize]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request)
            => this.ToActionResult(await _authService.ChangePasswordAsync(CurrentUserId(), request));

        [HttpPost("forgot-password")]
        [EnableRateLimiting(RateLimitPolicies.Auth)]
        public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest model)
            => this.ToActionResult(await _passwordResetService.SendCodeAsync(model));

        [HttpPost("reset-password")]
        [EnableRateLimiting(RateLimitPolicies.Auth)]
        public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest model)
            => this.ToActionResult(await _passwordResetService.ResetAsync(model));

        [HttpPost("request-mentor")]
        [Authorize]
        public async Task<IActionResult> RequestMentor()
            => this.ToActionResult(await _authService.RequestRoleAsync(CurrentUserId(), "Mentor"));

        [HttpPost("request-judge")]
        [Authorize]
        public async Task<IActionResult> RequestJudge()
            => this.ToActionResult(await _authService.RequestRoleAsync(CurrentUserId(), "Judge"));
    }
}
