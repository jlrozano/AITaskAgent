using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace WorkflowDesigner.Core.Sessions;

/// <summary>
/// The «memory» of a session (architecture §11): the keys of a run's final <c>PipelineContext.Metadata</c> that belong to
/// the workflow's author — what scripts store with <c>context.set</c>, what the run received as initial metadata, and a
/// <c>LoopStep.outputIterationToMetadata</c> key — carried to the next turn as its initial metadata.
/// </summary>
/// <remarks>
/// <para>Left out (the framework's own state, verified in the framework's code):</para>
/// <list type="bullet">
/// <item>Keys starting with <c>__</c>: the suspend/resume state the pipeline keeps in <c>Metadata</c>
/// (<c>__resume_state_*</c>, <c>__pipeline_pending_resume_*</c>, <c>__suspended_step_path_*</c>,
/// <c>__resume_response_*</c>, <c>AITaskAgent.Core/Execution/PipelineResume.cs</c>). <c>RunManager</c> already refuses
/// them as initial metadata.</item>
/// <item><c>TokensUsed</c> and <c>CostUsd</c>: written by every LLM step with its last response's figures
/// (<c>AITaskAgent.Extensions.Llm/Steps/BaseLlmStep.cs</c>, <c>UpdateContextMetrics</c>).</item>
/// <item>Values that are not JSON (only <c>JToken</c>s, texts, numbers and booleans are carried) and <c>null</c> values:
/// <c>context.set("k", null)</c> removes a key from the memory.</item>
/// </list>
/// <para>The step results the fast-forward serves from (<c>PipelineContext.StepResults</c>) are another dictionary and
/// never reach the memory; neither does the conversation.</para>
/// </remarks>
public static class SessionMemory
{
    /// <summary>Keys the framework writes into <c>Metadata</c> on every LLM call.</summary>
    public static IReadOnlySet<string> FrameworkKeys { get; } = new HashSet<string>(StringComparer.Ordinal) { "TokensUsed", "CostUsd" };

    /// <summary>True for a key that belongs to the workflow (not empty, not <c>__</c>-prefixed, not a framework key).</summary>
    public static bool IsUserKey(string? key)
        => !string.IsNullOrWhiteSpace(key) && !key.StartsWith("__", StringComparison.Ordinal) && !FrameworkKeys.Contains(key);

    /// <summary>
    /// The user keys of <paramref name="metadata"/> as JSON, ordered by key, within <paramref name="maxBytes"/> (UTF-8 of
    /// the compact JSON): when over, the largest values are dropped first. <paramref name="warnings"/> says what was left
    /// out and why (key names only, never values).
    /// </summary>
    public static JsonObject Extract(IEnumerable<KeyValuePair<string, object?>> metadata, int maxBytes, out IReadOnlyList<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        List<string> problems = [];
        List<(string Key, JsonNode Value, int Bytes)> entries = [];

        foreach ((string key, object? value) in metadata.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!IsUserKey(key))
            {
                continue;
            }

            if (ToJson(value) is not { } json)
            {
                if (value is not null and not JValue { Type: JTokenType.Null })
                {
                    problems.Add($"Memory: '{key}' is not JSON ({value.GetType().Name}) and is not carried to the next turn.");
                }

                continue;
            }

            entries.Add((key, json, Encoding.UTF8.GetByteCount(json.ToJsonString()) + Encoding.UTF8.GetByteCount(key) + 4));
        }

        long total = entries.Sum(e => (long)e.Bytes) + 2;
        foreach ((string key, _, int bytes) in entries.OrderByDescending(e => e.Bytes).ThenBy(e => e.Key, StringComparer.Ordinal).ToList())
        {
            if (total <= Math.Max(0, maxBytes))
            {
                break;
            }

            entries.RemoveAll(e => e.Key == key);
            total -= bytes;
            problems.Add($"Memory: '{key}' ({bytes} bytes) is left out: the session memory is limited to {maxBytes} bytes.");
        }

        JsonObject memory = [];
        foreach ((string key, JsonNode value, _) in entries)
        {
            memory[key] = value;
        }

        warnings = problems;
        return memory;
    }

    private static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        JValue { Type: JTokenType.Null or JTokenType.Undefined } => null,
        JToken token => JsonNode.Parse(token.ToString(Formatting.None)),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
            => JsonNode.Parse(JsonConvert.SerializeObject(value)),
        _ => null
    };
}
