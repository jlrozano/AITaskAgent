using NJsonSchema;

namespace AITaskAgent.Core.Models;

/// <summary>
/// Metadata descriptor for a registered step type.
/// Equivalent to RuleDescription in BRMS.
/// </summary>
public sealed class StepDescription
{
    /// <summary>Tag the step type is registered under.</summary>
    public string TagName { get; init; } = "";
    /// <summary>Description of the step type; empty when it has none.</summary>
    public string Description { get; init; } = "";
    /// <summary>CLR type of the step.</summary>
    public Type StepType { get; init; } = typeof(object);
    /// <summary>JSON schema of the step's configurable parameters, or <c>null</c> when none was built.</summary>
    public JsonSchema? Parameters { get; init; }
}
