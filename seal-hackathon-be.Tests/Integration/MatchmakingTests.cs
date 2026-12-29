using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SEAL.NET.Data;
using SEAL.NET.DTOs.Team;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

[Collection(PostgresCollection.Name)]
public class MatchmakingTests(PostgresFixture postgres)
{
    /// <summary>Unique text, so other tests' users never match a search.</summary>
    private readonly string _tag = Guid.NewGuid().ToString("N");

    private async Task<T> ArrangeAsync<T>(Func<Competition, T> build)
    {
        await using var db = postgres.CreateContext();
        var competition = new Competition(db);
        var scene = build(competition);
        await competition.SaveAsync();
        return scene;
    }

    private ApplicationUser AddProfile(
        Competition c, string name, DeveloperRole? role = null, string? languages = null, string? school = null)
    {
        var user = c.AddUser();
        user.FullName = $"{name} {_tag[..8]}";
        user.DeveloperRole = role;
        user.ProgrammingLanguages = languages;
        user.SchoolName = school;
        return user;
    }

    private async Task<ServiceResult> MatchAsync(Func<MatchmakingService, Task<ServiceResult>> act)
    {
        await using var db = postgres.CreateContext();
        return await act(new MatchmakingService(
            db, new FakeNotificationService(), NullLogger<MatchmakingService>.Instance));
    }

    private Task<ServiceResult> FindAsync(string? role = null) =>
        MatchAsync(s => s.GetFreeAgentsAsync(null, null, _tag[..8], role));

    [Fact]
    public async Task Free_agents_show_only_what_their_profile_says()
    {
        await ArrangeAsync(c => (
            AddProfile(c, "Ann", DeveloperRole.Backend, "C#,SQL"),
            AddProfile(c, "Ben")));

        var agents = Assert.IsType<List<FreeAgentDto>>((await FindAsync()).Body);

        Assert.Equal(["Backend", null], agents.Select(a => a.Role));
        Assert.Equal(["C#", "SQL"], agents[0].Skills);
        Assert.Empty(agents[1].Skills);
    }

    [Fact]
    public async Task Role_filter_uses_the_profile_and_refuses_unknown_roles()
    {
        await ArrangeAsync(c => (
            AddProfile(c, "Ann", DeveloperRole.Backend),
            AddProfile(c, "Ben", DeveloperRole.Frontend),
            AddProfile(c, "Cat")));

        var agent = Assert.Single(Assert.IsType<List<FreeAgentDto>>((await FindAsync("frontend")).Body));

        Assert.StartsWith("Ben", agent.Name);
        Assert.Equal(ServiceOutcome.BadRequest, (await FindAsync("AI Engineer")).Outcome);
        Assert.Equal(ServiceOutcome.BadRequest, (await FindAsync("99")).Outcome);
    }

    [Fact]
    public async Task Suggestions_explain_what_the_candidate_adds_to_the_team()
    {
        var (team, candidateId) = await ArrangeAsync(c =>
        {
            var leader = AddProfile(c, "Lead", DeveloperRole.Backend, "C#", _tag);
            var team = c.AddTeam(leader: leader);
            return (team, AddProfile(c, "Ann", DeveloperRole.Frontend, "C#,React", _tag).Id);
        });

        var result = await MatchAsync(s => s.GetSuggestionsAsync(team.LeaderId, team.TeamId));

        var suggestions = Assert.IsType<List<MatchmakingSuggestionDto>>(result.Body);
        Assert.Equal(
            ["Your team has no Frontend developer", "Adds React", $"Same university ({_tag})"],
            suggestions.Single(s => s.Id == candidateId).MatchReasons);
    }

    [Fact]
    public async Task Blank_profiles_get_no_match_reason()
    {
        var team = await ArrangeAsync(c => c.AddTeam(leader: AddProfile(c, "Lead", DeveloperRole.Backend, "C#")));

        var result = await MatchAsync(s => s.GetSuggestionsAsync(team.LeaderId, team.TeamId));

        Assert.All(
            Assert.IsType<List<MatchmakingSuggestionDto>>(result.Body).Where(s => s.Role == null && s.Skills.Count == 0),
            s => Assert.Empty(s.MatchReasons));
    }

    [Fact]
    public async Task Member_search_matches_a_whole_email_only_and_never_returns_one()
    {
        var (searcher, target, category) = await ArrangeAsync(c => (c.AddUser(), AddProfile(c, "Ann"), c.Category));
        await GiveMemberRoleAsync(target.Id);

        Assert.Equal("[]", await SearchAsync(target.Email![..20]));
        Assert.Equal("[]", await SearchAsync("Ann " + _tag[..8]));

        var found = await SearchAsync(target.Email!);
        Assert.Contains(target.Id.ToString(), found);
        Assert.DoesNotContain("@", found);

        async Task<string> SearchAsync(string query)
        {
            await using var db = postgres.CreateContext();
            var services = new ServiceCollection().AddLogging().AddSingleton(db);
            services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>();
            await using var provider = services.BuildServiceProvider();
            var service = new TeamService(
                db, new FakeNotificationService(),
                provider.GetRequiredService<UserManager<ApplicationUser>>(), NullLogger<TeamService>.Instance);
            return JsonSerializer.Serialize(
                (await service.SearchMembersAsync(searcher.Id, query, category.CategoryId)).Body);
        }
    }

    private async Task GiveMemberRoleAsync(Guid userId)
    {
        await using var db = postgres.CreateContext();
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Name == "Member");
        if (role == null)
        {
            role = new IdentityRole<Guid>("Member") { Id = Guid.NewGuid(), NormalizedName = "MEMBER" };
            db.Add(role);
        }
        db.Add(new IdentityUserRole<Guid> { UserId = userId, RoleId = role.Id });
        await db.SaveChangesAsync();
    }
}
