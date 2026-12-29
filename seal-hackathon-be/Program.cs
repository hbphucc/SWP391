using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Npgsql;
using Prometheus;
using SEAL.NET.Data;
using SEAL.NET.Helpers;
using SEAL.NET.Middleware;
using SEAL.NET.Models.Entities;
using SEAL.NET.Repositories.Implementations;
using SEAL.NET.Repositories.Interfaces;
using SEAL.NET.Services.Common;
using SEAL.NET.Services.Implementations;
using SEAL.NET.Services.Interfaces;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using System.Security.Claims;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// One JSON object per line, so the host's log search can filter on fields.
if (!builder.Environment.IsDevelopment())
{
    builder.Logging.ClearProviders();
    builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);
}

// The framework's own request lines include the query string, and searches put names and
// emails there. RequestLoggingMiddleware writes a line without it.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);

// The requests, the database and the process, not every counter the runtime offers.
Metrics.SuppressDefaultMetrics(new SuppressDefaultMetricOptions { SuppressEventCounters = true });
Metrics.ConfigureMeterAdapter(options =>
{
    options.InstrumentFilterPredicate = instrument => instrument.Meter.Name == "Npgsql";
    options.ResolveHistogramBuckets = _ => Histogram.ExponentialBuckets(0.001, 2, 15); // 1 ms to 16 s
});

var connectionString =
    builder.Configuration.GetConnectionString("DefaultConnection")
    ?? builder.Configuration["DATABASE_URL"]
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' or 'DATABASE_URL' not found.");

connectionString = BuildNpgsqlConnectionString(connectionString, builder.Configuration);

var jwtKey = builder.Configuration["Jwt:Key"];
if (builder.Environment.IsProduction() &&
    (string.IsNullOrWhiteSpace(jwtKey) ||
     jwtKey.Length < 32 ||
     jwtKey.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase)))
{
    throw new InvalidOperationException(
        "Jwt:Key is missing, shorter than 32 characters, or still set to the default placeholder. " +
        "Configure a secure Jwt:Key via user secrets or environment variables before running in Production.");
}

// Named, because metrics carry the name, and without one that is the host and the user.
builder.Services.AddSingleton(_ => new NpgsqlDataSourceBuilder(connectionString) { Name = "seal" }.Build());
builder.Services.AddDbContext<ApplicationDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlDataSource>(), npgsqlOptions =>
    {
        npgsqlOptions.CommandTimeout(20);

        // The database is a Supabase pooler reached over the internet, so a dropped
        // connection or a DNS blip is a normal event rather than a bug. Npgsql knows
        // which failures are transient; without this every one of them surfaced as a
        // request error, and at startup a single blip killed the process outright.
        npgsqlOptions.EnableRetryOnFailure(
            maxRetryCount: 3,
            maxRetryDelay: TimeSpan.FromSeconds(5),
            errorCodesToAdd: null);
    }));

// Without this the key ring lands on the container filesystem and dies with the
// container, taking every outstanding password-reset link with it. The application
// name is part of how keys are matched, so it must never change — renaming it
// would strand the existing keys exactly as the old filesystem storage did.
builder.Services.AddDataProtection()
    .PersistKeysToDbContext<ApplicationDbContext>()
    .SetApplicationName("SEAL.Hackathon");


builder.Services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
{
    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
})
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddDefaultTokenProviders();


builder.Services.AddScoped<ITeamRepository, TeamRepository>();
builder.Services.AddScoped<IScoreRepository, ScoreRepository>();
builder.Services.AddScoped<IEventRepository, EventRepository>();


builder.Services.AddScoped<IEventService, EventService>();
builder.Services.AddScoped<ITeamService, TeamService>();
builder.Services.AddScoped<ITeamQueryService, TeamQueryService>();
builder.Services.AddScoped<ITeamJoiningService, TeamJoiningService>();
builder.Services.AddScoped<IKickRequestService, KickRequestService>();
builder.Services.AddScoped<IScoreService, ScoreService>();
builder.Services.AddScoped<IRankingService, RankingService>();
builder.Services.AddScoped<IAnalyticsService, AnalyticsService>();
builder.Services.AddScoped<ICategoryService, CategoryService>();
builder.Services.AddScoped<ITrackService, TrackService>();
builder.Services.AddScoped<ICriteriaService, CriteriaService>();
builder.Services.AddScoped<IRoundService, RoundService>();
builder.Services.AddScoped<IPrizeService, PrizeService>();
builder.Services.AddScoped<IJudgeAssignmentService, JudgeAssignmentService>();
builder.Services.AddScoped<IJudgeDashboardService, JudgeDashboardService>();
builder.Services.AddScoped<INotificationInboxService, NotificationInboxService>();
builder.Services.AddScoped<IAuditLogQueryService, AuditLogQueryService>();
builder.Services.AddScoped<IMentorService, MentorService>();
builder.Services.AddScoped<IRoundStaffService, RoundStaffService>();
builder.Services.AddScoped<IMentorAdminService, MentorAdminService>();
builder.Services.AddScoped<IDocumentService, DocumentService>();
builder.Services.AddScoped<ITeamChatService, TeamChatService>();
builder.Services.AddScoped<ISubmissionService, SubmissionService>();
builder.Services.AddScoped<IMatchmakingService, MatchmakingService>();
builder.Services.AddScoped<IAdminUserService, AdminUserService>();
builder.Services.AddScoped<IAdminTeamService, AdminTeamService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IPasswordResetService, PasswordResetService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<IAuditLogService, AuditLogService>();
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<AuthTokenValidationCache>();


builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            if (string.IsNullOrWhiteSpace(context.Token) &&
                context.Request.Cookies.TryGetValue("seal_token", out var token))
            {
                context.Token = token;
            }

            return Task.CompletedTask;
        },

        OnTokenValidated = async context =>
        {
            var userManager = context.HttpContext.RequestServices
                .GetRequiredService<UserManager<ApplicationUser>>();
            var authTokenCache = context.HttpContext.RequestServices
                .GetRequiredService<AuthTokenValidationCache>();

            var principal = context.Principal;
            var userId = principal?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(userId) || !Guid.TryParse(userId, out _))
            {
                context.Fail("Invalid authentication token.");
                return;
            }

            var stampClaimType = userManager.Options.ClaimsIdentity.SecurityStampClaimType;
            var tokenStamp = principal?.FindFirstValue(stampClaimType);
            if (string.IsNullOrWhiteSpace(tokenStamp))
            {
                context.Fail("Session token is missing required security information.");
                return;
            }

            var validationError = await authTokenCache.ValidateAsync(userId, tokenStamp, userManager);
            if (validationError != null)
            {
                context.Fail(validationError);
                return;
            }
        }
    };
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = builder.Configuration["Jwt:Issuer"],
        ValidAudience = builder.Configuration["Jwt:Audience"],
        IssuerSigningKey = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"]!)
        )
    };
});

// Only the endpoints a stranger can reach are limited: signing in, registering,
// and the password-reset pair, which sends mail to an address the caller chose.
// Everything else already needs a valid cookie, and a limit there would punish
// the chat panel and the judging queue, both of which poll.
//
// Partitioned by client IP. Behind Render's proxy that is the forwarded address,
// which UseForwardedHeaders has already resolved by the time this runs.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy(RateLimitPolicies.Auth, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                // Room for a few typos and a retry, not for guessing passwords.
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    options.OnRejected = async (context, cancellationToken) =>
    {
        await context.HttpContext.Response.WriteAsJsonAsync(
            new ApiError("TooManyRequests", "Too many attempts. Wait a minute and try again."),
            cancellationToken);
    };
});

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins(
                builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
                ?? new[] { "http://localhost:3000", "http://localhost:3001", "http://localhost:5173" }
            )
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
    {
        // Leaves empty 4xx responses empty, so UseStatusCodePages below gives them the
        // same body as everything else.
        options.SuppressMapClientErrors = true;
        options.InvalidModelStateResponseFactory = context =>
        {
            var errors = context.ModelState
                .Where(entry => entry.Value!.Errors.Count > 0)
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value!.Errors.Select(e => e.ErrorMessage).ToArray());

            return new BadRequestObjectResult(new ApiError(
                "ValidationFailed", string.Join(" ", errors.Values.SelectMany(m => m)), errors));
        };
    })
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("CookieAuth", new OpenApiSecurityScheme
    {
        Name = "seal_token",
        Type = SecuritySchemeType.ApiKey,
        In = ParameterLocation.Cookie,
        Description = "Authentication uses the HttpOnly seal_token cookie set by POST /api/auth/login. Browser clients do not read or store the token."
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "CookieAuth"
                }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

app.UseMiddleware<RequestLoggingMiddleware>();

// Outside the handler below, so a failed request is counted as the 500 it becomes.
app.UseHttpMetrics();

app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // The browser left before the answer was ready. Nothing failed.
        context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
    }
    catch (Exception ex)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("UnhandledException");
        logger.LogError(ex, "Unhandled exception while processing {Method} {Path}",
            context.Request.Method, context.Request.Path);

        if (context.Response.HasStarted)
            throw;

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;

        await context.Response.WriteAsJsonAsync(ApiError.FromStatus(context.Response.StatusCode) with
        {
            Details = app.Environment.IsDevelopment() ? ex.ToString() : null,
            TraceId = context.TraceIdentifier
        });
    }
});

// Refusals that come without a body: not signed in, wrong role, unknown route.
app.UseStatusCodePages(context =>
{
    var response = context.HttpContext.Response;
    return response.WriteAsJsonAsync(ApiError.FromStatus(response.StatusCode));
});

