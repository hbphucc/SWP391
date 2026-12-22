using Microsoft.AspNetCore.Identity;

namespace SEAL.NET.Services.Common
{
    public enum ServiceOutcome
    {
        Ok,
        Created,
        BadRequest,
        Unauthorized,
        NotFound,
        Forbidden,
        Conflict,
        ServerError
    }

    /// <summary>
    /// Transport-agnostic result returned by service-layer methods. Controllers translate
    /// it into an <see cref="Microsoft.AspNetCore.Mvc.IActionResult"/>, keeping HTTP
    /// concerns out of the services and business logic out of the controllers.
    /// <para>
    /// The <see cref="Body"/> is the value serialized to the response, so services build
    /// the exact response shape (anonymous object or DTO) the frontend already expects.
    /// Every failure carries an <see cref="ApiError"/>.
    /// </para>
    /// </summary>
    public sealed class ServiceResult
    {
        public ServiceOutcome Outcome { get; }
        public object? Body { get; }

        /// <summary>Action name for a <see cref="ServiceOutcome.Created"/> result's Location header.</summary>
        public string? CreatedAtActionName { get; private init; }

        /// <summary>Route values for a <see cref="ServiceOutcome.Created"/> result's Location header.</summary>
        public object? CreatedRouteValues { get; private init; }

        private ServiceResult(ServiceOutcome outcome, object? body)
        {
            Outcome = outcome;
            Body = body;
        }

        public static ServiceResult Ok(object? body) => new(ServiceOutcome.Ok, body);

        /// <summary>201 Created with a Location header pointing at <paramref name="actionName"/>.</summary>
        public static ServiceResult Created(string actionName, object routeValues, object? body) =>
            new(ServiceOutcome.Created, body)
            {
                CreatedAtActionName = actionName,
                CreatedRouteValues = routeValues
            };

        /// <summary>200 with a simple <c>{ message }</c> body.</summary>
        public static ServiceResult OkMessage(string message) => new(ServiceOutcome.Ok, new { message });

        public static ServiceResult BadRequest(string message, object? details = null) =>
            Fail(ServiceOutcome.BadRequest, "BadRequest", message, details);

        /// <summary>400 listing the account rules ASP.NET Identity says were broken.</summary>
        public static ServiceResult BadRequest(IEnumerable<IdentityError> errors)
        {
            var list = errors.ToList();
            return Fail(
                ServiceOutcome.BadRequest, "ValidationFailed",
                string.Join(" ", list.Select(e => e.Description)),
                list.Select(e => new { e.Code, e.Description }));
        }

        public static ServiceResult Unauthorized(string message) =>
            Fail(ServiceOutcome.Unauthorized, "Unauthorized", message);

        public static ServiceResult NotFound(string message) =>
            Fail(ServiceOutcome.NotFound, "NotFound", message);

        /// <summary>403. The body is filled in later, like every refusal from the framework.</summary>
        public static ServiceResult Forbidden() => new(ServiceOutcome.Forbidden, null);

        /// <summary>409 with its own <paramref name="code"/>, so clients can tell conflicts apart.</summary>
        public static ServiceResult Conflict(string code, string message) =>
            Fail(ServiceOutcome.Conflict, code, message);

        /// <summary>409 when other requests kept changing the same rows until retries ran out.</summary>
        public static ServiceResult ConcurrentUpdate() =>
            Conflict("ConcurrentUpdate", "Could not complete the request due to a concurrent change. Please try again.");

        public static ServiceResult ServerError(string message) =>
            Fail(ServiceOutcome.ServerError, "ServerError", message);

        private static ServiceResult Fail(ServiceOutcome outcome, string code, string message, object? details = null) =>
            new(outcome, new ApiError(code, message, details));
    }
}
