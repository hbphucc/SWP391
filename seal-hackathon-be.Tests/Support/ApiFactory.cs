using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SEAL.NET.Models.Entities;

namespace SEAL.NET.Tests.Support;

/// <summary>Runs the real application, middleware included, against a test database.</summary>
public sealed class ApiFactory(string connectionString, Action<IWebHostBuilder>? configure = null) : WebApplicationFactory<Program>
{
    private const string Origin = "https://seal.example.com";
    private const string Password = "Test-password-1";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("ConnectionStrings:DefaultConnection", connectionString);
        builder.UseSetting("Jwt:Key", "test-only-key-that-is-long-enough-for-hmac");
        builder.UseSetting("Jwt:Issuer", "tests");
        builder.UseSetting("Jwt:Audience", "tests");
        builder.UseSetting("Jwt:ExpireDays", "1");
        builder.UseSetting("Cors:AllowedOrigins:0", Origin);
        builder.UseSetting("AdminBootstrap:Enabled", "false");
        configure?.Invoke(builder);
    }

    /// <summary>The cookie is Secure, so the client has to speak https.</summary>
    public HttpClient CreateBrowser()
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Add("Origin", Origin);
        return client;
    }

    /// <summary>Creates an account with the role and signs in through the login endpoint.</summary>
    public async Task<(HttpClient Client, Guid UserId)> SignInAsync(string role)
    {
        var user = new ApplicationUser { FullName = $"Test {role}", IsApproved = true };
        user.UserName = user.Email = $"{Guid.NewGuid():N}@test.local";

        await using (var scope = Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
        }

        var client = CreateBrowser();
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email = user.Email, password = Password });
        response.EnsureSuccessStatusCode();
        return (client, user.Id);
    }
}
