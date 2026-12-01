using System.Text;
using System.Text.RegularExpressions;
using AITaskAgent.LLM.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// The text protocol of <see cref="ToolMode.Tags"/>: the catalog and the rules that go into the system prompt, the way a call of the history is
/// written back, and the reader that turns the tags of a reply into <see cref="ToolCall"/>s. The reader is deliberately small and strict about
/// what it accepts (a tag of this protocol with a JSON object as body and a name of the catalog) and tolerant about everything else: what it
/// cannot read is reported as a problem, never thrown, so the service can ask once for a correction and then fall back to the text.
/// </summary>
/// <remarks>
/// It does not use <c>ToolCallXmlParser</c> (the tags there are named after the tool, with XML or GLM bodies) nor <c>StreamingTagParser</c> (its handlers
/// run actions of the framework's tag system with an execution context; here nothing runs, the calls only have to be collected).
/// </remarks>
internal static class ClaudeCodeToolTags
{
    internal const string TagName = "tool";

    private static readonly Regex Closed = new(
        @"<tool\s+name\s*=\s*""(?<name>[^""]*)""\s*>(?<body>.*?)</tool\s*>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Opening = new(
        @"<tool\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>What a reply held: the text outside the tags, the calls that were well formed and what was not.</summary>
    internal sealed record Parsed(string Text, IReadOnlyList<ToolCall> Calls, IReadOnlyList<string> Problems);

    /// <summary>The rules of the protocol and the catalog of tools, as the last block of the system prompt.</summary>
    public static string Catalog(IEnumerable<ToolDefinition> tools)
    {
        var text = new StringBuilder();
        text.Append("You can use tools, but not through native tool calling. To call a tool, write exactly one tag per call:\n")
            .Append("<tool name=\"TOOL_NAME\">{\"argument\": \"value\"}</tool>\n")
            .Append("The body is one single JSON object with the arguments (a tool without arguments takes {}). You may write a short text before the tags and several tags in a row ")
            .Append("when the calls do not depend on each other; write nothing after the last tag and never write the results yourself: they come back in the next turn as ")
            .Append("[tool result: TOOL_NAME] blocks, after which you can call more tools or answer. When you have what you need, answer in plain text with no tags. ")
            .Append("Use only the tool names below.\n\nAvailable tools:\n");
        foreach (var tool in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            text.Append("- ").Append(tool.Name).Append(": ").Append(tool.Description.Trim().ReplaceLineEndings(" "))
                .Append("\n  Arguments (JSON Schema): ").Append(CompactSchema(tool.ParametersJsonSchema)).Append('\n');
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>A call of the history, written the way the model is asked to write it.</summary>
    public static string Render(ToolCall call) =>
        $"<{TagName} name=\"{call.Name}\">{(string.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments)}</{TagName}>";

    /// <summary>The note that goes after the prompt when a reply had to be asked again.</summary>
    public static string Correction(IReadOnlyList<string> problems) =>
        "\n\n[system note]\nYour previous turn could not be read as a tool call: " + string.Join("; ", problems) + ". " +
        "Write the turn again. A tool call is exactly <tool name=\"TOOL_NAME\">{json object}</tool> with a name from the list and valid JSON as the body; " +
        "if you do not need a tool, answer in plain text with no tags.";

    public static Parsed Parse(string text, IEnumerable<ToolDefinition> tools)
    {
        var names = tools.Select(t => t.Name).ToDictionary(n => n, n => n, StringComparer.OrdinalIgnoreCase);
        var calls = new List<ToolCall>();
        var problems = new List<string>();

        foreach (Match match in Closed.Matches(text))
        {
            var name = match.Groups["name"].Value.Trim();
            if (!names.TryGetValue(name, out var canonical))
            {
                problems.Add($"'{name}' is not one of the available tools");
                continue;
            }

            var body = match.Groups["body"].Value.Trim();
            if (body.Length == 0)
                body = "{}";
            try
            {
                if (JToken.Parse(body) is not JObject arguments)
                {
                    problems.Add($"the body of '{name}' is not a JSON object");
                    continue;
                }

                calls.Add(new ToolCall { Id = "cc_" + Guid.NewGuid().ToString("N")[..16], Name = canonical, Arguments = arguments.ToString(Formatting.None) });
            }
            catch (JsonReaderException ex)
            {
                problems.Add($"the body of '{name}' is not valid JSON ({ex.Message.Split('.')[0]})");
            }
        }

        var outside = Closed.Replace(text, "");
        if (Opening.IsMatch(outside))
            problems.Add("a <tool> tag is not closed or has no name=\"...\"");

        return new Parsed(outside.Trim(), calls, problems);
    }

    private static string CompactSchema(string schema)
    {
        if (string.IsNullOrWhiteSpace(schema))
            return "{}";
        try
        {
            return JToken.Parse(schema).ToString(Formatting.None);
        }
        catch (JsonReaderException)
        {
            return schema.Trim().ReplaceLineEndings(" ");
        }
    }
}
