using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using System.Globalization;
using System.Text;

namespace OddAgent.Sim;

/// <summary>One model call as the agent that plays the model sees it.</summary>
/// <param name="Json">The content of <c>req-NNNN.json</c>.</param>
/// <param name="Markdown">The content of <c>req-NNNN.md</c>.</param>
/// <param name="Number">Ordinal of the request.</param>
/// <param name="Role">The ODD role of the step (Triage, Coder...), from the model marker; null when the model is not a marker.</param>
/// <param name="ToolNames">Names of the tools the step offers.</param>
/// <param name="ToolSchemas">Parameter schema of each tool (null when it does not parse).</param>
/// <param name="Schema">The JSON schema the step's output must satisfy, when it asked the provider for one.</param>
/// <param name="EstimatedPromptTokens">A quarter of the characters of system prompt plus messages.</param>
/// <param name="LastMessageRole">Role of the last message (a <c>tool</c> means the call follows the results of tools).</param>
public sealed record BridgeRequest(
    JObject Json, string Markdown, int Number, string? Role, IReadOnlyList<string> ToolNames, IReadOnlyDictionary<string, JsonSchema?> ToolSchemas,
    JsonSchema? Schema, int EstimatedPromptTokens, string? LastMessageRole);

/// <summary>Turns an <see cref="LlmRequest"/> into the JSON and the Markdown of a bridge request, with what a provider would send.</summary>
public static class RequestWriter
{
    /// <summary>Builds the request. The messages are the ones the real provider sends (system prompt first, then the conversation with its sliding window).</summary>
    public static BridgeRequest Build(LlmRequest request, string id, int number, int turn, string stepName, string stepPath, string? retryOf)
    {
        List<Message> messages = request.Conversation.GetMessagesForRequest(maxTokens: request.SlidingWindowMaxTokens, useSlidingWindow: request.UseSlidingWindow);
        string? role = RoleOf(request.Model);
        string? prompt = messages.LastOrDefault(m => m.Role == "user")?.Content;

        JArray messageArray = new(messages.Select(MessageJson));
        List<ToolDefinition> tools = [.. request.Tools ?? []];
        Dictionary<string, JsonSchema?> toolSchemas = [];
        JArray toolArray = [];
        foreach (ToolDefinition tool in tools)
        {
            JToken? parameters = TryParse(tool.ParametersJsonSchema);
            toolArray.Add(new JObject { ["name"] = tool.Name, ["description"] = tool.Description, ["parameters"] = parameters ?? tool.ParametersJsonSchema });
            toolSchemas[tool.Name] = parameters is null ? null : TrySchema(tool.ParametersJsonSchema);
        }

        JsonSchema? schema = request.ResponseFormat?.JsonSchema;
        JToken? schemaJson = schema is null ? null : TryParse(schema.ToJson());
        int estimated = ((request.SystemPrompt?.Length ?? 0) + messages.Sum(m => (m.Content?.Length ?? 0) + (m.ToolCalls?.Sum(c => c.Arguments.Length) ?? 0))) / 4;
        string? lastRole = messages.LastOrDefault()?.Role;

        JObject json = new()
        {
            ["id"] = id,
            ["number"] = number,
            ["createdAt"] = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
            ["turn"] = turn,
            ["step"] = new JObject { ["name"] = stepName, ["path"] = stepPath },
            ["role"] = role,
            ["model"] = request.Model,
            ["systemPrompt"] = request.SystemPrompt,
            ["prompt"] = prompt,
            ["lastMessageRole"] = lastRole,
            ["messages"] = messageArray,
            ["tools"] = toolArray,
            ["outputFormat"] = request.ResponseFormat?.Type.ToString() ?? "Text",
            ["outputSchema"] = schemaJson,
            ["inference"] = request.Options.DeepClone(),
            ["estimatedPromptTokens"] = estimated,
            ["retryOf"] = retryOf,
            ["howToAnswer"] = new JObject
            {
                ["file"] = $"responses/{BridgePaths.ResponseId(number)}.json",
                ["format"] = "{ \"content\": \"<texto o JSON del modelo>\", \"toolCalls\": [ { \"name\": \"...\", \"arguments\": { } } ], \"note\": \"opcional\" }"
            }
        };

        return new BridgeRequest(json, Markdown(json, messages, tools, schema, schemaJson, request), number, role, [.. tools.Select(t => t.Name)], toolSchemas, schema, estimated, lastRole);
    }

    private static string? RoleOf(string model)
        => OddRoles.All.FirstOrDefault(r => string.Equals(OddRoles.Marker(r), model, StringComparison.Ordinal));

    private static JObject MessageJson(Message message)
    {
        JObject json = new() { ["role"] = message.Role, ["content"] = message.Content };
        if (message.Name is not null)
        {
            json["name"] = message.Name;
        }

        if (message.ToolCallId is not null)
        {
            json["toolCallId"] = message.ToolCallId;
        }

        if (message.ToolCalls is { Count: > 0 } calls)
        {
            json["toolCalls"] = new JArray(calls.Select(c => new JObject { ["id"] = c.Id, ["name"] = c.Name, ["arguments"] = TryParse(c.Arguments) ?? c.Arguments }));
        }

        return json;
    }

