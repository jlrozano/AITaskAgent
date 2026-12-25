using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using System.Globalization;

namespace AITaskAgent.LLM.Support;

/// <summary>
/// Static helper methods for LLM operations.
/// </summary>
public static class LlmHelpers
{
    /// <summary>
    /// Extracts the JSON payload of a model response: the first object or array, from its opening <c>{</c>/<c>[</c> to the
    /// bracket that closes it (brackets inside strings do not count), so prose or a second bracketed block after the JSON
    /// is left out. When that payload never closes (a truncated answer) it falls back to the span up to the last
    /// <c>}</c>/<c>]</c>, and without any bracket to removing markdown fences (<c>```json ... ```</c>).
    /// </summary>
    public static string CleanJsonResponse(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return content;
        }

        string cleaned = content.Trim();

        int start = cleaned.IndexOfAny(['{', '[']);
        if (start >= 0)
        {
            int close = MatchingBracket(cleaned, start);
            if (close > start)
            {
                return cleaned.Substring(start, close - start + 1);
            }

            int end = cleaned.LastIndexOfAny(['}', ']']);
            if (end > start)
            {
                return cleaned.Substring(start, end - start + 1);
            }
        }

        // Fallback to markdown cleaning if markers not found (unlikely for valid JSON)
        if (cleaned.StartsWith("```json", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[7..];
        }
        else if (cleaned.StartsWith("```"))
        {
            cleaned = cleaned[3..];
        }

        if (cleaned.EndsWith("```"))
        {
            cleaned = cleaned[..^3];
        }

        return cleaned.Trim();
    }

    /// <summary>
    /// Index of the bracket that closes the one at <paramref name="start"/>, skipping brackets inside JSON strings; -1 when
    /// the text ends first or a closing bracket of the other kind shows up before it.
    /// </summary>
    private static int MatchingBracket(string text, int start)
    {
        Stack<char> open = new();
        bool inString = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{' or '[':
                    open.Push(c);
                    break;
                case '}' or ']':
                    if (open.Count == 0 || open.Pop() != (c == '}' ? '{' : '['))
                    {
                        return -1;
                    }
                    if (open.Count == 0)
                    {
                        return i;
                    }
                    break;
            }
        }

        return -1;
    }

    /// <summary>
    /// Creates a normalized key for a tool call that is independent of the order of the top-level JSON properties
    /// (nested objects keep their order). This ensures {"a":1,"b":2} and {"b":2,"a":1} are treated as equal.
    /// Arguments that are not a JSON object are used as they are.
    /// </summary>
    public static string NormalizeToolCallKey(ToolCall toolCall)
    {
        string functionName = toolCall.Name;
        string argsString = toolCall.Arguments;

        try
        {
            JObject args = JObject.Parse(argsString);
            if (args != null)
            {
                // Sort properties alphabetically for consistent comparison
                string normalizedArgs = JsonConvert.SerializeObject(
                    args.Properties()
                        .OrderBy(p => p.Name)
                        .ToDictionary(p => p.Name, p => p.Value));

                return $"{functionName}:{normalizedArgs}";
            }
        }
        catch (JsonException)
        {
            // If parsing fails, use raw string
        }

        return $"{functionName}:{argsString}";
    }

    /// <summary>
    /// Injects JSON schema into the system prompt using
    /// <see cref="LlmPromptTemplates.DefaultSystemPromptSchemaTemplate"/>, appended to <paramref name="existingPrompt"/>.
    /// The schema includes descriptions, validations, and all metadata.
    /// </summary>
    public static string InjectSchemaInSystemPrompt(string? existingPrompt, JsonSchema schema)
    {
        string schemaJson = schema.ToJson();
        string schemaInstruction = LlmPromptTemplates.FormatSystemPrompt(schemaJson);

        return string.IsNullOrEmpty(existingPrompt)
            ? schemaInstruction.Trim()
            : existingPrompt + schemaInstruction;
    }

    /// <summary>
    /// Injects JSON schema into the user message using
    /// <see cref="LlmPromptTemplates.DefaultUserMessageSchemaTemplate"/>.
    /// The schema includes descriptions, validations, and all metadata.
    /// </summary>
    public static string InjectSchemaInUserMessage(string message, JsonSchema schema)
    {
        string schemaJson = schema.ToJson();
        return LlmPromptTemplates.FormatUserMessage(message, schemaJson);
    }

    /// <summary>
    /// Truncates content for error messages to avoid overwhelming the LLM.
    /// </summary>
    public static string TruncateForError(string content, int maxLength = 500)
    {
        return string.IsNullOrEmpty(content)
            ? "(empty response)"
            : content.Length <= maxLength ? content : string.Concat(content.AsSpan(0, maxLength), "\n... (truncated)");
    }

    /// <summary>
    /// Converts a string value to the specified target type.
    /// Supports primitives, enums, DateTime, Guid, and types with string constructors.
    /// Numbers and dates are read with the invariant culture: a model writes <c>0.85</c> whatever the culture of the
    /// host, and under es-ES the current culture would read it as 85.
    /// </summary>
    public static object ConvertOrThrow(string value, Type targetType)
    {
        if (targetType == typeof(string))
        {
            return value;
        }

        // Nullable<T> → use underlying type
        var underlying = Nullable.GetUnderlyingType(targetType);
        if (underlying != null)
        {
            targetType = underlying;
        }

        // Handle common types explicitly for better performance
        if (targetType == typeof(int))
        {
            return int.Parse(value.Trim(), CultureInfo.InvariantCulture);
        }

        if (targetType == typeof(long))
        {
            return long.Parse(value.Trim(), CultureInfo.InvariantCulture);
        }

        if (targetType == typeof(double))
        {
            return double.Parse(value.Trim(), CultureInfo.InvariantCulture);
        }

        if (targetType == typeof(decimal))
        {
            return decimal.Parse(value.Trim(), CultureInfo.InvariantCulture);
        }

        if (targetType == typeof(bool))
        {
            return bool.Parse(value.Trim());
        }

        if (targetType == typeof(DateTime))
        {
            return DateTime.Parse(value.Trim(), CultureInfo.InvariantCulture);
        }

        if (targetType == typeof(Guid))
        {
            return Guid.Parse(value.Trim());
        }

        // Enums
        if (targetType.IsEnum)
        {
            return Enum.Parse(targetType, value.Trim(), ignoreCase: true);
        }

        // Types with string constructor
        var ctor = targetType.GetConstructor([typeof(string)]);
        return ctor != null
            ? ctor.Invoke([value])
            : throw new InvalidOperationException(
            $"Cannot convert string '{LlmHelpers.TruncateForError(value, 100)}' to type {targetType.Name}");
    }

    /// <summary>
    /// Converts a string value to the specified type T.
    /// </summary>
    public static T ConvertOrThrow<T>(string value)
    {
        return (T)ConvertOrThrow(value, typeof(T));
    }
}

