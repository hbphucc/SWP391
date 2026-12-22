using System.Security.Cryptography;
using System.Text;
using Prometheus;

namespace SEAL.NET.Helpers
{
    public static class MetricsEndpoint
    {
        /// <summary>
        /// Serves request counts and timings for Prometheus. They describe how the service is
        /// used, so the endpoint exists only when <c>Metrics:Token</c> is set, and needs it.
        /// </summary>
        public static void MapProtectedMetrics(this WebApplication app)
        {
            var token = app.Configuration["Metrics:Token"];
            if (string.IsNullOrWhiteSpace(token))
                return;

            var expected = Encoding.UTF8.GetBytes($"Bearer {token}");

            app.MapGet("/metrics", async (HttpContext context) =>
            {
                var actual = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
                if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                context.Response.ContentType = PrometheusConstants.TextContentTypeWithVersionAndEncoding;
                await Metrics.DefaultRegistry.CollectAndExportAsTextAsync(
                    context.Response.Body, context.RequestAborted);
            }).AllowAnonymous().ExcludeFromDescription();
        }
    }
}
