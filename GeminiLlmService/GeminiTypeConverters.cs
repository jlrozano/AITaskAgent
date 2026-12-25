using AITaskAgent.LLM.Models;
using Google.GenAI.Types;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using STJ = System.Text.Json;

namespace GeminiLlmService;

/// <summary>
/// Type converters between framework-agnostic models and Gemini-specific types.
/// Implements smart conversion: reuse native objects when provider matches, convert otherwise.
/// </summary>
internal static class GeminiTypeConverters
{
    private const string ProviderName = "Gemini";

    #region Message Conversions

    /// <summary>
    /// Converts a conversation, giving each tool result the name of the function it answers. A framework tool message
    /// carries only the call id (<c>AddToolMessage</c>), and Gemini matches a <c>functionResponse</c> to its call by
    /// name: the id went out as the name, which no declared function has.
    /// </summary>
    public static List<Content> ToGeminiContents(IEnumerable<Message> messages)
    {
        Dictionary<string, string> namesById = new(StringComparer.Ordinal);
        List<Content> contents = [];
        foreach (var message in messages)
        {
            foreach (var call in message.ToolCalls ?? [])
            {
                if (!string.IsNullOrEmpty(call.Id) && !string.IsNullOrEmpty(call.Name))
                {
                    namesById[call.Id] = call.Name;
                }
            }

            contents.Add(message.ToGeminiContent(namesById));
        }

        return contents;
    }

    /// <summary>
    /// Converts framework Message to Gemini Content.
    /// Reuses native object if it came from Gemini.
    /// </summary>
    public static Content ToGeminiContent(this Message message) => message.ToGeminiContent(null);

    /// <param name="message">The message.</param>
    /// <param name="functionNames">Function name of each tool call id seen earlier in the conversation.</param>
    private static Content ToGeminiContent(this Message message, IReadOnlyDictionary<string, string>? functionNames)
    {
        // OPTIMIZATION: Reuse native if same provider
        if (message.Native?.Provider == ProviderName &&
            message.Native.Value is Content nativeContent)
        {
            return nativeContent;
        }

        // Map framework roles to Gemini roles
        var role = message.Role switch
        {
            "user" => "user",
            "assistant" => "model",
            "tool" => "function",
            "system" => "user", // System handled separately via SystemInstruction
            _ => "user"
        };

        var parts = new List<Part>();

        // Add text content
        if (!string.IsNullOrEmpty(message.Content))
        {
            parts.Add(new Part { Text = message.Content });
        }

        // Add attachments (images, PDFs) as inline data
        if (message.Attachments is { Count: > 0 })
        {
            foreach (var attachment in message.Attachments)
            {
                parts.Add(new Part
                {
                    InlineData = new Blob
                    {
                        MimeType = attachment.MediaType,
                        Data = Convert.FromBase64String(attachment.DataBase64)
                    }
                });
            }
        }

        // Add tool calls if present (for assistant messages)
        if (message.ToolCalls != null)
        {
            foreach (var toolCall in message.ToolCalls)
            {
                var argsDict = ToPlainArgs(toolCall.Arguments);

                parts.Add(new Part
                {
                    FunctionCall = new FunctionCall
                    {
                        Name = toolCall.Name,
                        Args = argsDict
                    },
                    // Gemini 3 rejects a functionCall echoed back without its thoughtSignature.
                    // It is carried on the native Part captured when the call was streamed.
                    ThoughtSignature = ExtractThoughtSignature(toolCall)
                });
            }
        }

        // Handle tool response messages
        if (message.Role == "tool" && !string.IsNullOrEmpty(message.ToolCallId))
        {
            return new Content
            {
                Role = "function",
                Parts =
                [
                    new Part
                    {
                        FunctionResponse = new FunctionResponse
                        {
                            Name = message.Name
                                ?? (functionNames != null && functionNames.TryGetValue(message.ToolCallId, out var function) ? function : null)
                                ?? message.ToolCallId,
                            Response = new Dictionary<string, object> { ["result"] = message.Content ?? string.Empty }
                        }
                    }
                ]
            };
        }

        return new Content
        {
            Role = role,
            Parts = parts
        };
    }

