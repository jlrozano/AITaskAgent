using System.Reflection;
using System.Text.RegularExpressions;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// The designer's help (decided 2026-10-23): one Markdown file per hook slot and validator kind, plus an overview, and (2026-11-17) one per
/// code step (<c>step.ScriptStep</c>, <c>step.CSharpStep</c>), kept in
/// <c>Samples/WorkflowDesigner.Core/Help/*.md</c> and embedded in this assembly, the single source the code dialog shows
/// (<c>GET /api/help/{topic}</c>). Spanish text with identifiers in English. A topic is the file name without <c>.md</c>
/// (<c>hook.postProcess</c>, <c>validator</c>, <c>step.ScriptStep</c>); nothing outside the embedded set can be read.
/// </summary>
public static partial class HelpTopics
{
    /// <summary>The overview: forms of a hook, order relative to retries and validation, JavaScript.</summary>
    public const string Hooks = "hooks";

    /// <summary>A step validator (<c>validators:</c>).</summary>
    public const string Validator = "validator";

    /// <summary>A result validator (<c>resultValidators:</c>).</summary>
    public const string ResultValidator = "resultValidator";

    /// <summary>The code of a <c>ScriptStep</c> (JavaScript).</summary>
    public const string ScriptStep = "step.ScriptStep";

    /// <summary>The code of a <c>CSharpStep</c> (C#).</summary>
    public const string CSharpStep = "step.CSharpStep";

    private const string Prefix = "Help/";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Names = new(() =>
        typeof(HelpTopics).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".md", StringComparison.Ordinal))
            .ToDictionary(n => n[Prefix.Length..^3], n => n, StringComparer.Ordinal));

    /// <summary>The topic of a <c>hooks:</c> slot.</summary>
    public static string ForSlot(string slot) => "hook." + slot;

    /// <summary>The topic of the code of a step type (<c>step.&lt;tag&gt;</c>), or null when the type has none (only the code steps have one).</summary>
    public static string? ForStep(string tag)
        => TopicName().IsMatch("step." + tag) && Names.Value.ContainsKey("step." + tag) ? "step." + tag : null;

    /// <summary>Every topic, sorted.</summary>
    public static IReadOnlyList<string> All() => [.. Names.Value.Keys.Order(StringComparer.Ordinal)];

    /// <summary>The Markdown of <paramref name="topic"/>, or null when there is no such topic (any other text, a path included, is not one).</summary>
    public static string? Read(string? topic)
    {
        if (string.IsNullOrEmpty(topic) || !TopicName().IsMatch(topic) || !Names.Value.TryGetValue(topic, out string? resource))
        {
            return null;
        }

        using Stream? stream = typeof(HelpTopics).Assembly.GetManifestResourceStream(resource);
        if (stream == null)
        {
            return null;
        }

        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]*(\.[A-Za-z][A-Za-z0-9]*)?$")]
    private static partial Regex TopicName();
}
