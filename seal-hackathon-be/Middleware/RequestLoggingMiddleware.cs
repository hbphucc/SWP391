using System.Diagnostics;
using System.Security.Claims;
using System.Text.RegularExpressions;

namespace SEAL.NET.Middleware
{
    /// <summary>
    /// Gives every request an id, attaches it to everything logged while the request runs,
    /// and writes one line when it finishes. The id goes back in a header and in the body
    /// of a 500, so a user's report leads straight to its log lines.
    /// </summary>
    public sealed partial class RequestLoggingMiddleware(
        RequestDelegate next, ILogger<RequestLoggingMiddleware> logger)
    {
        public const string HeaderName = "X-Request-Id";

        public async Task InvokeAsync(HttpContext context)
        {
            var incoming = context.Request.Headers[HeaderName].ToString();
            context.TraceIdentifier = SafeId().IsMatch(incoming) ? incoming : Guid.NewGuid().ToString("N");
            context.Response.Headers[HeaderName] = context.TraceIdentifier;

            using var scope = logger.BeginScope(new Dictionary<string, object>
            {
                ["RequestId"] = context.TraceIdentifier
            });

            var started = Stopwatch.GetTimestamp();
            try
            {
                await next(context);
            }
            finally
            {
                // The query string is left out: searches put names and emails in it.
                logger.Log(
                    LevelFor(context),
                    "{Method} {Path} responded {StatusCode} in {ElapsedMs} ms (user {UserId})",
                    context.Request.Method,
                    context.Request.Path.Value,
                    context.Response.StatusCode,
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "-");
            }
        }

        private static LogLevel LevelFor(HttpContext context)
        {
            if (context.Response.StatusCode >= StatusCodes.Status500InternalServerError)
                return LogLevel.Warning;

            // Polled around the clock, so a healthy answer is not worth a line.
            return context.Request.Path == "/health" || context.Request.Path == "/metrics"
                ? LogLevel.Debug
                : LogLevel.Information;
        }

        /// <summary>A caller's id is copied into headers and logs, so only plain ones are kept.</summary>
        [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,64}\z")]
        private static partial Regex SafeId();
    }
}
