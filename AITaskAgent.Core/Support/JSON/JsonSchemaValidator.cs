using System.Text.Json;

namespace AITaskAgent.Support.JSON;

/// <summary>
/// Simple JSON checks with System.Text.Json; it does not read JSON Schema.
/// </summary>
public sealed class JsonSchemaValidator
{
    /// <summary>
    /// Validates that the root JSON object has every one of <paramref name="requiredProperties"/> (exact, case-sensitive names).
    /// Invalid JSON returns false with the parser's message, and so does valid JSON whose root is not an object when
    /// properties are required.
    /// </summary>
    public static (bool IsValid, string? Error) ValidateRequiredProperties(
        string json,
        params string[] requiredProperties)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (requiredProperties.Length > 0 && root.ValueKind != JsonValueKind.Object)
            {
                return (false, $"The JSON root is {root.ValueKind}, not an object with the required properties.");
            }

            foreach (var prop in requiredProperties)
            {
                if (!root.TryGetProperty(prop, out _))
                {
                    return (false, $"Missing required property: {prop}");
                }
            }

            return (true, null);
        }
        catch (JsonException ex)
        {
            return (false, $"Invalid JSON: {ex.Message}");
        }
    }

    /// <summary>
    /// Validates that the JSON deserializes to <typeparamref name="T"/> with the default System.Text.Json options
    /// (case-sensitive names, unknown properties ignored) and the result is not null.
    /// </summary>
    public static (bool IsValid, string? Error) ValidateStructure<T>(string json)
    {
        try
        {
            T? obj = JsonSerializer.Deserialize<T>(json);
            return obj != null
                ? (true, null)
                : (false, "Deserialization resulted in null");
        }
        catch (JsonException ex)
        {
            return (false, $"Structure validation failed: {ex.Message}");
        }
    }
}

