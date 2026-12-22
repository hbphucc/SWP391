using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using SEAL.NET.Data;
using Testcontainers.PostgreSql;

namespace SEAL.NET.Tests.Support;

/// <summary>
/// One throwaway PostgreSQL server for the whole run. The in-memory provider is no
/// substitute: it has no isolation levels and no unique indexes, which are what
/// several tests are about. Tests share the database and stay apart by creating
/// their own event each time.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container =
        new PostgreSqlBuilder().WithImage("postgres:16-alpine").Build();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>Creates an empty database on the same server and returns its connection string.</summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var name = $"test_{Guid.NewGuid():N}";
        var result = await _container.ExecScriptAsync($"CREATE DATABASE {name};");
        if (result.ExitCode != 0)
            throw new InvalidOperationException(result.Stderr);

        // Unpooled, so these one-off databases do not hold on to server connections.
        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = name,
            Pooling = false
        }.ConnectionString;
    }

    public ApplicationDbContext CreateContext(params IInterceptor[] interceptors) =>
        CreateContext(_container.GetConnectionString(), interceptors);

    /// <summary>A context configured with the same retry policy as Program.cs.</summary>
    public static ApplicationDbContext CreateContext(string connectionString, params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(connectionString, npgsql =>
                npgsql.EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null))
            .AddInterceptors(interceptors)
            .Options;

        return new ApplicationDbContext(options);
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
