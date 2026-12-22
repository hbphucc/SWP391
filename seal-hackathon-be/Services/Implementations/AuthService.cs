using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Auth;
using SEAL.NET.Helpers;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Google.Apis.Auth;

namespace SEAL.NET.Services.Implementations
{
    public class AuthService : IAuthService
    {
        private const string AuthCookieName = "seal_token";
        private const string PasswordResetLoginProvider = "PasswordReset";
        private const string PasswordResetOtpTokenName = "OtpHash";
        private const string PasswordResetOtpExpiryName = "OtpExpiresAt";
        private const long MaxAvatarSize = 2 * 1024 * 1024;
        private static readonly HashSet<string> AllowedAvatarContentTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "image/png",
            "image/jpeg",
            "image/webp"
        };

        private readonly ApplicationDbContext _context;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly RoleManager<IdentityRole<Guid>> _roleManager;
        private readonly IConfiguration _configuration;
        private readonly IEmailService _emailService;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly ILogger<AuthService> _logger;

        public AuthService(
            ApplicationDbContext context,
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole<Guid>> roleManager,
            IConfiguration configuration,
            IEmailService emailService,
            IHttpContextAccessor httpContextAccessor,
            ILogger<AuthService> logger)
        {
            _context = context;
            _userManager = userManager;
            _roleManager = roleManager;
            _configuration = configuration;
            _emailService = emailService;
            _httpContextAccessor = httpContextAccessor;
            _logger = logger;
        }

        public async Task<ServiceResult> RegisterAsync(RegisterRequest model)
        {
            if (!Enum.TryParse<DeveloperRole>(model.DeveloperRole.Trim(), ignoreCase: true, out var developerRole)
                || !Enum.IsDefined(typeof(DeveloperRole), developerRole))
            {
                return ServiceResult.BadRequest("DeveloperRole must be one of: Backend, Frontend, Fullstack.");
            }

            if (!DeveloperProfileOptions.TryNormalizeLanguages(
                    model.ProgrammingLanguages,
                    out var languagesCsv,
                    out var languagesError))
            {
                return ServiceResult.BadRequestBody(new { message = languagesError });
            }

            if (string.IsNullOrWhiteSpace(languagesCsv))
                return ServiceResult.BadRequest("Select at least one programming language or technology.");

            if (model.StudentType == StudentType.FPT && !model.Email.EndsWith("@fpt.edu.vn", StringComparison.OrdinalIgnoreCase))
                return ServiceResult.BadRequest("FPT University students must use an @fpt.edu.vn email address.");

            var userExists = await _userManager.FindByEmailAsync(model.Email);
            if (userExists != null)
                return ServiceResult.BadRequest("Email is already used.");

            if (!string.IsNullOrWhiteSpace(model.StudentCode))
            {
                var studentCode = model.StudentCode.Trim();

                var duplicateStudentCode = await _userManager.Users.AnyAsync(u =>
                    u.StudentCode != null &&
                    u.StudentCode.ToLower() == studentCode.ToLower());

                if (duplicateStudentCode)
                    return ServiceResult.BadRequest("Student code is already used.");
            }

            if (model.StudentType == StudentType.External &&
                string.IsNullOrWhiteSpace(model.SchoolName))
            {
                return ServiceResult.BadRequest("School name is required for external students.");
            }

            var user = new ApplicationUser
            {
                UserName = model.Email,
                Email = model.Email,
                FullName = model.FullName,
                StudentType = model.StudentType,
                StudentCode = string.IsNullOrWhiteSpace(model.StudentCode) ? null : model.StudentCode.Trim(),
                SchoolName = model.SchoolName,
                PhoneNumber = model.PhoneNumber.Trim(),
                DeveloperRole = developerRole,
                ProgrammingLanguages = languagesCsv,
                IsApproved = true
            };

            var result = await _userManager.CreateAsync(user, model.Password);
            if (!result.Succeeded)
                return ServiceResult.BadRequestBody(result.Errors);

            if (!await _roleManager.RoleExistsAsync("Member"))
                await _roleManager.CreateAsync(new IdentityRole<Guid>("Member"));

            await _userManager.AddToRoleAsync(user, "Member");

            return ServiceResult.OkMessage("Created account successfully. You can sign in now.");
        }

