using AITaskAgent.Core.Hooks;
using System.Text.Json.Serialization;

namespace WorkflowDesigner.Core.Engine;

/// <summary>One member of the argument of a JavaScript validator or hook, as the editor completes it and the stub's header describes it.</summary>
/// <param name="Path">Its path from the parameter (<c>args.result</c>).</param>
/// <param name="Type">What it holds (<c>JSON</c>, <c>string</c>, <c>{ name: string }</c>, <c>objeto</c>).</param>
/// <param name="Access"><c>solo lectura</c> or <c>lectura/escritura</c>.</param>
/// <param name="Meaning">What it is, in one line (Spanish: shown to the user in the completion popup).</param>
/// <param name="ResultValidator">Whether a result validator gets it too (<c>args.step</c> is a step validator's only); true for a hook's members.</param>
public sealed record JsMemberDto(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("access")] string Access,
    [property: JsonPropertyName("meaning")] string Meaning,
    [property: JsonPropertyName("resultValidator")] bool ResultValidator);

/// <summary>
/// What a JavaScript validator receives (architecture §18.7), from the single description of <see cref="HookDocs"/> (the framework's data view
/// of <see cref="ValidateArgs"/> and <see cref="ResultValidateArgs"/>, the same list the worker's facades follow, plus <c>args.vars</c>).
/// </summary>
internal static class JsValidatorDocs
{
    /// <summary>The parameter's name in the stubs (any name works: the function receives one argument).</summary>
    public const string Parameter = HookDocs.Parameter;

    private static Type ArgsOf(bool result) => result ? typeof(ResultValidateArgs) : typeof(ValidateArgs);

    /// <summary>The members of <c>args</c> of a validator (<paramref name="result"/>: a result validator).</summary>
    public static IReadOnlyList<JsMemberDto> MembersFor(bool result)
        => [.. HookDocs.JsMembers(ArgsOf(result)).Select(m => m with { ResultValidator = result || !m.Path.StartsWith("args.step", StringComparison.Ordinal) })];

    /// <summary>The comment block that opens a JavaScript validator: the structure of <c>args</c>.</summary>
    public static string Header(bool result) => HookDocs.JsHeader(ArgsOf(result));

    /// <summary>A whole exported function named <c>Nombre</c> (the placeholder the editor selects) with its header.</summary>
    public static string Stub(bool result)
        => Header(result) + "\n"
            + $"exports.{CodeCompletion.PlaceholderName} = function ({Parameter}) {{\n"
            + "  return true;\n"
            + "};";
}