    private static JToken? TryParse(string text)
    {
        try
        {
            return JToken.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonSchema? TrySchema(string text)
    {
        try
        {
            return JsonSchema.FromJsonAsync(text).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string Markdown(JObject json, List<Message> messages, List<ToolDefinition> tools, JsonSchema? schema, JToken? schemaJson, LlmRequest request)
    {
        StringBuilder md = new();
        string id = (string)json["id"]!;
        int number = (int)json["number"]!;
        string step = (string)json["step"]!["name"]!;
        string? role = (string?)json["role"];
        string? lastRole = (string?)json["lastMessageRole"];

        md.AppendLine($"# {id}: {step} (rol {role ?? "?"}, modelo {request.Model})");
        md.AppendLine();
        md.AppendLine($"- Turno de la conversacion: {json["turn"]}");
        md.AppendLine($"- Camino del step: {(string)json["step"]!["path"]!}");
        md.AppendLine($"- Tipo de llamada: {(lastRole == "tool" ? "CONTINUACION: el ultimo mensaje es el resultado de tus tools; sigue o da la respuesta final" : "llamada nueva del step (o reintento tras un rechazo del motor: mira los ultimos mensajes)")}");
        if ((string?)json["retryOf"] is { Length: > 0 } retryOf)
        {
            md.AppendLine($"- Aviso del puente: tu respuesta a {retryOf} no valido contra el schema; ver `{retryOf}.error.md` y el ultimo mensaje de abajo.");
        }

        md.AppendLine($"- Inferencia: {json["inference"]!.ToString(Formatting.None)}");
        md.AppendLine($"- Formato de salida: {json["outputFormat"]}{(schema is null ? "" : " con schema JSON (abajo)")}");
        md.AppendLine($"- Tokens estimados del prompt: {json["estimatedPromptTokens"]}");
        md.AppendLine();
        md.AppendLine("## Como responder");
        md.AppendLine();
        md.AppendLine($"Escribe `responses/{BridgePaths.ResponseId(number)}.json` (de una vez, con un fichero temporal y renombrado si puedes):");
        md.AppendLine();
        md.AppendLine(Fence("""{ "content": "<texto o JSON del modelo>", "toolCalls": [ { "name": "<tool>", "arguments": { } } ], "note": "<observaciones sobre esta peticion, opcional>" }""", "json"));
        md.AppendLine();
        md.AppendLine("Con `toolCalls` el motor ejecuta las tools de verdad y vuelve con otra peticion que lleva el resultado. Sin `toolCalls`, `content` es la respuesta final del paso.");
        md.AppendLine();
        md.AppendLine("## System prompt");
        md.AppendLine();
        md.AppendLine(Fence(request.SystemPrompt ?? "(vacio)", "text"));
        md.AppendLine();
        md.AppendLine("## Mensajes");
        for (int i = 0; i < messages.Count; i++)
        {
            Message m = messages[i];
            md.AppendLine();
            md.AppendLine($"### [{i + 1}] {m.Role}{(m.Name is null ? "" : " (" + m.Name + ")")}{(m.ToolCallId is null ? "" : " (resultado de " + m.ToolCallId + ")")}");
            md.AppendLine();
            if (!string.IsNullOrEmpty(m.Content))
            {
                md.AppendLine(Fence(m.Content, "text"));
            }

            if (m.ToolCalls is { Count: > 0 } calls)
            {
                foreach (ToolCall call in calls)
                {
                    md.AppendLine();
                    md.AppendLine($"Tool call `{call.Id}` -> `{call.Name}`:");
                    md.AppendLine();
                    md.AppendLine(Fence(call.Arguments, "json"));
                }
            }
        }

        md.AppendLine();
        md.AppendLine("## Tools disponibles");
        md.AppendLine();
        if (tools.Count == 0)
        {
            md.AppendLine("Ninguna: este paso no ofrece tools, responde solo con `content`.");
        }

        foreach (ToolDefinition tool in tools)
        {
            md.AppendLine($"### {tool.Name}");
            md.AppendLine();
            md.AppendLine(tool.Description);
            md.AppendLine();
            md.AppendLine(Fence(TryParse(tool.ParametersJsonSchema)?.ToString(Formatting.Indented) ?? tool.ParametersJsonSchema, "json"));
            md.AppendLine();
        }

        md.AppendLine("## Formato de salida esperado");
        md.AppendLine();
        if (schemaJson is null)
        {
            md.AppendLine("Texto libre (sin schema JSON para este paso).");
        }
        else
        {
            md.AppendLine("`content` debe ser un JSON que cumpla este schema (el motor lo valida y, si no cumple, vuelve a preguntar):");
            md.AppendLine();
            md.AppendLine(Fence(schemaJson.ToString(Formatting.Indented), "json"));
        }

        return md.ToString();
    }

    /// <summary>A fenced block whose fence is longer than any run of backticks inside it.</summary>
    private static string Fence(string text, string language)
    {
        int longest = 0;
        int run = 0;
        foreach (char c in text)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        string fence = new('`', Math.Max(3, longest + 1));
        return $"{fence}{language}\n{text}\n{fence}";
    }
}
