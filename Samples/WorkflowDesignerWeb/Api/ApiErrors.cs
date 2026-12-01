using System.Text.Json.Serialization;

namespace WorkflowDesignerWeb.Api;

/// <summary>
/// Error body of the API (architecture §6): <c>{ "error": "message" }</c>, plus <c>errors</c> on a 422 (located
/// workflow errors or configuration messages), a machine-readable <c>code</c> where the client has to tell cases apart
/// (packages, §12 of the architecture) and any extra fields of that code (<c>entry</c>, <c>conflict</c>, <c>savedAt</c>...).
/// </summary>
public sealed record ApiError(
    string Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Errors = null)
{
    [JsonIgnore]
    public int Status { get; init; } = StatusCodes.Status400BadRequest;

    /// <summary>Stable identifier of the case (<c>untrusted_package</c>, <c>conflict</c>, <c>read_only</c>...).</summary>
    public string? Code { get; init; }

    /// <summary>More fields of the error, written at the top level of the body (names already in camelCase).</summary>
    [JsonExtensionData]
    public Dictionary<string, object?>? Extra { get; init; }

    public IResult ToResult() => Results.Json(this, statusCode: Status);
}

/// <summary>Builders of the API's errors.</summary>
public static class ApiErrors
{
    public static ApiError BadRequest(string message) => new(message);

    public static ApiError NotFound(string message) => new(message) { Status = StatusCodes.Status404NotFound };

    public static ApiError Conflict(string message) => new(message) { Status = StatusCodes.Status409Conflict };

    public static ApiError Unprocessable(string message, object? errors = null) =>
        new(message, errors) { Status = StatusCodes.Status422UnprocessableEntity };

    public static ApiError CrossSite() =>
        new("Request rejected: it comes from another web site (Sec-Fetch-Site).") { Status = StatusCodes.Status403Forbidden };

    public static ApiError TooLarge(string? message = null) =>
        new(message ?? "The request body exceeds the maximum size.") { Status = StatusCodes.Status413PayloadTooLarge };

    /// <summary>410: the route was replaced; <paramref name="replacement"/> is the new one.</summary>
    public static ApiError Gone(string message, string replacement) =>
        new(message) { Status = StatusCodes.Status410Gone, Code = "gone", Extra = new() { ["replacement"] = replacement } };

    /// <summary>423: something the request needs is locked (a package held by another process, the master password).</summary>
    public static ApiError Locked(string message, string code, Dictionary<string, object?>? extra = null) =>
        new(message) { Status = StatusCodes.Status423Locked, Code = code, Extra = extra };

    public static ApiError NotImplemented(string message) =>
        new(message) { Status = StatusCodes.Status501NotImplemented, Code = "not_implemented" };
}