using (var scope = app.Services.CreateScope())
{
    await SeedDatabaseOnStartupAsync(app, scope.ServiceProvider);
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseForwardedHeaders();
app.UseHttpsRedirection();

app.UseCors("AllowFrontend");

app.UseMiddleware<CsrfOriginValidationMiddleware>();

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", async (ApplicationDbContext dbContext, ILoggerFactory loggerFactory) =>
{
    var logger = loggerFactory.CreateLogger("HealthCheck");
    try
    {
        var canConnect = await dbContext.Database.CanConnectAsync();
        return canConnect
            ? Results.Ok(new { status = "Healthy", database = "Healthy" })
            : Results.Json(new { status = "Unhealthy", database = "Unhealthy" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Health check failed.");
        return Results.Json(new { status = "Unhealthy", database = "Unhealthy" },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).AllowAnonymous();

app.MapProtectedMetrics();
app.MapControllers();

app.Run();

static string BuildNpgsqlConnectionString(string connectionString, IConfiguration configuration)
{
    var builder = new NpgsqlConnectionStringBuilder(connectionString)
    {
        Pooling = true,
        MinPoolSize = 0,
        MaxPoolSize = configuration.GetValue<int?>("Database:MaxPoolSize") ?? 5,
        Timeout = configuration.GetValue<int?>("Database:TimeoutSeconds") ?? 15,
        CommandTimeout = configuration.GetValue<int?>("Database:CommandTimeoutSeconds") ?? 20,
        ConnectionIdleLifetime = configuration.GetValue<int?>("Database:ConnectionIdleLifetimeSeconds") ?? 10,
        ConnectionPruningInterval = configuration.GetValue<int?>("Database:ConnectionPruningIntervalSeconds") ?? 5
    };

    return builder.ConnectionString;
}

static async Task SeedDatabaseOnStartupAsync(WebApplication app, IServiceProvider serviceProvider)
{
    var logger = serviceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseSeeder");
    var delays = new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) };

    for (var attempt = 0; attempt <= delays.Length; attempt++)
    {
        try
        {
            await DbSeeder.SeedRolesAndAdminAsync(serviceProvider);
            if (app.Configuration.GetValue<bool>("DemoData:Enabled"))
            {
                await ActivatorUtilities.CreateInstance<DemoSeeder>(serviceProvider)
                    .SeedAsync(app.Configuration["DemoData:Password"]);
            }
            return;
        }
        catch (PostgresException ex) when (IsSupabasePoolLimit(ex) && attempt < delays.Length)
        {
            logger.LogWarning(
                ex,
                "Supabase connection pool is full while seeding database. Retrying in {DelaySeconds}s.",
                delays[attempt].TotalSeconds);
            await Task.Delay(delays[attempt]);
        }
        catch (PostgresException ex) when (IsSupabasePoolLimit(ex) && app.Environment.IsDevelopment())
        {
            logger.LogWarning(
                ex,
                "Supabase connection pool stayed full after retries. Skipping startup seed in Development.");
            return;
        }
        // A DNS hiccup or a dropped socket on the way to Supabase used to end the
        // process here. EF's retrying strategy does not cover it: a failed lookup
        // surfaces as a bare SocketException, and the detector only recognises
        // NpgsqlException and TimeoutException, so this loop has to catch it.
        catch (Exception ex) when (IsTransientNetworkFailure(ex) && attempt < delays.Length)
        {
            logger.LogWarning(
                ex,
                "Could not reach the database while seeding. Retrying in {DelaySeconds}s.",
                delays[attempt].TotalSeconds);
            await Task.Delay(delays[attempt]);
        }
        catch (Exception ex) when (IsTransientNetworkFailure(ex) && app.Environment.IsDevelopment())
        {
            logger.LogWarning(
                ex,
                "Database stayed unreachable after retries. Skipping startup seed in Development.");
            return;
        }
    }
}

static bool IsSupabasePoolLimit(PostgresException ex)
{
    return ex.MessageText.Contains("MAXCONNSESSION", StringComparison.OrdinalIgnoreCase)
        || ex.MessageText.Contains("max clients", StringComparison.OrdinalIgnoreCase);
}

// Reaching the database means DNS, TCP and TLS, and any of the three can fail for a
// moment without anything being wrong. Outside Development an exhausted retry means
// the process still dies, which is the honest signal that the database is gone.
static bool IsTransientNetworkFailure(Exception ex)
{
    for (Exception? inner = ex; inner != null; inner = inner.InnerException)
    {
        if (inner is SocketException or IOException or TimeoutException)
            return true;
        if (inner is NpgsqlException { IsTransient: true })
            return true;
    }
    return false;
}

/// <summary>Lets the tests start the real application.</summary>
public partial class Program;
