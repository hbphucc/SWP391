using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Auth;
using SEAL.NET.Models.Entities;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Services.Interfaces;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

/// <summary>The limits on guessing a reset code. Every request comes from a new address.</summary>
[Collection(PostgresCollection.Name)]
public sealed class PasswordResetTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string OldPassword = "Test-password-1";
    private const string NewPassword = "Test-password-2";

    private readonly Mailbox _mailbox = new();
    private string _connectionString = "";
    private ApiFactory _api = null!;
    private string _email = "";
    private int _address;

    public async Task InitializeAsync()
    {
        _connectionString = await postgres.CreateDatabaseAsync();
        _api = new ApiFactory(_connectionString, builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Singleton<IEmailService>(_mailbox))));
        var (_, userId) = await _api.SignInAsync("Member");
        await using var db = PostgresFixture.CreateContext(_connectionString);
        _email = (await db.Users.SingleAsync(u => u.Id == userId)).Email!;
    }

    public async Task DisposeAsync() => await _api.DisposeAsync();

    [Fact]
    public async Task The_right_code_changes_the_password_once()
    {
        await AskForCodeAsync();

        Assert.Equal(HttpStatusCode.OK, await ResetAsync(_mailbox.Last));

        Assert.Equal(HttpStatusCode.OK, await LoginAsync(NewPassword));
        Assert.Equal(HttpStatusCode.BadRequest, await ResetAsync(_mailbox.Last, "Test-password-3"));
    }

    [Fact]
    public async Task Four_wrong_tries_leave_the_code_working()
    {
        await AskForCodeAsync();
        await GuessWrongAsync(4);

        Assert.Equal(HttpStatusCode.OK, await ResetAsync(_mailbox.Last));
    }

    [Fact]
    public async Task Five_wrong_tries_end_the_code_but_not_signing_in()
    {
        await AskForCodeAsync();
        await GuessWrongAsync(5);

        Assert.Equal(HttpStatusCode.BadRequest, await ResetAsync(_mailbox.Last));
        Assert.Equal(HttpStatusCode.OK, await LoginAsync(OldPassword));
    }

    [Fact]
    public async Task A_new_code_replaces_the_old_one_and_starts_its_own_count()
    {
        await AskForCodeAsync();
        var first = _mailbox.Last;
        await GuessWrongAsync(4);
        await MoveSendTimesAsync(TimeSpan.FromMinutes(-2));
        await AskForCodeAsync(expectedMails: 2);

        Assert.Equal(HttpStatusCode.BadRequest, await ResetAsync(first));
        Assert.Equal(HttpStatusCode.OK, await ResetAsync(_mailbox.Last));
    }

    [Fact]
    public async Task An_expired_code_is_refused()
    {
        await AskForCodeAsync();
        await SetValueAsync("OtpExpiresAt", DateTimeOffset.UtcNow.AddSeconds(-1).ToString("O"));

        Assert.Equal(HttpStatusCode.BadRequest, await ResetAsync(_mailbox.Last));
    }

    [Fact]
    public async Task A_password_that_is_too_weak_does_not_use_up_the_code()
    {
        await AskForCodeAsync();

        Assert.Equal(HttpStatusCode.BadRequest, await ResetAsync(_mailbox.Last, "weak-password"));

        Assert.Equal(HttpStatusCode.OK, await ResetAsync(_mailbox.Last));
    }

    [Fact]
    public async Task Another_code_within_a_minute_is_not_sent_and_the_first_still_works()
    {
        await AskForCodeAsync();
        await AskForCodeAsync(expectedMails: 1);

        Assert.Equal(HttpStatusCode.OK, await ResetAsync(_mailbox.Last));
    }

    [Fact]
    public async Task An_account_gets_five_codes_an_hour()
    {
        for (var sent = 1; sent <= 5; sent++)
        {
            await AskForCodeAsync(sent);
            await MoveSendTimesAsync(TimeSpan.FromMinutes(-2));
        }

        await AskForCodeAsync(expectedMails: 5);
        await MoveSendTimesAsync(TimeSpan.FromHours(-1));
        await AskForCodeAsync(expectedMails: 6);
    }

    [Fact]
    public async Task A_code_that_could_not_be_sent_does_not_count()
    {
        _mailbox.IsDown = true;
        var failed = await SendAsync("forgot-password", new { email = _email });
        _mailbox.IsDown = false;

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, await ResetAsync(_mailbox.Undelivered!));
        await AskForCodeAsync(expectedMails: 1);
        Assert.Equal(HttpStatusCode.OK, await ResetAsync(_mailbox.Last));
    }

    [Fact]
    public async Task When_a_second_code_cannot_be_sent_the_first_ends_and_another_can_follow_at_once()
    {
        await AskForCodeAsync();
        var first = _mailbox.Last;
        await MoveSendTimesAsync(TimeSpan.FromMinutes(-2));
        _mailbox.IsDown = true;
        var failed = await SendAsync("forgot-password", new { email = _email });
        _mailbox.IsDown = false;

        Assert.Contains("any earlier code no longer works", await failed.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, await ResetAsync(first));
        await AskForCodeAsync(expectedMails: 2);
        Assert.Equal(HttpStatusCode.OK, await ResetAsync(_mailbox.Last));
    }

    [Fact]
    public async Task A_late_mail_failure_leaves_a_newer_code_alone()
    {
        _mailbox.IsDown = true;
        _mailbox.BeforeFailing = async () =>
        {
            _mailbox.IsDown = false;
            await MoveSendTimesAsync(TimeSpan.FromMinutes(-2));
            await AskForCodeAsync();
        };

        await SendAsync("forgot-password", new { email = _email });

        Assert.Equal(HttpStatusCode.OK, await ResetAsync(_mailbox.Last));
    }

    [Fact]
    public async Task The_answers_do_not_tell_whether_an_account_exists()
    {
        async Task<string[]> AnswersAsync(string email)
        {
            var asked = await SendAsync("forgot-password", new { email });
            var askedAgain = await SendAsync("forgot-password", new { email });
            var guessed = await SendAsync("reset-password", new { email, otp = "000000", newPassword = NewPassword });
            return await Task.WhenAll(new[] { asked, askedAgain, guessed }
                .Select(async r => $"{(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}"));
        }

        Assert.Equal(await AnswersAsync("nobody@test.local"), await AnswersAsync(_email));
        Assert.Single(_mailbox.Codes);
    }

    [Fact]
    public async Task Wrong_tries_at_the_same_moment_are_all_counted()
    {
        var user = await AddUserAsync();
        await WithServiceAsync(postgres.CreateContext(), s => s.SendCodeAsync(new() { Email = user.Email! }));
        Task<ServiceResult> Guess(ApplicationDbContext db) => WithServiceAsync(db, s => s.ResetAsync(
            new() { Email = user.Email!, Otp = "000000", NewPassword = NewPassword }));
        for (var i = 0; i < 3; i++)
            await Guess(postgres.CreateContext());

        await SaveGate.OverlapAsync(postgres, Guess, Guess);

        await using var db = postgres.CreateContext();
        Assert.False(await db.UserTokens.AnyAsync(t => t.UserId == user.Id && t.Name == "OtpHash"));
    }

    [Fact]
    public async Task Two_requests_at_the_same_moment_send_one_code()
    {
        var user = await AddUserAsync();
        Task<ServiceResult> Ask(ApplicationDbContext db) =>
            WithServiceAsync(db, s => s.SendCodeAsync(new() { Email = user.Email! }));

        var (first, second) = await SaveGate.OverlapAsync(postgres, Ask, Ask);

        Assert.Equal((ServiceOutcome.Ok, ServiceOutcome.Ok), (first.Outcome, second.Outcome));
        Assert.Single(_mailbox.Codes);
    }

    private async Task AskForCodeAsync(int expectedMails = 1)
    {
        var response = await SendAsync("forgot-password", new { email = _email });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedMails, _mailbox.Codes.Count);
    }

    /// <summary>Real codes start at 100000, so this one is always wrong.</summary>
    private async Task GuessWrongAsync(int times)
    {
        for (var i = 0; i < times; i++)
            Assert.Equal(HttpStatusCode.BadRequest, await ResetAsync("000000"));
    }

    private async Task<HttpStatusCode> ResetAsync(string otp, string newPassword = NewPassword) =>
        (await SendAsync("reset-password", new { email = _email, otp, newPassword })).StatusCode;

    private async Task<HttpStatusCode> LoginAsync(string password) =>
        (await SendAsync("login", new { email = _email, password })).StatusCode;

    private async Task<HttpResponseMessage> SendAsync(string action, object body)
    {
        var browser = _api.CreateBrowser();
        browser.DefaultRequestHeaders.Add("X-Forwarded-For", $"203.0.113.{++_address}");
        return await browser.PostAsJsonAsync($"/api/auth/{action}", body);
    }

    private async Task MoveSendTimesAsync(TimeSpan by)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var row = await db.UserTokens.SingleAsync(t => t.Name == "OtpSentAt");
        row.Value = string.Join(' ', row.Value!.Split(' ').Select(t => (DateTimeOffset.Parse(t) + by).ToString("O")));
        await db.SaveChangesAsync();
    }

    private async Task SetValueAsync(string name, string value)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        (await db.UserTokens.SingleAsync(t => t.Name == name)).Value = value;
        await db.SaveChangesAsync();
    }

    private async Task<ApplicationUser> AddUserAsync()
    {
        var email = $"{Guid.NewGuid():N}@test.local";
        var user = new ApplicationUser
        {
            FullName = "Test", UserName = email, Email = email,
            NormalizedUserName = email.ToUpperInvariant(), NormalizedEmail = email.ToUpperInvariant()
        };
        await using var db = postgres.CreateContext();
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private async Task<ServiceResult> WithServiceAsync(
        ApplicationDbContext db, Func<PasswordResetService, Task<ServiceResult>> act)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(db);
        services.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        return await act(new PasswordResetService(
            db, provider.GetRequiredService<UserManager<ApplicationUser>>(),
            new ConfigurationBuilder().Build(), _mailbox, NullLogger<PasswordResetService>.Instance));
    }

    private sealed class Mailbox : IEmailService
    {
        public List<string> Codes { get; } = [];
        public string Last => Codes[^1];
        public string? Undelivered { get; private set; }
        public bool IsDown { get; set; }
        public Func<Task> BeforeFailing { get; set; } = () => Task.CompletedTask;

        public async Task SendPasswordResetOtpAsync(string toEmail, string fullName, string otp)
        {
            if (IsDown)
            {
                Undelivered = otp;
                await BeforeFailing();
                throw new SmtpException("The mail server is down.");
            }

            Codes.Add(otp);
        }
    }
}
