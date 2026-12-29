using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SEAL.NET.Data;
using SEAL.NET.Models.Entities;
using SEAL.NET.Models.Enums;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

/// <summary>
/// Runs what the API runs at startup, against databases in the states it can meet:
/// empty, already set up, and created before migrations were tracked.
/// </summary>
[Collection(PostgresCollection.Name)]
public class DatabaseStartupTests(PostgresFixture postgres)
{
    [Fact]
    public async Task An_empty_database_ends_up_with_the_schema_the_code_expects()
    {
        var actual = await postgres.CreateDatabaseAsync();
        var expected = await postgres.CreateDatabaseAsync();
        await using (var db = PostgresFixture.CreateContext(expected))
            await db.Database.EnsureCreatedAsync();

        await StartAsync(actual);

        Assert.Equal(await ReadColumnsAsync(expected), await ReadColumnsAsync(actual));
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

    [Fact]
    public async Task The_old_password_column_goes_and_the_accounts_stay()
    {
        var database = await postgres.CreateDatabaseAsync();
        await StartAsync(database);
        await using (var db = PostgresFixture.CreateContext(database))
            await db.GetService<IMigrator>().MigrateAsync(BeforePasswordColumnGoes);
        await ExecuteAsync(database, """UPDATE "Users" SET "PlainPassword" = 'left over';""");

        await StartAsync(database);

        Assert.DoesNotContain(await ReadColumnsAsync(database), c => c.Contains("PlainPassword"));
        await using var after = PostgresFixture.CreateContext(database);
        Assert.Equal("admin@example.test", (await after.Users.SingleAsync()).Email);
    }

    private const string BeforePasswordColumnGoes = "20261229150000_AddInvitationJoiningUser";
    private const string BeforeUniqueIndexes = "20260807150248_SyncMentorAssignmentUniqueIndex";
    private const string BeforeJoiningUsers = "20261229120000_AddSubmissionRevision";
    private const string BeforeRevisions = "20261229090000_AddSubmissionAndRoundUniqueIndexes";

    /// <summary>A database as an earlier version left it. The scene is built first, so this runs Down as well.</summary>
    private async Task<string> CreateOldDatabaseAsync(string lastMigration, Action<Competition> build)
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var db = PostgresFixture.CreateContext(database);
        await db.Database.MigrateAsync();
        var competition = new Competition(db);
        build(competition);
        await competition.SaveAsync();
        await db.GetService<IMigrator>().MigrateAsync(lastMigration);
        return database;
    }

    /// <summary>Copies a row and changes some columns, whatever columns the table has by now.</summary>
    private static Task CopyAsync(string database, string table, string changes) => ExecuteAsync(database, $"""
        INSERT INTO "{table}"
        SELECT (jsonb_populate_record(NULL::"{table}", to_jsonb(t) || jsonb_build_object({changes}))).*
        FROM (SELECT * FROM "{table}" LIMIT 1) t;
        """);

    private static string Id(int number) => $"00000000-0000-0000-0000-{number:D12}";

    /// <summary>
    /// One team submitted several times in one round. Each copy is a minute, and what a judge
    /// gave it: "-" nothing, "d" a draft mark, "s" a finalized score.
    /// </summary>
    private async Task<string> CreateWithCopiesAsync(string copies)
    {
        var database = await CreateOldDatabaseAsync(BeforeUniqueIndexes, c =>
        {
            var round = c.AddRound();
            var submission = c.AddSubmission(c.AddTeam(), round);
            c.AddScore(submission, c.AddJudge(round), c.AddCriteria(round, 100, 10), 8);
        });

        foreach (var (copy, number) in copies.Split(' ').Select((copy, i) => (copy, i + 1)))
        {
            await CopyAsync(database, "Submissions",
                $"""'SubmissionId', '{Id(number)}', 'SubmittedAt', '2026-01-01T00:0{copy[0]}:00Z'""");
            if (copy[1] != '-')
                await CopyAsync(database, "Scores",
                    $"""'ScoreId', gen_random_uuid(), 'SubmissionId', '{Id(number)}', 'IsLocked', {(copy[1] == 's' ? "true" : "false")}""");
        }

        // The original only served as the template.
        await ExecuteAsync(database, """
            DELETE FROM "Scores" WHERE "SubmissionId"::text NOT LIKE '00000000-%';
            DELETE FROM "Submissions" WHERE "SubmissionId"::text NOT LIKE '00000000-%';
            """);
        return database;
    }

