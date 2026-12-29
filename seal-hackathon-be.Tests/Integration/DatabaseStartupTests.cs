using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SEAL.NET.Data;
using SEAL.NET.Models.Entities;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

/// <summary>
/// Runs what the API runs at startup, against databases in the states it can meet:
/// empty, already set up, and created before migrations were tracked.
/// </summary>
[Collection(PostgresCollection.Name)]
public class DatabaseStartupTests(PostgresFixture postgres)
{
    // RemovePlainPassword deliberately leaves this unused column in place.
    private const string LeftoverColumn = "Users.PlainPassword character varying(100) null";

    [Fact]
    public async Task An_empty_database_ends_up_with_the_schema_the_code_expects()
    {
        var actual = await postgres.CreateDatabaseAsync();
        var expected = await postgres.CreateDatabaseAsync();
        await using (var db = PostgresFixture.CreateContext(expected))
            await db.Database.EnsureCreatedAsync();

        await StartAsync(actual);

        Assert.Equal(await ReadColumnsAsync(expected), (await ReadColumnsAsync(actual)).Where(c => c != LeftoverColumn));
        Assert.Equal(await ReadUniqueIndexesAsync(expected), await ReadUniqueIndexesAsync(actual));
        await AssertFullyMigratedAsync(actual);
    }

    [Fact]
    public async Task Starting_again_keeps_the_data_and_changes_nothing()
    {
        var database = await postgres.CreateDatabaseAsync();
        await StartAsync(database);
        var before = await ReadColumnsAsync(database);

        await StartAsync(database);

        Assert.Equal(before, await ReadColumnsAsync(database));
        await using var db = PostgresFixture.CreateContext(database);
        Assert.Equal(5, await db.Roles.CountAsync());
        Assert.Equal(5, await db.Tracks.CountAsync());
        Assert.Single(await db.Users.ToListAsync());
    }

    [Fact]
    public async Task The_shared_database_starts_even_though_two_migrations_were_never_recorded()
    {
        // The team's database: columns added by hand, and no history rows for the two
        // migrations EF could not discover.
        var database = await postgres.CreateDatabaseAsync();
        await StartAsync(database);
        await ExecuteAsync(database, """
            DELETE FROM "__EFMigrationsHistory"
            WHERE "MigrationId" IN ('20260716161000_AddUserAvatarUrl', '20260805145000_AddRoundIsCompleted');
            UPDATE "Users" SET "AvatarUrl" = 'https://example.test/a.png';
            """);

        await StartAsync(database);

        await using var db = PostgresFixture.CreateContext(database);
        Assert.Equal("https://example.test/a.png", (await db.Users.SingleAsync()).AvatarUrl);
        await AssertFullyMigratedAsync(database);
    }

    [Fact]
    public async Task Tables_created_before_migrations_were_tracked_are_not_created_twice()
    {
        // Only the first PostgreSQL migration's tables exist, with no history at all.
        var database = await postgres.CreateDatabaseAsync();
        await using (var db = PostgresFixture.CreateContext(database))
            await db.GetService<IMigrator>().MigrateAsync("20260610041636_InitialPostgres");
        await ExecuteAsync(database, """DROP TABLE "__EFMigrationsHistory";""");

        await StartAsync(database);

        await AssertFullyMigratedAsync(database);
    }

    [Fact]
    public async Task Every_change_to_the_model_has_a_migration()
    {
        await using var db = postgres.CreateContext();

        Assert.False(db.Database.HasPendingModelChanges());
    }

    private const string BeforeUniqueIndexes = "20260807150248_SyncMentorAssignmentUniqueIndex";

    /// <summary>A database from before the unique indexes, where one team has submitted twice.</summary>
    private async Task<(string Database, Submission Old, Submission New)> CreateWithDoubleSubmissionAsync(bool oldIsScored)
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(database);
        await db.GetService<IMigrator>().MigrateAsync(BeforeUniqueIndexes);

        var competition = new Competition(db);
        var round = competition.AddRound();
        var team = competition.AddTeam();
        var old = competition.AddSubmission(team, round, DateTime.UtcNow.AddMinutes(-1));
        var newer = competition.AddSubmission(team, round);
        if (oldIsScored)
            competition.AddScore(old, competition.AddJudge(round), competition.AddCriteria(round, 100, 10), 8);
        await competition.SaveAsync();
        return (database, old, newer);
    }

    [Fact]
    public async Task A_double_submission_nobody_scored_is_reduced_to_the_newest()
    {
        var (database, _, newer) = await CreateWithDoubleSubmissionAsync(oldIsScored: false);

        await StartAsync(database);

        await using var db = PostgresFixture.CreateContext(database);
        Assert.Equal(newer.SubmissionId, (await db.Submissions.SingleAsync()).SubmissionId);
        db.Add(new Submission { TeamId = newer.TeamId, RoundId = newer.RoundId });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task A_double_submission_with_a_score_stops_the_start_and_loses_nothing()
    {
        var (database, _, _) = await CreateWithDoubleSubmissionAsync(oldIsScored: true);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(database));

        Assert.Contains("IX_Submissions_TeamId_RoundId", failure.ToString());
        await using var db = PostgresFixture.CreateContext(database);
        Assert.Equal((2, 1), (await db.Submissions.CountAsync(), await db.Scores.CountAsync()));
    }

    private static async Task StartAsync(string connectionString)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AdminBootstrap:Enabled"] = "true",
            ["AdminBootstrap:Email"] = "admin@example.test",
            ["AdminBootstrap:Password"] = "Startup-Test-1!"
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddScoped(_ => PostgresFixture.CreateContext(connectionString));
        services.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<ApplicationDbContext>();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        await DbSeeder.SeedRolesAndAdminAsync(scope.ServiceProvider);
    }

    private static async Task AssertFullyMigratedAsync(string connectionString)
    {
        await using var db = PostgresFixture.CreateContext(connectionString);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());

        // A migration file EF cannot discover never shows up as pending, so compare
        // with the classes themselves.
        var classes = typeof(ApplicationDbContext).Assembly.GetTypes()
            .Count(t => t.IsSubclassOf(typeof(Migration)));
        Assert.Equal(classes, (await db.Database.GetAppliedMigrationsAsync()).Count());
    }

    private static Task<List<string>> ReadColumnsAsync(string connectionString) => ReadAsync(connectionString, """
        SELECT c.relname || '.' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod)
               || CASE WHEN a.attnotnull THEN ' not null' ELSE ' null' END AS "Value"
        FROM pg_attribute a
        JOIN pg_class c ON c.oid = a.attrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = 'public' AND c.relkind = 'r' AND a.attnum > 0 AND NOT a.attisdropped
          AND c.relname <> '__EFMigrationsHistory'
        """);

    private static Task<List<string>> ReadUniqueIndexesAsync(string connectionString) => ReadAsync(connectionString, """
        SELECT tablename || ': ' || regexp_replace(indexdef, '^.* USING ', '') AS "Value"
        FROM pg_indexes
        WHERE schemaname = 'public' AND indexdef LIKE 'CREATE UNIQUE%' AND tablename <> '__EFMigrationsHistory'
        """);

    private static async Task<List<string>> ReadAsync(string connectionString, string sql)
    {
        await using var db = PostgresFixture.CreateContext(connectionString);
        var rows = await db.Database.SqlQueryRaw<string>(sql).ToListAsync();
        return rows.Order(StringComparer.Ordinal).ToList();
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var db = PostgresFixture.CreateContext(connectionString);
        await db.Database.ExecuteSqlRawAsync(sql);
    }
}