        public async Task<ServiceResult> LoginAsync(LoginRequest model)
        {
            var user = await _userManager.FindByEmailAsync(model.Email);

            if (user == null)
                return ServiceResult.Unauthorized("Email or password is incorrect.");

            if (await _userManager.IsLockedOutAsync(user))
                return ServiceResult.Unauthorized("Your account is temporarily locked due to too many failed attempts. Please try again later.");

            if (!await _userManager.CheckPasswordAsync(user, model.Password))
            {
                await _userManager.AccessFailedAsync(user);
                return ServiceResult.Unauthorized("Email or password is incorrect.");
            }

            await _userManager.ResetAccessFailedCountAsync(user);

            if (!user.IsApproved)
                return ServiceResult.Unauthorized("Your account is disabled or not allowed to access.");

            var (token, userRoles) = await IssueAuthCookieAsync(user);

            return ServiceResult.Ok(new
            {
                expiration = token.ValidTo,
                user = new
                {
                    id = user.Id,
                    fullName = user.FullName,
                    email = user.Email,
                    roles = userRoles
                }
            });
        }

        public async Task<ServiceResult> GoogleLoginAsync(GoogleLoginRequest model)
        {
            try
            {
                var clientId = _configuration["Google:ClientId"];
                if (string.IsNullOrWhiteSpace(clientId))
                {
                    return ServiceResult.ServerError("Google Client ID is not configured on the server.");
                }

                var settings = new GoogleJsonWebSignature.ValidationSettings
                {
                    Audience = new[] { clientId }
                };

                var payload = await GoogleJsonWebSignature.ValidateAsync(model.IdToken, settings);
                if (payload == null)
                {
                    return ServiceResult.BadRequest("Invalid Google token.");
                }

                var email = payload.Email;
                if (string.IsNullOrWhiteSpace(email))
                {
                    return ServiceResult.BadRequest("Google account does not provide an email address.");
                }

                var user = await _userManager.FindByEmailAsync(email);
                if (user == null)
                {
                    var isFptEmail = email.EndsWith("@fpt.edu.vn", StringComparison.OrdinalIgnoreCase) || 
                                     email.EndsWith("@fe.edu.vn", StringComparison.OrdinalIgnoreCase);

                    user = new ApplicationUser
                    {
                        UserName = email,
                        Email = email,
                        FullName = payload.Name ?? email,
                        IsApproved = true,
                        StudentType = isFptEmail ? StudentType.FPT : StudentType.External,
                        SchoolName = isFptEmail ? "FPT University" : null,
                        CreatedAt = DateTime.UtcNow
                    };

                    var createResult = await _userManager.CreateAsync(user);
                    if (!createResult.Succeeded)
                    {
                        return ServiceResult.BadRequestBody(createResult.Errors);
                    }

                    if (!await _roleManager.RoleExistsAsync("Member"))
                    {
                        await _roleManager.CreateAsync(new IdentityRole<Guid>("Member"));
                    }

                    await _userManager.AddToRoleAsync(user, "Member");
                }

                if (await _userManager.IsLockedOutAsync(user))
                {
                    return ServiceResult.Unauthorized("Your account is temporarily locked. Please try again later.");
                }

                if (!user.IsApproved)
                {
                    return ServiceResult.Unauthorized("Your account is disabled or not allowed to access.");
                }

                var (token, userRoles) = await IssueAuthCookieAsync(user);

                return ServiceResult.Ok(new
                {
                    expiration = token.ValidTo,
                    user = new
                    {
                        id = user.Id,
                        fullName = user.FullName,
                        email = user.Email,
                        roles = userRoles
                    }
                });
            }
            catch (InvalidJwtException ex)
            {
                _logger.LogWarning(ex, "Google login rejected: invalid JWT.");
                return ServiceResult.BadRequest("Invalid Google JWT format.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Google authentication failed.");
                return ServiceResult.ServerError("Could not sign in with Google. Please try again.");
            }
        }

