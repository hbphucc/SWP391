using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

[Collection(PostgresCollection.Name)]
public sealed class PublicEndpointTests(PostgresFixture postgres)
{
    /// <summary>
    /// Everything that answers without signing in. An endpoint that forgets [Authorize] ends up
    /// here too, so add one only if a stranger may really use it and see all it returns.
    /// </summary>
    private static readonly string[] Public =
    [
        "GET /health",
        "GET /metrics", // asks for its own token
        "GET api/Events",
        "GET api/Events/{id:guid}",
        "GET api/Prizes",
        "GET api/Prizes/{id:guid}",
        "GET api/events/{eventId}/categories",
        "GET api/events/{eventId}/categories/{categoryId}",
        "GET api/events/{eventId}/rounds",
        "GET api/events/{eventId}/rounds/{roundId}",
        "GET api/ranking/category/{categoryId}/event/{eventId}",
        "GET api/ranking/category/{categoryId}/round/{roundId}",
        "GET api/ranking/event/{eventId}",
        "GET api/ranking/event/{eventId}/report",
        "GET api/ranking/round/{roundId}",
        "GET api/rounds/{roundId}/criteria",
        "GET api/tracks",
        "GET api/tracks/{trackId:guid}",
        "POST api/Auth/forgot-password",
        "POST api/Auth/google-login",
        "POST api/Auth/login",
        "POST api/Auth/logout",
        "POST api/Auth/register",
        "POST api/Auth/reset-password"
    ];

    [Fact]
    public async Task Only_the_listed_endpoints_answer_without_signing_in()
    {
        await using var api = new ApiFactory(
            await postgres.CreateDatabaseAsync(), builder => builder.UseSetting("Metrics:Token", "scrape-me"));

        var open = api.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IAuthorizeData>() == null || e.Metadata.GetMetadata<IAllowAnonymous>() != null)
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["ANY"])
                .Select(method => $"{method} {e.RoutePattern.RawText}"))
            .ToList();

        Assert.Empty(open.Except(Public)); // open, but not on the list
        Assert.Empty(Public.Except(open)); // on the list, but closed or gone
    }
}
