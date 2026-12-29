using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using SEAL.NET.Services.Interfaces;
using SEAL.NET.Tests.Support;

namespace SEAL.NET.Tests.Integration;

/// <summary>What whoever runs the service relies on: request ids, log lines and metrics.</summary>
[Collection(PostgresCollection.Name)]
public sealed class OperationsTests(PostgresFixture postgres)
{
    private const string Header = "X-Request-Id";

    private async Task<ApiFactory> StartAsync(Action<IWebHostBuilder>? configure = null) =>
        new(await postgres.CreateDatabaseAsync(), configure);

    [Theory]
    [InlineData("abc-123", true)]
    [InlineData("has spaces", false)]
    [InlineData("<script>", false)]
    public async Task Request_id_is_kept_only_when_plain(string sent, bool kept)
    {
        await using var api = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.TryAddWithoutValidation(Header, sent);

        var response = await api.CreateBrowser().SendAsync(request);

        var returned = Assert.Single(response.Headers.GetValues(Header));
        Assert.NotEmpty(returned);
        Assert.Equal(kept, returned == sent);
    }

    [Fact]
    public async Task Unexpected_failure_hides_the_cause_but_can_be_found_in_the_logs()
    {
        var logs = new LogCollector();
        await using var api = await StartAsync(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            services.AddScoped<IAuthService>(_ => throw new InvalidOperationException("internal detail"));
        }));

        var response = await api.CreateBrowser().PostAsJsonAsync(
            "/api/auth/login", new { email = "a@test.local", password = "x" });

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("internal detail", text);
        var id = JsonDocument.Parse(text).RootElement.GetProperty("traceId").GetString();
        Assert.Equal(response.Headers.GetValues(Header).Single(), id);
        Assert.Contains(logs.Lines, l => l.Contains("Unhandled exception") && l.Contains(id!));
        Assert.Contains(logs.Lines, l => l.Contains("POST /api/auth/login responded 500") && l.Contains(id!));
    }

    [Fact]
    public async Task Logs_record_the_request_without_its_query_string()
    {
        var logs = new LogCollector();
        await using var api = await StartAsync(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(logs)));
        var (admin, adminId) = await api.SignInAsync("Admin");

        (await admin.GetAsync("/api/admin/users?search=someone@private.example")).EnsureSuccessStatusCode();

        Assert.Contains(logs.Lines, l => l.Contains("GET /api/admin/users responded 200") && l.Contains($"{adminId}"));
        Assert.DoesNotContain(logs.Lines, l => l.Contains("private.example"));
    }

    [Fact]
    public async Task Metrics_need_the_token_and_count_by_route()
    {
        await using var api = await StartAsync(builder => builder.UseSetting("Metrics:Token", "scrape-me"));
        var client = api.CreateBrowser();
        await client.GetAsync($"/api/documents/{Guid.Empty}/download");

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/metrics")).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "scrape-me");
        var metrics = await client.GetStringAsync("/metrics");
        Assert.Contains("http_request_duration_seconds_count{code=\"401\"", metrics);
        Assert.Contains("/{id:guid}/download", metrics);
        Assert.DoesNotContain($"{Guid.Empty}", metrics);
    }

    [Fact]
    public async Task Metrics_show_the_database_without_saying_where_it_is()
    {
        var address = await postgres.CreateDatabaseAsync();
        await using var api = new ApiFactory(address, builder => builder.UseSetting("Metrics:Token", "scrape-me"));
        var client = api.CreateBrowser();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "scrape-me");
        await client.GetStringAsync("/metrics"); // listening starts with the first one
        (await client.GetAsync("/api/events")).EnsureSuccessStatusCode();

        var metrics = await client.GetStringAsync("/metrics");

        var database = metrics.Split('\n').Where(line => line.Contains("db_client") && !line.StartsWith('#')).ToList();
        foreach (var name in new[] { "commands_duration_bucket", "connections_usage", "connections_max" })
            Assert.Contains(database, line => line.Contains(name) && line.Contains("pool_name=\"seal\""));
        // The other tests' own connections are counted too, so look for this database only.
        Assert.DoesNotContain(new NpgsqlConnectionStringBuilder(address).Database!, metrics);
    }

    [Fact]
    public async Task Metrics_are_off_without_a_token()
    {
        await using var api = await StartAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await api.CreateBrowser().GetAsync("/metrics")).StatusCode);
    }

    /// <summary>Keeps each line together with the scopes around it.</summary>
    private sealed class LogCollector : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

        public ConcurrentQueue<string> Lines { get; } = new();

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void Dispose() { }

        private sealed class Logger(LogCollector owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var line = formatter(state, exception);
                owner._scopes.ForEachScope((scope, _) =>
                {
                    if (scope is IEnumerable<KeyValuePair<string, object>> pairs)
                        line += " " + string.Join(" ", pairs.Select(p => $"{p.Key}={p.Value}"));
                }, 0);
                owner.Lines.Enqueue(line);
            }
        }
    }
}