        public ServiceResult Logout()
        {
            Response.Cookies.Delete(AuthCookieName, new CookieOptions
            {
                Secure = true,
                SameSite = GetCookieSameSite(),
                Path = "/"
            });

            return ServiceResult.OkMessage("Logged out successfully.");
        }

        public async Task<ServiceResult> GetMeAsync(string? userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return ServiceResult.Unauthorized("Invalid authentication token.");

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
                return ServiceResult.Unauthorized("User not found.");

            if (!user.IsApproved)
                return ServiceResult.Unauthorized("Your account is disabled or not allowed to access.");

            var roles = await _userManager.GetRolesAsync(user);

            return ServiceResult.Ok(BuildProfile(user, roles));
        }

        public async Task<ServiceResult> UpdateProfileAsync(string? userId, UpdateProfileRequest request)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return ServiceResult.Unauthorized("Invalid authentication token.");

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
                return ServiceResult.Unauthorized("User not found.");

            if (!string.IsNullOrWhiteSpace(request.StudentCode) &&
                !string.Equals(user.StudentCode, request.StudentCode, StringComparison.OrdinalIgnoreCase))
            {
                var studentCode = request.StudentCode.Trim();

                var duplicateStudentCode = await _userManager.Users.AnyAsync(u =>
                    u.Id != user.Id &&
                    u.StudentCode != null &&
                    u.StudentCode.ToLower() == studentCode.ToLower());

                if (duplicateStudentCode)
                    return ServiceResult.BadRequest("Student code is already used.");
            }

            // Developer profile (descriptive metadata only — not an auth role).
            DeveloperRole? developerRole = null;
            if (!string.IsNullOrWhiteSpace(request.DeveloperRole))
            {
                if (!Enum.TryParse<DeveloperRole>(request.DeveloperRole.Trim(), ignoreCase: true, out var parsedRole)
                    || !Enum.IsDefined(typeof(DeveloperRole), parsedRole))
                {
                    return ServiceResult.BadRequest("DeveloperRole must be one of: Backend, Frontend, Fullstack.");
                }
                developerRole = parsedRole;
            }

            if (!DeveloperProfileOptions.TryNormalizeLanguages(request.ProgrammingLanguages, out var languagesCsv, out var languagesError))
            {
                return ServiceResult.BadRequestBody(new { message = languagesError });
            }

            user.FullName = request.FullName.Trim();
            user.PhoneNumber = string.IsNullOrWhiteSpace(request.PhoneNumber) ? null : request.PhoneNumber.Trim();
            user.StudentCode = string.IsNullOrWhiteSpace(request.StudentCode) ? user.StudentCode : request.StudentCode.Trim();
            user.DeveloperRole = developerRole;
            user.ProgrammingLanguages = string.IsNullOrEmpty(languagesCsv) ? null : languagesCsv;

            var result = await _userManager.UpdateAsync(user);
            if (!result.Succeeded)
                return ServiceResult.BadRequestBody(result.Errors);

            var roles = await _userManager.GetRolesAsync(user);

