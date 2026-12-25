using NJsonSchema;

namespace AITaskAgent.LLM.Support;

/// <summary>
/// Response format configuration for LLM outputs.
/// </summary>
public sealed record ResponseFormatOptions
{
    /// <summary>
    /// Format type: <see cref="ResponseFormatType.Text"/> (default) for plain text, or
    /// <see cref="ResponseFormatType.JsonObject"/> for JSON (with <c>JsonSchema</c> set, structured output
    /// against that schema; without it, JSON mode).
    /// </summary>
    public ResponseFormatType Type { get; init; } = ResponseFormatType.Text;

    /// <summary>
    /// JSON schema for structured outputs (only used when <c>Type</c> is
    /// <see cref="ResponseFormatType.JsonObject"/>). Null asks for JSON without a schema.
    /// </summary>
    public JsonSchema? JsonSchema { get; init; }

}

/// <summary>
/// Output format requested from the model.
/// </summary>
public enum ResponseFormatType
{
    /// <summary>
    /// Plain text.
    /// </summary>
    Text,
    /// <summary>
    /// A JSON object.
    /// </summary>
    JsonObject
}

