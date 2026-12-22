using System.Text.Json.Serialization;

namespace SEAL.NET.Services.Common
{
    /// <summary>
    /// The one body every failed request returns. <see cref="Code"/> is stable and meant
    /// for client code; <see cref="Message"/> is meant for people and may be reworded.
    /// </summary>
    public sealed record ApiError(
        string Code,
        string Message,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Details = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TraceId = null)
    {
        /// <summary>For responses the framework rejects before any of our code runs.</summary>
        public static ApiError FromStatus(int statusCode) => statusCode switch
        {
            StatusCodes.Status401Unauthorized => new("Unauthorized", "Please sign in to continue."),
            StatusCodes.Status403Forbidden => new("Forbidden", "You do not have permission to do this."),
            StatusCodes.Status404NotFound => new("NotFound", "The requested resource was not found."),
            StatusCodes.Status405MethodNotAllowed => new("MethodNotAllowed", "This action is not supported here."),
            StatusCodes.Status413PayloadTooLarge => new("PayloadTooLarge", "The file or request is too large."),
            StatusCodes.Status415UnsupportedMediaType => new("UnsupportedMediaType", "This content type is not supported."),
            >= 500 => new("ServerError", "An unexpected error occurred. Please contact support."),
            _ => new("BadRequest", "The request could not be processed.")
        };
    }
}
