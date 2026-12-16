using System.Text.Json;
using System.Text.Json.Nodes;

namespace AITaskAgent.LLM.AspNetCore;

internal static class JsonUtil
{
    /// <summary>The actual key of <paramref name="obj"/> that equals <paramref name="name"/> ignoring case.</summary>
    public static string? FindKey(JsonObject? obj, string name)
        => obj?.Select(p => p.Key).FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Every actual key of <paramref name="obj"/> that equals <paramref name="name"/> ignoring case ("ApiKey" and "apiKey" may coexist).</summary>
    public static string[] FindKeys(JsonObject? obj, string name)
        => obj == null ? [] : [.. obj.Select(p => p.Key).Where(k => k.Equals(name, StringComparison.OrdinalIgnoreCase))];

    public static JsonNode? Get(JsonObject? obj, string name) => FindKey(obj, name) is { } key ? obj![key] : null;

    public static JsonObject? GetObject(JsonObject? obj, string name) => Get(obj, name) as JsonObject;

    /// <summary>The text under <paramref name="name"/>, or null when absent or not text.</summary>
    public static string? GetString(JsonObject? obj, string name)
        => Get(obj, name) is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    public static bool HasValue(JsonNode? node)
        => node != null && !(node is JsonValue v && v.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(v.GetValue<string>()));

    /// <summary>True for a text that is a single <c>${VARIABLE}</c> reference.</summary>
    public static bool IsVariable(JsonNode? node)
        => node is JsonValue v && v.GetValueKind() == JsonValueKind.String && VariableRegex.IsMatch(v.GetValue<string>().Trim());

    private static readonly System.Text.RegularExpressions.Regex VariableRegex = new(@"^\$\{\w+\}$");
}
