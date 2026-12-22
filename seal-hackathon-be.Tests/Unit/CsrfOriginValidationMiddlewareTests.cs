using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using SEAL.NET.Middleware;

namespace SEAL.NET.Tests.Unit;

public class CsrfOriginValidationMiddlewareTests
{
    /// <summary>Runs one request and reports whether it got past the middleware.</summary>
    private static async Task<bool> PassesAsync(
        string method, string path, string? origin = null, string? referer = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Cors:AllowedOrigins:0"] = "https://seal.example.com"
            })
            .Build();

        var reachedNext = false;
        var middleware = new CsrfOriginValidationMiddleware(
            _ => { reachedNext = true; return Task.CompletedTask; }, configuration);

        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        if (origin != null) context.Request.Headers.Origin = origin;
        if (referer != null) context.Request.Headers.Referer = referer;

        await middleware.InvokeAsync(context);

        Assert.Equal(reachedNext ? 200 : 403, context.Response.StatusCode);
        return reachedNext;
    }

    [Theory]
    [InlineData("https://seal.example.com")]
    [InlineData("https://seal.example.com:443")]
    [InlineData("https://SEAL.example.com")]
    public async Task Allows_writes_from_the_configured_origin(string origin)
    {
        Assert.True(await PassesAsync("POST", "/api/teams", origin));
    }

    [Theory]
    [InlineData("https://evil.example.com")]
    [InlineData("https://seal.example.com.evil.com")]
    [InlineData("http://seal.example.com")]
    [InlineData("https://seal.example.com:8443")]
    [InlineData("null")]
    public async Task Blocks_writes_from_any_other_origin(string origin)
    {
        Assert.False(await PassesAsync("POST", "/api/teams", origin));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task Blocks_every_unsafe_method_when_no_origin_is_sent(string method)
    {
        Assert.False(await PassesAsync(method, "/api/teams"));
    }

    [Fact]
    public async Task Falls_back_to_the_referer_only_when_origin_is_missing()
    {
        const string trusted = "https://seal.example.com/teams/1";

        Assert.True(await PassesAsync("POST", "/api/teams", referer: trusted));
        Assert.False(await PassesAsync("POST", "/api/teams", "https://evil.example.com", trusted));
    }

    [Fact]
    public async Task Leaves_reads_and_non_api_paths_alone()
    {
        Assert.True(await PassesAsync("GET", "/api/teams", "https://evil.example.com"));
        Assert.True(await PassesAsync("POST", "/health"));
    }
}
