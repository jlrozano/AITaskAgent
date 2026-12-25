using AITaskAgent.LLM.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;

namespace AITaskAgent.LLM.Support;

/// <summary>
/// Parser that extracts tool calls written inline in the content of an LLM response.
/// For models such as GLM that return tool calls as text instead of in the OpenAI format.
/// Supported formats:
/// 1. GLM pipe-delimited tags (<c>&lt;|tool&gt;...&lt;|/tool|&gt;</c>) and the GLM <c>&lt;tool_call&gt;tool</c> wrapper,
///    with arg_key/arg_value pairs or JSON;
/// 2. Plain XML: a tag named after the tool, with attributes, child elements or JSON as content;
/// 3. JSON: a bare object or array, or one inside <c>&lt;tool_call&gt;...&lt;/tool_call&gt;</c>.
/// </summary>
public static class ToolCallXmlParser
{
    private static readonly Regex TagRegex = new(
        @"<(\w[\w\-\.]*)([^>]*)>(.*?)</\1>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ChildElementRegex = new(
        @"<(\w[\w\-\.]*)>(.*?)</\1>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AttributeRegex = new(
        @"(\w[\w\-\.]*)=""([^""]*)""",
        RegexOptions.Compiled);

    private static readonly Regex GlmToolCallRegex = new(
        @"<\|(\w[\w\-]*)>(.*?)<\|/\1\|>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // GLM writes each pair either open (<arg_key>k<arg_value>v) or closed (<arg_key>k</arg_key><arg_value>v</arg_value>),
    // and a value may span lines: it ends at its closing tag, at the next key or at the end of the call.
    private static readonly Regex GlmArgRegex = new(
        @"<arg_key>\s*(.*?)\s*(?:</arg_key>)?\s*<arg_value>(.*?)(?:</arg_value>|(?=<arg_key>)|\z)",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex GlmWrapperRegex = new(
        @"<tool_call>(\w[\w\-]*)\s*([\s\S]*?)</tool_call>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // JSON-in-<tool_call> wrapper: <tool_call>{"name":...}</tool_call> (Nemotron, Llama, etc.)
    private static readonly Regex JsonToolCallWrapperRegex = new(
        @"<tool_call>\s*(\{[\s\S]*?\}|\[[\s\S]*?\])\s*</tool_call>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Parses the tool calls the model wrote as text in its reply, keeping only the names in <paramref name="toolNames"/>. Tries the GLM pipe-delimited format, then the GLM <c>&lt;tool_call&gt;tool</c> wrapper, then XML tags, then JSON (<see cref="ParseJsonInContentToolCalls"/>); the first format that yields a call wins. Tag names match a tool name exactly or with <c>-</c> and <c>_</c> taken as equal, ignoring case.
    /// </summary>
    /// <param name="content">Text of the model's reply.</param>
    /// <param name="toolNames">Names of the tools that may be called.</param>
    /// <returns>The tool calls found. Empty when there are none.</returns>
    public static List<ToolCall> ParseToolCalls(string content, HashSet<string> toolNames)
    {
        List<ToolCall> toolCalls = [];

        List<ToolCall> glmCalls = ParseGlmToolCalls(content, toolNames);
        toolCalls.AddRange(glmCalls);

        if (toolCalls.Count > 0)
        {
            return toolCalls;
        }

        List<ToolCall> wrapperCalls = ParseGlmWrapperToolCalls(content, toolNames);
        toolCalls.AddRange(wrapperCalls);

        if (toolCalls.Count > 0)
        {
            return toolCalls;
        }

        foreach (Match match in TagRegex.Matches(content))
        {
            var tagName = match.Groups[1].Value;

            if (toolNames.Contains(tagName))
            {
                var attrString = match.Groups[2].Value;
                var innerContent = match.Groups[3].Value;
                var arguments = BuildArgumentsJson(attrString, innerContent);

                toolCalls.Add(new ToolCall
                {
                    Id = System.Guid.NewGuid().ToString("N"),
                    Name = tagName,
                    Arguments = arguments
                });
                continue;
            }

            var matchedTool = FindBestToolMatch(tagName, toolNames);
            if (matchedTool != null)
            {
                var attrString = match.Groups[2].Value;
                var innerContent = match.Groups[3].Value;
                var arguments = BuildArgumentsJson(attrString, innerContent);

                toolCalls.Add(new ToolCall
                {
                    Id = System.Guid.NewGuid().ToString("N"),
                    Name = matchedTool,
                    Arguments = arguments
                });
            }
        }

        // JSON-in-content formats (Nemotron, Llama, etc.) — tried only when no earlier format matched
        if (toolCalls.Count == 0)
            toolCalls.AddRange(ParseJsonInContentToolCalls(content, toolNames));

        return toolCalls;
    }

    /// <summary>
    /// Parses tool calls embedded as plain JSON in the content, keeping only the names in <paramref name="toolNames"/>.
    /// Supports: {"name":…,"arguments":{…}}, [{"name":…}], and &lt;tool_call&gt;{JSON}&lt;/tool_call&gt;. A bare object or
    /// array must be the whole content (after trimming); only the first <c>&lt;tool_call&gt;</c> block is read.
    /// </summary>
    /// <param name="content">Text of the model's reply.</param>
    /// <param name="toolNames">Names of the tools that may be called.</param>
    /// <returns>The tool calls found. Empty when there are none or the JSON is not valid.</returns>
    public static List<ToolCall> ParseJsonInContentToolCalls(string content, HashSet<string> toolNames)
    {
        if (string.IsNullOrWhiteSpace(content) || toolNames.Count == 0)
            return [];

        var trimmed = content.Trim();

        // 1. <tool_call>{JSON}</tool_call>
        var wrapperMatch = JsonToolCallWrapperRegex.Match(trimmed);
        if (wrapperMatch.Success)
        {
            var inner = wrapperMatch.Groups[1].Value.Trim();
            return TryParseJsonToolCallToken(inner, toolNames);
        }

        // 2. Plain JSON (object or array)
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            return TryParseJsonToolCallToken(trimmed, toolNames);

        return [];
    }

    private static List<ToolCall> TryParseJsonToolCallToken(string json, HashSet<string> toolNames)
    {
        try
        {
            var token = JToken.Parse(json);

            if (token is JArray arr)
            {
                var result = new List<ToolCall>();
                foreach (var item in arr.OfType<JObject>())
                {
                    var call = ParseSingleJsonToolCall(item, toolNames);
                    if (call != null) result.Add(call);
                }
                return result;
            }

            if (token is JObject obj)
            {
                var call = ParseSingleJsonToolCall(obj, toolNames);
                return call != null ? [call] : [];
            }
        }
        catch { }

        return [];
    }

    private static ToolCall? ParseSingleJsonToolCall(JObject obj, HashSet<string> toolNames)
    {
        // Format: {"name":"tool","arguments":{...}}  (Nemotron/Llama)
        // Format: {"type":"function","function":{"name":"tool","arguments":"..."}}  (OpenAI-style)
        string? name = obj["name"]?.Value<string>()
                    ?? obj["tool_name"]?.Value<string>();

        if (name == null && obj["function"] is JObject fn)
            name = fn["name"]?.Value<string>();

        if (name == null) return null;

        var matched = toolNames.Contains(name) ? name : FindBestToolMatch(name, toolNames);
        if (matched == null) return null;

        JToken? argsToken = obj["arguments"] ?? obj["parameters"] ?? obj["input"];
        if (argsToken == null && obj["function"] is JObject fnArgs)
            argsToken = fnArgs["arguments"];

        string arguments;
        if (argsToken == null)
            arguments = "{}";
        else if (argsToken.Type == JTokenType.String)
            arguments = argsToken.Value<string>() ?? "{}";
        else
            arguments = argsToken.ToString(Formatting.None);

        return new ToolCall
        {
            Id        = System.Guid.NewGuid().ToString("N"),
            Name      = matched,
            Arguments = arguments
        };
    }

    private static List<ToolCall> ParseGlmWrapperToolCalls(string content, HashSet<string> toolNames)
    {
        List<ToolCall> toolCalls = [];

        foreach (Match match in GlmWrapperRegex.Matches(content))
        {
            var tagName = match.Groups[1].Value.Trim();
            var innerContent = match.Groups[2].Value;

            var matchedTool = toolNames.Contains(tagName) ? tagName : FindBestToolMatch(tagName, toolNames);
            if (matchedTool == null)
            {
                continue;
            }

            var arguments = ParseGlmArguments(innerContent);

            toolCalls.Add(new ToolCall
            {
                Id = System.Guid.NewGuid().ToString("N"),
                Name = matchedTool,
                Arguments = arguments
            });
        }

        return toolCalls;
    }

    private static List<ToolCall> ParseGlmToolCalls(string content, HashSet<string> toolNames)
    {
        List<ToolCall> toolCalls = [];

        foreach (Match match in GlmToolCallRegex.Matches(content))
        {
            var tagName = match.Groups[1].Value;
            var innerContent = match.Groups[2].Value.Trim();

            var matchedTool = toolNames.Contains(tagName) ? tagName : FindBestToolMatch(tagName, toolNames);
            if (matchedTool == null)
            {
                continue;
            }

            var arguments = ParseGlmArguments(innerContent);

            toolCalls.Add(new ToolCall
            {
                Id = System.Guid.NewGuid().ToString("N"),
                Name = matchedTool,
                Arguments = arguments
            });
        }

        return toolCalls;
    }

    private static string ParseGlmArguments(string innerContent)
    {
        var trimmed = innerContent.Trim();

        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                JsonConvert.DeserializeObject(trimmed);
                return trimmed;
            }
            catch { }
        }

        Dictionary<string, string> args = [];
        foreach (Match argMatch in GlmArgRegex.Matches(trimmed))
        {
            var key = argMatch.Groups[1].Value.Trim();
            var value = argMatch.Groups[2].Value.Trim();
            args[key] = value;
        }

        return args.Count > 0
            ? JsonConvert.SerializeObject(args)
            : JsonConvert.SerializeObject(new Dictionary<string, string> { ["content"] = trimmed });
    }

    /// <summary>
    /// Finds a tool equivalent to tagName, ignoring case and treating hyphens and underscores as equal.
    /// Only that equivalence applies, no generic substring matching, to avoid false positives
    /// (e.g. &lt;file&gt; matching view_file).
    /// </summary>
    private static string? FindBestToolMatch(string tagName, HashSet<string> toolNames)
    {
        // Normalize: treat hyphens and underscores as equivalent
        var tagNormalized = tagName.ToLowerInvariant().Replace('-', '_');

        foreach (var toolName in toolNames)
        {
            var toolNormalized = toolName.ToLowerInvariant().Replace('-', '_');
            if (tagNormalized == toolNormalized)
            {
                return toolName;
            }
        }

        return null;
    }

    /// <summary>
    /// Removes the tool-call markup of the tools in <paramref name="toolNames"/> from the text: the GLM formats and the
    /// XML tags, and the JSON calls that <see cref="ParseJsonInContentToolCalls"/> reads: every <c>&lt;tool_call&gt;{JSON}&lt;/tool_call&gt;</c>
    /// block whose JSON calls one of those tools, and a bare JSON object or array that is the whole remaining text and
    /// calls one of them. JSON that calls no known tool stays.
    /// </summary>
    /// <param name="content">Text of the model's reply.</param>
    /// <param name="toolNames">Names of the tools whose markup is removed.</param>
    /// <returns>The text without that markup.</returns>
    public static string RemoveToolCallTags(string content, HashSet<string> toolNames)
    {
        content = GlmWrapperRegex.Replace(content, m =>
            toolNames.Contains(m.Groups[1].Value) || FindBestToolMatch(m.Groups[1].Value, toolNames) != null
                ? ""
                : m.Value);

        content = GlmToolCallRegex.Replace(content, m =>
            toolNames.Contains(m.Groups[1].Value) || FindBestToolMatch(m.Groups[1].Value, toolNames) != null
                ? ""
                : m.Value);

        content = TagRegex.Replace(content, m =>
            toolNames.Contains(m.Groups[1].Value) || FindBestToolMatch(m.Groups[1].Value, toolNames) != null
                ? ""
                : m.Value);

        content = JsonToolCallWrapperRegex.Replace(content, m =>
            TryParseJsonToolCallToken(m.Groups[1].Value.Trim(), toolNames).Count > 0 ? "" : m.Value);

        var trimmed = content.Trim();
        if ((trimmed.StartsWith('{') || trimmed.StartsWith('[')) && TryParseJsonToolCallToken(trimmed, toolNames).Count > 0)
        {
            return string.Empty;
        }

        return content;
    }

    private static string BuildArgumentsJson(string attrString, string innerContent)
    {
        Dictionary<string, string> attributes = ParseAttributes(attrString);
        var trimmedInner = innerContent.Trim();

        if (trimmedInner.StartsWith('{') || trimmedInner.StartsWith('['))
        {
            try
            {
                JsonConvert.DeserializeObject(trimmedInner);
                return trimmedInner;
            }
            catch { }
        }

        Dictionary<string, string> dict = new(attributes);

        var hasChildren = false;
        foreach (Match childMatch in ChildElementRegex.Matches(trimmedInner))
        {
            hasChildren = true;
            dict[childMatch.Groups[1].Value] = childMatch.Groups[2].Value.Trim();
        }

        if (!hasChildren && attributes.Count == 0 && !string.IsNullOrEmpty(trimmedInner))
        {
            dict["content"] = trimmedInner;
        }

        return dict.Count > 0 ? JsonConvert.SerializeObject(dict) : "{}";
    }

    private static Dictionary<string, string> ParseAttributes(string attrString)
    {
        Dictionary<string, string> attributes = [];

        foreach (Match match in AttributeRegex.Matches(attrString))
        {
            attributes[match.Groups[1].Value] = match.Groups[2].Value;
        }

        return attributes;
    }
}
