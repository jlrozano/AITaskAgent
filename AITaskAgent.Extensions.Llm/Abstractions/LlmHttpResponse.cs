using System.Net;

namespace AITaskAgent.LLM.Abstractions;

/// <summary>
/// Response wrapper that includes HTTP metadata for retry logic.
/// </summary>
public sealed record LlmHttpResponse<TResponse>
{
    /// <summary>
    /// The deserialized body of the response.
    /// </summary>
    public required TResponse Data { get; init; }
    /// <summary>
    /// HTTP status code of the response.
    /// </summary>
    public required HttpStatusCode StatusCode { get; init; }
    /// <summary>
    /// Response headers, by name.
    /// </summary>
    public Dictionary<string, string> Headers { get; init; } = [];
    /// <summary>
    /// True when the status code is 2xx.
    /// </summary>
    public bool IsSuccess { get => (int)StatusCode is >= 200 and < 300; }
}
