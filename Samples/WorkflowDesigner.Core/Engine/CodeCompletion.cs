using AITaskAgent.CSharp;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Core.Engine;

/// <summary>A method the code editor offers to paste in a public static class of <c>csharp/shared.cs</c> (<c>GET /api/code/snippets</c>).</summary>
/// <param name="Name"><c>validator</c> or <c>resultValidator</c>.</param>
/// <param name="Kind">The <see cref="HookKinds"/> it registers as (<c>stepValidator</c>, <c>resultValidator</c>).</param>
/// <param name="Description">What it is for (shown in the editor's list).</param>
/// <param name="Header">The comment block that opens <paramref name="Code"/> (the same text as <c>HookSlotDto.Header</c> for slots).</param>
/// <param name="Code">The whole method: header, attribute, signature and a body that compiles; its name is the placeholder <c>Nombre</c>.</param>
public sealed record CodeSnippetDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("header")] string Header,
    [property: JsonPropertyName("code")] string Code)
{
    /// <summary>
    /// <c>csharp</c> (a method for <c>csharp/shared.cs</c>) or <c>javascript</c> (an exported function for a library, architecture §18.7).
    /// Additive (2026-10-23): a client that does not read it must not offer the JavaScript ones in C#.
    /// </summary>
    [JsonPropertyName("language")] public string Language { get; init; } = "csharp";

    /// <summary>For a JavaScript validator: the members of its argument (<c>args.result</c>…), for the completion of <c>args.</c>.</summary>
    [JsonPropertyName("members")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<JsMemberDto>? Members { get; init; }

    /// <summary>The help topic of the kind (<c>validator</c>, <c>resultValidator</c>; <c>GET /api/help/{topic}</c>). Additive (2026-10-23).</summary>
    [JsonPropertyName("help")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Help { get; init; }
}

/// <summary>
/// The backend of the designer's C# editor (architecture §8.1): completion at the caret through the package's unit (the same compiler
/// options as its compilation, nothing emitted) and the skeletons of validators, with the structure header of <see cref="HookDocs"/>. The
/// members of the hook and validator arguments get the short Spanish meaning of <see cref="HookDocs"/> as their documentation.
/// </summary>
public sealed partial class CodeCompletion(WorkflowDesignerOptions options)
{
    /// <summary>The placeholder name of a snippet's method.</summary>
    public const string PlaceholderName = "Nombre";

    private readonly PackageUnits _units = new(options);

    private readonly WorkflowDesignerOptions _options = options;

    /// <summary>
    /// Completes C# at <see cref="CSharpCompletionRequest.Caret"/>: a step body (<see cref="CSharpCompletionRequest.StepId"/>) or
    /// <c>csharp/shared.cs</c>, against <paramref name="package"/>'s shared file, schemas and NuGet packages, or only the host's references
    /// when it is null.
    /// </summary>
    public async Task<CSharpCompletionList> CompleteCSharpAsync(IPackageFolder? package, CSharpCompletionRequest request, CancellationToken cancellationToken = default)
    {
        CSharpCompletionList list = await _units.CompleteAsync(package, request, cancellationToken);
        return list with { Items = [.. list.Items.Select(Document)] };
    }

    // The arguments types with Spanish meanings, by full name (what CSharpCompletionItem.Container carries).
    private static readonly Dictionary<string, Type> ArgsTypes = HookDocs.Meanings.Keys.Select(k => k.Type).Distinct()
        .ToDictionary(t => t.FullName!, StringComparer.Ordinal);

    /// <summary>
    /// A member of a hook's or validator's arguments, or of the <c>call</c> of a <c>CSharpStep</c> (<see cref="StepCodeDocs"/>), gets its Spanish
    /// meaning (over the framework's English summary).
    /// </summary>
    private static CSharpCompletionItem Document(CSharpCompletionItem item)
    {
        if (item.Container is not { } container)
        {
            return item;
        }

        string? meaning = container == StepCodeDocs.StepCallType
            ? StepCodeDocs.CSharpMeaning(item.Label)
            : ArgsTypes.TryGetValue(container, out Type? type) ? HookDocs.CSharpMeaning(type, item.Label) : null;
        return meaning == null ? item : item with { Documentation = meaning };
    }

    /// <summary>The validator and result validator skeletons: C# methods for <c>csharp/shared.cs</c> and JavaScript functions for a library.</summary>
    public static IReadOnlyList<CodeSnippetDto> Snippets() =>
    [
        Snippet("validator", HookKinds.StepValidator, "Validador del step (validators:): rechaza un resultado y el step reintenta.", "Validator", typeof(AITaskAgent.Core.Hooks.ValidateArgs)),
        Snippet("resultValidator", HookKinds.ResultValidator, "Validador de resultado (resultValidators:): validación estructural del valor.", "ResultValidator", typeof(AITaskAgent.Core.Hooks.ResultValidateArgs)),
        JsSnippet("jsValidator", HookKinds.StepValidator, "Validador en JavaScript (validators: js:<librería>.<función>).", result: false),
        JsSnippet("jsResultValidator", HookKinds.ResultValidator, "Validador de resultado en JavaScript (resultValidators: js:<librería>.<función>).", result: true),
    ];

    private static CodeSnippetDto JsSnippet(string name, string kind, string description, bool result)
        => new(name, kind, description, JsValidatorDocs.Header(result), JsValidatorDocs.Stub(result))
        {
            Language = "javascript",
            Members = JsValidatorDocs.MembersFor(result),
            Help = result ? HelpTopics.ResultValidator : HelpTopics.Validator,
        };

    private static CodeSnippetDto Snippet(string name, string kind, string description, string attribute, Type args)
    {
        string header = HookDocs.CSharpHeader(args);
        string code = header + "\n"
            + $"[{attribute}(Description = \"Describe qué comprueba\")]\n"
            + $"public static {HookDocs.ValidatorReturnType} {PlaceholderName}({args.Name} args)\n"
            + "{\n"
            + $"    return Task.FromResult<{HookDocs.ValidatorReturnType[5..^1]}>((true, null));\n"
            + "}";
        return new CodeSnippetDto(name, kind, description, header, code)
        {
            Help = kind == HookKinds.ResultValidator ? HelpTopics.ResultValidator : HelpTopics.Validator,
        };
    }
}