    [Theory]
    [InlineData("1- 2-", 2)]
    [InlineData("2- 1-", 1)] // the newest, not the last one stored
    [InlineData("1- 1-", 2)] // sent at the same moment: exactly one stays
    [InlineData("1- 2- 3-", 3)]
    [InlineData("1- 2d", 2)]
    [InlineData("1- 2s", 2)]
    [InlineData("1- 2- 3s", 3)]
    public async Task Double_submissions_are_reduced_to_the_newest_when_no_older_one_has_a_score(string copies, int kept)
    {
        var database = await CreateWithCopiesAsync(copies);

        await StartAsync(database);

        await using var db = PostgresFixture.CreateContext(database);
        var submission = await db.Submissions.SingleAsync();
        Assert.Equal(Guid.Parse(Id(kept)), submission.SubmissionId);
        Assert.Equal(copies.Split(' ')[kept - 1].EndsWith('-') ? 0 : 1, await db.Scores.CountAsync());
        db.Add(new Submission { TeamId = submission.TeamId, RoundId = submission.RoundId });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Theory]
    [InlineData("1d 2-", 1)]
    [InlineData("1s 2-", 1)]
    [InlineData("1s 2s", 2)]
    [InlineData("1- 2s 3-", 1)] // the first could go, but nothing is removed unless all is clear
    public async Task An_older_submission_with_a_score_stops_the_start_and_loses_nothing(string copies, int scores)
    {
        var database = await CreateWithCopiesAsync(copies);

        await AssertStartIsRefusedAsync(database, "IX_Submissions_TeamId_RoundId");

        Assert.Equal([$"{copies.Split(' ').Length} {scores}"], await ReadAsync(database, """
            SELECT (SELECT count(*) FROM "Submissions") || ' ' || (SELECT count(*) FROM "Scores") AS "Value"
            """));
    }

    [Fact]
    public async Task Two_rounds_with_the_same_order_stop_the_start_and_bring_everything_back()
    {
        // The double submission is removed and its index created before the rounds are looked at.
        var database = await CreateWithCopiesAsync("1- 2-");
        await CopyAsync(database, "Rounds", $"'RoundId', '{Id(9)}'");

        await AssertStartIsRefusedAsync(database, "IX_Rounds_EventId_RoundOrder");

        Assert.Equal(["2 2"], await ReadAsync(database, """
            SELECT (SELECT count(*) FROM "Submissions") || ' ' || (SELECT count(*) FROM "Rounds") AS "Value"
            """));
    }

    /// <summary>The start fails on this index and leaves the database at the version it had.</summary>
    private static async Task AssertStartIsRefusedAsync(string database, string index)
    {
        var indexes = await ReadUniqueIndexesAsync(database);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(database));