            return ServiceResult.Ok(BuildProfile(user, roles));
        }

        public async Task<ServiceResult> UpdateAvatarAsync(string? userId, string fileName, string? contentType, long length, Stream content)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return ServiceResult.Unauthorized("Invalid authentication token.");

            if (!Guid.TryParse(userId, out var parsedUserId))
                return ServiceResult.Unauthorized("Invalid authentication token.");

            if (length <= 0)
                return ServiceResult.BadRequest("No file uploaded.");

            if (length > MaxAvatarSize)
                return ServiceResult.BadRequest("Avatar image must be smaller than 2 MB.");

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
                return ServiceResult.Unauthorized("User not found.");

            await using var ms = new MemoryStream();
            await content.CopyToAsync(ms);
            var bytes = ms.ToArray();

            if (!TryGetValidatedAvatarContentType(bytes, contentType, out var normalizedContentType))
                return ServiceResult.BadRequest("Avatar must be a valid PNG, JPEG, or WebP image.");

            var document = new Document
            {
                FileName = Path.GetFileName(fileName),
                ContentType = normalizedContentType,
                Size = length,
                Content = bytes,
                UploaderId = parsedUserId
            };

            // Retrying connections mean EF refuses a transaction opened by hand: a
            // retry has to replay the whole unit, not resume half of one. Replaying is
            // safe here because the rollback undoes the insert and the document keeps
            // the id it was built with, so a second attempt writes the same row.
            // A non-null result means the swap was rejected and nothing was written.
            var strategy = _context.Database.CreateExecutionStrategy();
            var failure = await strategy.ExecuteAsync(async () =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync();

                try
                {
                    _context.Documents.Add(document);
                    await _context.SaveChangesAsync();

                    user.AvatarUrl = $"/Documents/{document.DocumentId}/download";

                    var result = await _userManager.UpdateAsync(user);
                    if (!result.Succeeded)
                    {
                        await transaction.RollbackAsync();
                        return ServiceResult.BadRequestBody(result.Errors);
                    }

                    await transaction.CommitAsync();
                    return null;
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            });

            if (failure != null)
                return failure;

            var roles = await _userManager.GetRolesAsync(user);
            return ServiceResult.Ok(BuildProfile(user, roles));
        }

        private static bool TryGetValidatedAvatarContentType(byte[] content, string? declaredContentType, out string normalizedContentType)
        {
            normalizedContentType = string.Empty;

            if (string.IsNullOrWhiteSpace(declaredContentType) ||
                !AllowedAvatarContentTypes.Contains(declaredContentType))
            {
                return false;
            }

            normalizedContentType = declaredContentType.ToLowerInvariant();

            return normalizedContentType switch
            {
                "image/png" => HasPngSignature(content),
                "image/jpeg" => HasJpegSignature(content),
                "image/webp" => HasWebpSignature(content),
                _ => false
            };
        }

        private static bool HasPngSignature(byte[] content)
            => content.Length >= 8 &&
               content[0] == 0x89 &&
               content[1] == 0x50 &&
               content[2] == 0x4E &&
               content[3] == 0x47 &&
               content[4] == 0x0D &&
               content[5] == 0x0A &&
               content[6] == 0x1A &&
               content[7] == 0x0A;

        private static bool HasJpegSignature(byte[] content)
            => content.Length >= 3 &&
               content[0] == 0xFF &&
               content[1] == 0xD8 &&
               content[2] == 0xFF;

        private static bool HasWebpSignature(byte[] content)
            => content.Length >= 12 &&
               content[0] == 0x52 &&
               content[1] == 0x49 &&
               content[2] == 0x46 &&
               content[3] == 0x46 &&
               content[8] == 0x57 &&
               content[9] == 0x45 &&
               content[10] == 0x42 &&
               content[11] == 0x50;

        public async Task<ServiceResult> GetNotificationPreferencesAsync(string? userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return ServiceResult.Unauthorized("Invalid authentication token.");

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
                return ServiceResult.Unauthorized("User not found.");

            return ServiceResult.Ok(new
            {
                user.EmailNotificationsEnabled
            });
        }

        public async Task<ServiceResult> UpdateNotificationPreferencesAsync(string? userId, NotificationPreferencesRequest request)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return ServiceResult.Unauthorized("Invalid authentication token.");

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
                return ServiceResult.Unauthorized("User not found.");

            user.EmailNotificationsEnabled = request.EmailNotificationsEnabled;

            var result = await _userManager.UpdateAsync(user);
            if (!result.Succeeded)
                return ServiceResult.BadRequestBody(result.Errors);

            return ServiceResult.Ok(new
            {
                message = "Notification preferences updated successfully.",
                user.EmailNotificationsEnabled
            });
        }

        public async Task<ServiceResult> ChangePasswordAsync(string? userId, ChangePasswordRequest request)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return ServiceResult.Unauthorized("Invalid authentication token.");

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
                return ServiceResult.Unauthorized("User not found.");

            var result = await _userManager.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
            if (!result.Succeeded)
                return ServiceResult.BadRequestBody(result.Errors);

            // ChangePasswordAsync rotates the SecurityStamp, which invalidates every existing
            // token for this user. Re-issue this browser's auth cookie with the new stamp.
            await IssueAuthCookieAsync(user);

            return ServiceResult.OkMessage("Password changed successfully.");
        }

        private const string OtpEmailFailedMessage = "Could not send the email. Please try again later.";

        public async Task<ServiceResult> ForgotPasswordAsync(ForgotPasswordRequest model)
        {
            var user = await _userManager.FindByEmailAsync(model.Email);

            if (user == null)
                return ServiceResult.Ok(new { message = "If the email exists, an OTP has been sent." });

            var otp = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            var expiresAt = DateTimeOffset.UtcNow.AddMinutes(10);

            await _userManager.SetAuthenticationTokenAsync(
                user,
                PasswordResetLoginProvider,
                PasswordResetOtpTokenName,
                HashOtp(user.Email!, otp));

            await _userManager.SetAuthenticationTokenAsync(
                user,
                PasswordResetLoginProvider,
                PasswordResetOtpExpiryName,
                expiresAt.ToString("O"));

            try
            {
                await _emailService.SendPasswordResetOtpAsync(user.Email!, user.FullName, otp);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError(ex, "Password-reset OTP email could not be sent (configuration error).");
                await ClearPasswordResetOtpAsync(user);
                return ServiceResult.ServerError(OtpEmailFailedMessage);
            }
            catch (SmtpException ex)
            {
                _logger.LogError(ex, "Password-reset OTP email could not be sent (SMTP failure).");
                await ClearPasswordResetOtpAsync(user);
                return ServiceResult.ServerError(OtpEmailFailedMessage);
            }

            return ServiceResult.Ok(new { message = "If the email exists, an OTP has been sent." });
        }

        public async Task<ServiceResult> ResetPasswordAsync(ResetPasswordRequest model)
        {
            var user = await _userManager.FindByEmailAsync(model.Email);

            if (user == null)
                return ServiceResult.BadRequest("Invalid OTP or email.");

            var savedOtpHash = await _userManager.GetAuthenticationTokenAsync(
                user,
                PasswordResetLoginProvider,
                PasswordResetOtpTokenName);

            var expiryValue = await _userManager.GetAuthenticationTokenAsync(
                user,
                PasswordResetLoginProvider,
                PasswordResetOtpExpiryName);

            if (string.IsNullOrWhiteSpace(savedOtpHash) ||
                string.IsNullOrWhiteSpace(expiryValue) ||
                !DateTimeOffset.TryParse(expiryValue, out var expiresAt) ||
                expiresAt < DateTimeOffset.UtcNow ||
                savedOtpHash != HashOtp(user.Email!, model.Otp))
            {
                return ServiceResult.BadRequest("Invalid or expired OTP.");
            }

            var resetToken = await _userManager.GeneratePasswordResetTokenAsync(user);
            var result = await _userManager.ResetPasswordAsync(user, resetToken, model.NewPassword);

            if (!result.Succeeded)
                return ServiceResult.BadRequestBody(result.Errors);

            await ClearPasswordResetOtpAsync(user);

            return ServiceResult.OkMessage("Password reset successfully.");
        }

        private HttpResponse Response =>
            _httpContextAccessor.HttpContext?.Response
            ?? throw new InvalidOperationException("No active HTTP context.");

        private object BuildProfile(ApplicationUser user, IList<string> roles) => new
        {
            id = user.Id,
            fullName = user.FullName,
            email = user.Email,
            phoneNumber = user.PhoneNumber,
            studentCode = user.StudentCode,
            schoolName = user.SchoolName,
            studentType = user.StudentType == null ? null : user.StudentType.ToString(),
            developerRole = user.DeveloperRole == null ? null : user.DeveloperRole.ToString(),
            programmingLanguages = DeveloperProfileOptions.ParseLanguages(user.ProgrammingLanguages),
            requestedRole = user.RequestedRole,
            avatarUrl = user.AvatarUrl,
            emailNotificationsEnabled = user.EmailNotificationsEnabled,
            roles
        };

        private async Task<(JwtSecurityToken token, IList<string> roles)> IssueAuthCookieAsync(ApplicationUser user)
        {
            var userRoles = await _userManager.GetRolesAsync(user);

            var authClaims = new List<Claim>
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Email, user.Email!),
                new Claim("FullName", user.FullName),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
                new Claim(
                    _userManager.Options.ClaimsIdentity.SecurityStampClaimType,
                    await _userManager.GetSecurityStampAsync(user))
            };

            foreach (var role in userRoles)
            {
                authClaims.Add(new Claim(ClaimTypes.Role, role));
            }

            var token = GenerateNewJsonWebToken(authClaims);
            var tokenValue = new JwtSecurityTokenHandler().WriteToken(token);

            Response.Cookies.Append(AuthCookieName, tokenValue, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = GetCookieSameSite(),
                Path = "/",
                Expires = token.ValidTo
            });

            return (token, userRoles);
        }

        private JwtSecurityToken GenerateNewJsonWebToken(List<Claim> authClaims)
        {
            var authSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(_configuration["Jwt:Key"]!));

            var token = new JwtSecurityToken(
                issuer: _configuration["Jwt:Issuer"],
                audience: _configuration["Jwt:Audience"],
                expires: DateTime.UtcNow.AddDays(Convert.ToDouble(_configuration["Jwt:ExpireDays"])),
                claims: authClaims,
                signingCredentials: new SigningCredentials(authSigningKey, SecurityAlgorithms.HmacSha256)
            );

            return token;
        }

        private SameSiteMode GetCookieSameSite()
        {
            var configured = _configuration["Auth:CookieSameSite"];

            return Enum.TryParse<SameSiteMode>(configured, ignoreCase: true, out var sameSite)
                ? sameSite
                : SameSiteMode.Lax;
        }

        private string HashOtp(string email, string otp)
        {
            var secret = _configuration["Jwt:Key"] ?? string.Empty;
            var input = $"{email.Trim().ToUpperInvariant()}:{otp}:{secret}";
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));

            return Convert.ToHexString(bytes);
        }

        private async Task ClearPasswordResetOtpAsync(ApplicationUser user)
        {
            await _userManager.RemoveAuthenticationTokenAsync(
                user,
                PasswordResetLoginProvider,
                PasswordResetOtpTokenName);

            await _userManager.RemoveAuthenticationTokenAsync(
                user,
                PasswordResetLoginProvider,
                PasswordResetOtpExpiryName);
        }

        public async Task<ServiceResult> RequestRoleAsync(string? userId, string role)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return ServiceResult.Unauthorized("Invalid authentication token.");

            if (role != "Mentor" && role != "Judge")
                return ServiceResult.BadRequest("Can only request Mentor or Judge role.");

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
                return ServiceResult.Unauthorized("User not found.");

            user.RequestedRole = role;
            var result = await _userManager.UpdateAsync(user);
            if (!result.Succeeded)
                return ServiceResult.BadRequestBody(result.Errors);

            return ServiceResult.OkMessage($"Role request for {role} submitted successfully.");
        }
    }
}