    /// <summary>
    /// Converts Gemini Content to framework Message.
    /// Stores native object with provider metadata.
    /// </summary>
    public static Message ToFrameworkMessage(this Content content)
    {
        var role = content.Role switch
        {
            "user" => "user",
            "model" => "assistant",
            "function" => "tool",
            _ => "user"
        };

        var textContent = string.Concat(
            content.Parts?
                .Where(p => p.Text != null)
                .Select(p => p.Text) ?? []);

        var toolCalls = content.Parts?
            .Where(p => p.FunctionCall != null)
            .Select(p => p.FunctionCall!.ToFrameworkToolCall())
            .ToList();

        string? toolCallId = null;
        string? name = null;

        // Handle function response
        var functionResponse = content.Parts?.FirstOrDefault(p => p.FunctionResponse != null)?.FunctionResponse;
        if (functionResponse != null)
        {
            role = "tool";
            name = functionResponse.Name;
            toolCallId = functionResponse.Name;
            textContent = functionResponse.Response?.ToString() ?? string.Empty;
        }

        return new Message
        {
            Role = role,
            Content = textContent,
            Name = name,
            ToolCallId = toolCallId,
            ToolCalls = toolCalls?.Count > 0 ? toolCalls : null,
            Native = new NativeObject
            {
                Provider = ProviderName,
                Value = content,
                TypeName = content.GetType().AssemblyQualifiedName!
            }
        };
    }

    #endregion

    #region Tool Conversions

    /// <summary>
    /// Converts framework ToolDefinition to Gemini Tool.
    /// </summary>
    public static Tool ToGeminiTool(this ToolDefinition tool)
    {
        // OPTIMIZATION: Reuse native if same provider
        if (tool.Native?.Provider == ProviderName &&
            tool.Native.Value is Tool nativeTool)
        {
            return nativeTool;
        }

        // Parse JSON schema to build Gemini Schema
        var schemaObj = JObject.Parse(tool.ParametersJsonSchema);
        var geminiSchema = ConvertJsonSchemaToGeminiSchema(schemaObj);

        return new Tool
        {
            FunctionDeclarations =
            [
                new FunctionDeclaration
                {
                    Name = tool.Name,
                    Description = tool.Description,
                    Parameters = geminiSchema
                }
            ]
        };
    }

    /// <summary>
    /// Wraps a Gemini Part as a NativeObject so provider metadata that lives on the Part
    /// (notably ThoughtSignature) survives the round-trip through the framework models.
    /// </summary>
    public static NativeObject ToNativeToolCallObject(this Part part) => new()
    {
        Provider = ProviderName,
        Value = part,
        TypeName = part.GetType().AssemblyQualifiedName!
    };

    /// <summary>
    /// Recovers the thoughtSignature Gemini emitted alongside a function call, if this tool call
    /// originated from Gemini. Returns null for tool calls from any other provider.
    /// </summary>
    private static byte[]? ExtractThoughtSignature(ToolCall toolCall)
    {
        if (toolCall.Native?.Provider != ProviderName) return null;
        return toolCall.Native.Value switch
        {
            Part part => part.ThoughtSignature,
            _ => null
        };
    }

    /// <summary>
    /// Converts Gemini FunctionCall to framework ToolCall, with a new unique id (Gemini does not number calls).
    /// </summary>
    public static ToolCall ToFrameworkToolCall(this FunctionCall functionCall)
    {
        var arguments = functionCall.Args != null
            ? JsonConvert.SerializeObject(SanitizeArgsDictionary(functionCall.Args))
            : "{}";

        return new ToolCall
        {
            Id = $"call_{functionCall.Name}_{Guid.NewGuid():N}",
            Name = functionCall.Name ?? string.Empty,
            Arguments = arguments,
            Native = new NativeObject
            {
                Provider = ProviderName,
                Value = functionCall,
                TypeName = functionCall.GetType().AssemblyQualifiedName!
            }
        };
    }

    /// <summary>
    /// Converts framework ToolCall to Gemini FunctionCall.
    /// </summary>
    public static FunctionCall ToGeminiFunctionCall(this ToolCall toolCall)
    {
        // OPTIMIZATION: Reuse native if same provider
        if (toolCall.Native?.Provider == ProviderName &&
            toolCall.Native.Value is FunctionCall nativeFunctionCall)
        {
            return nativeFunctionCall;
        }

        var argsDict = ToPlainArgs(toolCall.Arguments);

        return new FunctionCall
        {
            Name = toolCall.Name,
            Args = argsDict
        };
    }

    #endregion

    #region Schema Conversion