        Assert.Contains(index, failure.ToString());
        Assert.Equal(indexes, await ReadUniqueIndexesAsync(database));
        await using var db = PostgresFixture.CreateContext(database);
        Assert.Equal(BeforeUniqueIndexes, (await db.Database.GetAppliedMigrationsAsync()).Last());
    }

    [Fact]
    public async Task Existing_drafts_stay_valid_only_if_the_project_did_not_change_after_them()
    {
        var submittedAt = DateTime.UtcNow.AddHours(-1);
        var database = await CreateOldDatabaseAsync(BeforeRevisions, c =>
        {
            var round = c.AddRound();
            var submission = c.AddSubmission(c.AddTeam(), round, submittedAt);
            var judge = c.AddJudge(round);
            foreach (var (minutes, isLocked) in new[] { (-1, false), (1, false), (-1, true) })
                c.Add(new Score
                {
                    SubmissionId = submission.SubmissionId, JudgeId = judge.Id, IsLocked = isLocked,
                    CriteriaId = c.AddCriteria(round, 10, 10).CriteriaId, CreatedAt = submittedAt.AddMinutes(minutes)
                });
        });

        await StartAsync(database);

        await using var db = PostgresFixture.CreateContext(database);
        Assert.Equal(1, (await db.Submissions.SingleAsync()).Revision);
        Assert.Equal([(-1, false, 0), (-1, true, 1), (1, false, 1)], (await db.Scores.ToListAsync())
            .Select(s => ((int)Math.Round((s.CreatedAt - submittedAt).TotalMinutes), s.IsLocked, s.SubmissionRevision)).Order());
    }

    [Fact]
    public async Task Existing_join_requests_are_told_apart_from_invitations()
    {
        TeamInvitation invitation = null!;
        ApplicationUser formerLeader = null!, invited = null!, applicant = null!, sameText = null!, stranger = null!, added = null!;
        var database = await CreateOldDatabaseAsync(BeforeJoiningUsers, c =>
        {
            (invited, applicant, sameText, stranger) = (c.AddUser(), c.AddUser(), c.AddUser(), c.AddUser());
            (formerLeader, added) = (c.AddUser(), c.AddUser());
            var team = c.AddTeam();
            void Join(ApplicationUser user, int year) => c.Add(new TeamMember
            {
                TeamId = team.TeamId, UserId = user.Id, Role = "Member", JoinedAt = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });
            Join(formerLeader, 2025); // before the rows below were sent
            Join(added, 2027);
            invitation = c.Invite(team, invited);
        });
        // The invited person had asked to join as well, and before the invitation was sent.
        Task Ask(int id, Guid from, Guid to) => CopyAsync(database, "TeamInvitations", $"""
            'Id', '{Id(id)}', 'InviterUserId', '{from}', 'InviteeUserId', '{to}',
            'Message', 'Request to join your team.', 'CreatedAt', '2026-01-01T00:00:00Z'
            """);
        await Ask(1, invited.Id, invitation.InviterUserId);
        await Ask(2, applicant.Id, formerLeader.Id);
        await Ask(3, formerLeader.Id, sameText.Id); // an invitation with the text of a request
        await Ask(4, stranger.Id, applicant.Id);
        await ExecuteAsync(database, $"""UPDATE "TeamInvitations" SET "Status" = 2 WHERE "Id" = '{Id(4)}'""");
        await Ask(5, stranger.Id, applicant.Id); // nobody in the team, so nothing tells what it was
        await Ask(6, formerLeader.Id, added.Id); // invited, then added directly
        await Ask(7, added.Id, stranger.Id); // asked a leader who has left since, then was added directly

        await StartAsync(database);

        await using var db = PostgresFixture.CreateContext(database);
        Assert.Equal(
            new[]
            {
                (invitation.Id, invited.Id, false, InvitationStatus.Pending),
                (Guid.Parse(Id(1)), invited.Id, true, InvitationStatus.Cancelled),
                (Guid.Parse(Id(2)), applicant.Id, true, InvitationStatus.Pending),
                (Guid.Parse(Id(3)), sameText.Id, false, InvitationStatus.Pending),
                (Guid.Parse(Id(4)), stranger.Id, true, InvitationStatus.Rejected),
                (Guid.Parse(Id(5)), stranger.Id, true, InvitationStatus.Cancelled),
                (Guid.Parse(Id(6)), added.Id, false, InvitationStatus.Cancelled),
                (Guid.Parse(Id(7)), added.Id, true, InvitationStatus.Cancelled)
            }.Order(),
            (await db.TeamInvitations.ToListAsync()).Select(i => (i.Id, i.JoiningUserId, i.IsJoinRequest, i.Status)).Order());
    }

    [Fact]
    public async Task Going_back_to_one_open_join_request_per_team_keeps_the_first()
    {
        var database = await CreateOldDatabaseAsync(BeforeJoiningUsers, c =>
        {
            var team = c.AddTeam();
            c.AskToJoin(team, c.AddUser()).CreatedAt = DateTime.UtcNow.AddHours(-1);
            c.AskToJoin(team, c.AddUser());
        });

        Assert.Equal(["0", "3"], await ReadAsync(database, """
            SELECT "Status"::text AS "Value" FROM "TeamInvitations" ORDER BY "CreatedAt"
            """));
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
