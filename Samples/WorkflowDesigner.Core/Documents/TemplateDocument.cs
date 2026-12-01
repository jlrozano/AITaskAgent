using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WorkflowDesigner.Core.Documents;

/// <summary>
/// A step template as the designer edits it (specification §7): the <c>template.yaml</c> with its steps in the same shape as a
/// workflow's, a description and the JSON Schema of its parameters. The text <c>${{ params.x }}</c> inside the steps is
/// replaced when the template is inserted into a package.
/// </summary>
public sealed class TemplateDocument
{
    /// <summary>The template's name (<c>template:</c>).</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>What the template does.</summary>
    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>JSON Schema (an object with <c>properties</c>) of the parameters; null when the template has none.</summary>
    [JsonPropertyName("parameters")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Parameters { get; set; }

    /// <summary>The steps, in declaration order.</summary>
    [JsonPropertyName("steps")]
    public List<StepNode> Steps { get; set; } = [];

    /// <summary>Every step, nested ones included, in declaration (pre-)order.</summary>
    public IEnumerable<StepNode> AllSteps() => Steps.SelectMany(s => s.SelfAndDescendants());
}

/// <summary>A template read from YAML and where each of its steps lies in that YAML.</summary>
public sealed record TemplateReadResult(TemplateDocument Template, YamlLineMap LineMap);