    /// <summary>
    /// Converts a parsed JSON Schema object to Gemini Schema.
    /// </summary>
    /// <remarks>
    /// Walks <see cref="Newtonsoft.Json.Linq.JObject"/>/<see cref="Newtonsoft.Json.Linq.JArray"/>
    /// directly rather than a <c>Dictionary&lt;string, object&gt;</c>: Newtonsoft deserializes nested
    /// JSON objects/arrays targeting <c>object</c> into JObject/JArray, not plain
    /// Dictionary/List, so matching against those types silently dropped every nested
    /// properties/required/items block.
    /// </remarks>
    internal static Schema ConvertJsonSchemaToGeminiSchema(JObject? schemaObj)
    {
        if (schemaObj == null)
        {
            return new Schema { Type = Google.GenAI.Types.Type.OBJECT };
        }

        var schema = new Schema();

        // Absent, unrecognized or non-string "type" all fall back to OBJECT, same as a null
        // schemaObj above - a tool's root parameters schema is always an object regardless of
        // whether the model bothered to say so.
        schema.Type = schemaObj.TryGetValue("type", out var typeValue)
            ? typeValue.Value<string>()?.ToUpperInvariant() switch
            {
                "OBJECT" => Google.GenAI.Types.Type.OBJECT,
                "STRING" => Google.GenAI.Types.Type.STRING,
                "NUMBER" => Google.GenAI.Types.Type.NUMBER,
                "INTEGER" => Google.GenAI.Types.Type.INTEGER,
                "BOOLEAN" => Google.GenAI.Types.Type.BOOLEAN,
                "ARRAY" => Google.GenAI.Types.Type.ARRAY,
                _ => Google.GenAI.Types.Type.OBJECT
            }
            : Google.GenAI.Types.Type.OBJECT;

        if (schemaObj.TryGetValue("description", out var descValue))
        {
            schema.Description = descValue.Value<string>();
        }

        if (schemaObj.TryGetValue("properties", out var propsValue) && propsValue is JObject propsObj)
        {
            schema.Properties = new Dictionary<string, Schema>();
            foreach (var prop in propsObj.Properties())
            {
                if (prop.Value is JObject propSchema)
                {
                    schema.Properties[prop.Name] = ConvertJsonSchemaToGeminiSchema(propSchema);
                }
            }
        }

        if (schemaObj.TryGetValue("required", out var requiredValue) && requiredValue is JArray requiredArr)
        {
            schema.Required = requiredArr.Select(r => r.Value<string>()!).ToList();
        }

        if (schemaObj.TryGetValue("items", out var itemsValue) && itemsValue is JObject itemsObj)
        {
            schema.Items = ConvertJsonSchemaToGeminiSchema(itemsObj);
        }

        return schema;
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Tool-call arguments as plain .NET values (dictionaries, lists, strings, numbers, booleans, null). The SDK
    /// serializes <c>Args</c> with System.Text.Json, which writes a Newtonsoft <c>JArray</c> or <c>JObject</c> (what
    /// <c>DeserializeObject&lt;Dictionary&lt;string, object&gt;&gt;</c> leaves for nested values) as arrays of empty
    /// arrays: every argument holding an array or an object was corrupted when the history was sent again.
    /// </summary>
    internal static Dictionary<string, object> ToPlainArgs(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return [];
        }

        return JToken.Parse(arguments) is JObject args
            ? args.Properties().ToDictionary(p => p.Name, p => ToPlain(p.Value)!)
            : [];
    }

    private static object? ToPlain(JToken token) => token switch
    {
        JObject obj => obj.Properties().ToDictionary(p => p.Name, p => ToPlain(p.Value)),
        JArray array => array.Select(ToPlain).ToList(),
        JValue value => value.Value,
        _ => token.ToString()
    };

    /// <summary>
    /// Recursively converts System.Text.Json types to native .NET types to ensure proper serialization by Newtonsoft.Json.
    /// This fixes the issue where Gemini SDK returns JsonElement objects that get serialized as {"ValueKind":...}
    /// </summary>
    internal static Dictionary<string, object?> SanitizeArgsDictionary(IDictionary<string, object> args)
    {
        return args.ToDictionary(k => k.Key, k => SanitizeValue(k.Value));
    }

    private static object? SanitizeValue(object? value)
    {
        if (value is STJ.JsonElement element)
        {
            return element.ValueKind switch
            {
                STJ.JsonValueKind.String => element.GetString(),
                STJ.JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
                STJ.JsonValueKind.True => true,
                STJ.JsonValueKind.False => false,
                STJ.JsonValueKind.Null => null,
                STJ.JsonValueKind.Array => element.EnumerateArray().Select(e => SanitizeValue(e)).ToList(),
                STJ.JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => SanitizeValue(p.Value)),
                _ => value.ToString() // Fallback
            };
        }

        if (value is IDictionary<string, object> dict)
        {
            return dict.ToDictionary(k => k.Key, k => SanitizeValue(k.Value));
        }

        if (value is IList<object> list)
        {
            return list.Select(SanitizeValue).ToList();
        }

        return value;
    }

    #endregion
}
