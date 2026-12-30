using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Auth;
using SEAL.NET.Models.Entities;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Interfaces;

namespace SEAL.NET.Services.Implementations
{
    /// <summary>
    /// A six-digit code can be guessed, so the limits here belong to the account and hold
    /// however many addresses the guesses come from: five wrong tries end a code, and an
    /// account gets five codes an hour. Every step holds the account's row, so requests at
    /// the same moment are counted one after the other. Signing in is not affected.
    /// <para>
    /// The answers do not tell whether the account exists or a limit was reached, except
    /// that an email that cannot be sent is reported.
    /// </para>
    /// </summary>
    public sealed class PasswordResetService(
        ApplicationDbContext context,
        UserManager<ApplicationUser> userManager,
        IConfiguration configuration,
        IEmailService emailService,
        ILogger<PasswordResetService> logger) : IPasswordResetService
    {
        public const int MaxWrongTries = 5;
        public const int MaxCodesPerHour = 5;
        private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan WaitBetweenCodes = TimeSpan.FromMinutes(1);

        private const string Provider = "PasswordReset";
        private const string CodeHash = "OtpHash";
        private const string ExpiresAt = "OtpExpiresAt";
        private const string WrongTries = "OtpWrongTries";
        private const string SentAt = "OtpSentAt";

        private const string SentMessage =
            "If this email has an account, a code was sent to it. You can get a new one after a minute, up to five an hour.";
        private const string NotSentMessage =
            "The email could not be sent, and any earlier code no longer works. Please ask for a new code.";
        private const string RefusedMessage =
            "The code is wrong or no longer valid. After five wrong tries you need a new one.";

        public async Task<ServiceResult> SendCodeAsync(ForgotPasswordRequest request)
        {
            var user = await userManager.FindByEmailAsync(request.Email);
            if (user == null)
                return ServiceResult.OkMessage(SentMessage);

            string? code = null;
            var saved = await WithAccountLockedAsync(user.Id, async () => code = await IssueCodeAsync(user));
            if (saved.Outcome != ServiceOutcome.Ok || code == null)
                return saved;

            try
            {
                await emailService.SendPasswordResetOtpAsync(user.Email!, user.FullName, code);
            }
            catch (Exception ex) when (ex is InvalidOperationException or SmtpException)
            {
                logger.LogError(ex, "The password reset code could not be sent.");
                await WithAccountLockedAsync(user.Id, () => WithdrawCodeAsync(user, code));
                return ServiceResult.ServerError(NotSentMessage);
            }

            return saved;
        }

        public async Task<ServiceResult> ResetAsync(ResetPasswordRequest request)
        {
            var user = await userManager.FindByEmailAsync(request.Email);
            if (user == null)
                return ServiceResult.BadRequest(RefusedMessage);

            // A wrong try has to be saved too, so the answer is kept apart from the transaction's result.
            var answer = ServiceResult.BadRequest(RefusedMessage);
            var saved = await WithAccountLockedAsync(user.Id, async () => answer = await TryResetAsync(user.Id, request));
            return saved.Outcome == ServiceOutcome.Ok ? answer : saved;
        }

        private Task<ServiceResult> WithAccountLockedAsync(Guid userId, Func<Task> work) =>
            LockedTransaction.RunAsync(context, logger, EventLock.People(userId), async () =>
            {
                await work();
                await context.SaveChangesAsync();
                return ServiceResult.OkMessage(SentMessage);
            });

        /// <summary>Replaces the current code, or returns null when the account has had enough of them.</summary>
        private async Task<string?> IssueCodeAsync(ApplicationUser user)
        {
            var now = DateTimeOffset.UtcNow;
            var values = await LoadAsync(user.Id);
            var sent = SendTimes(values).Where(time => time > now.AddHours(-1)).ToList();
            if (sent.Count >= MaxCodesPerHour || sent.Any(time => time > now - WaitBetweenCodes))
                return null;

            var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString(CultureInfo.InvariantCulture);
            Set(values, user.Id, CodeHash, Hash(user.Email!, code));
            Set(values, user.Id, ExpiresAt, Format(now + CodeLifetime));
            Set(values, user.Id, WrongTries, null);
            Set(values, user.Id, SentAt, string.Join(' ', sent.Append(now).Select(Format)));
            return code;
        }

        /// <summary>A code that never left does not count, unless a newer one has replaced it.</summary>
        private async Task WithdrawCodeAsync(ApplicationUser user, string code)
        {
            var values = await LoadAsync(user.Id);
            if (values.GetValueOrDefault(CodeHash)?.Value != Hash(user.Email!, code))
                return;

            EndCode(values, user.Id);
            var earlier = SendTimes(values).SkipLast(1).Select(Format).ToList();
            Set(values, user.Id, SentAt, earlier.Count == 0 ? null : string.Join(' ', earlier));
        }

        private async Task<ServiceResult> TryResetAsync(Guid userId, ResetPasswordRequest request)
        {
            var user = await userManager.FindByIdAsync(userId.ToString());
            var values = await LoadAsync(userId);
            if (user == null ||
                !values.TryGetValue(CodeHash, out var hash) ||
                !TryParse(values.GetValueOrDefault(ExpiresAt)?.Value, out var expiresAt) ||
                expiresAt < DateTimeOffset.UtcNow)
            {
                return ServiceResult.BadRequest(RefusedMessage);
            }

            if (hash.Value != Hash(user.Email!, request.Otp))
            {
                CountWrongTry(values, userId);
                return ServiceResult.BadRequest(RefusedMessage);
            }

            var token = await userManager.GeneratePasswordResetTokenAsync(user);
            var result = await userManager.ResetPasswordAsync(user, token, request.NewPassword);
            if (!result.Succeeded)
                return ServiceResult.BadRequest(result.Errors); // the code still works for a better password

            EndCode(values, userId);
            return ServiceResult.OkMessage("Password reset successfully.");
        }

        private void CountWrongTry(Dictionary<string, IdentityUserToken<Guid>> values, Guid userId)
        {
            _ = int.TryParse(values.GetValueOrDefault(WrongTries)?.Value, out var tries);
            if (++tries < MaxWrongTries)
            {
                Set(values, userId, WrongTries, tries.ToString(CultureInfo.InvariantCulture));
                return;
            }

            EndCode(values, userId);
            logger.LogWarning("A password reset code ended after {Tries} wrong tries for user {UserId}.", tries, userId);
        }

        private void EndCode(Dictionary<string, IdentityUserToken<Guid>> values, Guid userId)
        {
            Set(values, userId, CodeHash, null);
            Set(values, userId, ExpiresAt, null);
            Set(values, userId, WrongTries, null);
        }

        private Task<Dictionary<string, IdentityUserToken<Guid>>> LoadAsync(Guid userId) =>
            context.UserTokens
                .Where(t => t.UserId == userId && t.LoginProvider == Provider)
                .ToDictionaryAsync(t => t.Name);

        private void Set(Dictionary<string, IdentityUserToken<Guid>> values, Guid userId, string name, string? value)
        {
            if (values.TryGetValue(name, out var row))
            {
                if (value != null)
                    row.Value = value;
                else
                    context.UserTokens.Remove(row);
            }
            else if (value != null)
            {
                context.UserTokens.Add(new IdentityUserToken<Guid>
                {
                    UserId = userId, LoginProvider = Provider, Name = name, Value = value
                });
            }
        }

        private static IEnumerable<DateTimeOffset> SendTimes(Dictionary<string, IdentityUserToken<Guid>> values) =>
            (values.GetValueOrDefault(SentAt)?.Value ?? "")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(text => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture));

        private static string Format(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);

        private static bool TryParse(string? text, out DateTimeOffset time) =>
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

        private string Hash(string email, string code)
        {
            var secret = configuration["Jwt:Key"] ?? string.Empty;
            return Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{email.Trim().ToUpperInvariant()}:{code}:{secret}")));
        }
    }
}
