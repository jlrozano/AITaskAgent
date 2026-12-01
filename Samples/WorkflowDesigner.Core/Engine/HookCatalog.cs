using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Core.Engine;

/// <summary>A named hook or validator a step may reference (<c>GET /api/hooks</c>, architecture §14.5).</summary>
/// <param name="Name">Name to write in the YAML.</param>
/// <param name="Kind"><c>hook</c> (a slot of <c>hooks:</c>), <c>stepValidator</c> (<c>validators:</c>) or <c>resultValidator</c> (<c>resultValidators:</c>).</param>
/// <param name="Signature">Delegate (or interface) signature as text.</param>
/// <param name="Description">What it does, when its registrant said.</param>
/// <param name="Source">Where it comes from: <c>host</c>, <c>di</c> or <c>unit:&lt;package&gt;</c>.</param>
public sealed record HookInfoDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("signature")] string Signature,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("source")] string Source);

/// <summary>
/// The hooks a package can use: the engine's plus the ones its C# unit declares (<c>GET /api/packages/{id}/hooks</c>, architecture §15.6).
/// </summary>
/// <param name="Hooks">Every hook and validator, sorted by name.</param>
/// <param name="Diagnostics">Why the unit's hooks are missing when its shared file does not compile (empty otherwise).</param>
/// <param name="ResponseTypes">Names of the classes of the unit marked <c>[ResponseType]</c>: schemas a step can name in <c>outputSchema</c> or <c>schema:</c>.</param>
public sealed record PackageHooksDto(
    [property: JsonPropertyName("hooks")] IReadOnlyList<HookInfoDto> Hooks,
    [property: JsonPropertyName("diagnostics")] IReadOnlyList<WorkflowError> Diagnostics,
    [property: JsonPropertyName("responseTypes")] IReadOnlyList<string>? ResponseTypes = null)
{
    /// <summary>
    /// The functions the JavaScript libraries of a run of the package export (its <c>scripts/</c>, the plugins' <c>js/</c> and the host's): each
    /// usable in <c>validators</c> and <c>resultValidators</c> as <c>js:&lt;library&gt;.&lt;function&gt;</c> (architecture §18.7).
    /// </summary>
    [JsonPropertyName("scriptFunctions")] public IReadOnlyList<ScriptFunctionDto> ScriptFunctions { get; init; } = [];

    /// <summary>Why a library offers no function (it does not compile or throws while loading), one line each.</summary>
    [JsonPropertyName("scriptProblems")] public IReadOnlyList<string> ScriptProblems { get; init; } = [];
}

/// <summary>Kinds of <see cref="HookInfoDto.Kind"/> as written on the wire.</summary>
public static class HookKinds
{
    /// <summary>A slot of <c>hooks:</c>.</summary>
    public const string Hook = "hook";

    /// <summary>An entry of <c>validators:</c>.</summary>
    public const string StepValidator = "stepValidator";

    /// <summary>An entry of <c>resultValidators:</c>.</summary>
    public const string ResultValidator = "resultValidator";

    internal static string Of(HookKind kind) => kind switch
    {
        HookKind.StepValidator => StepValidator,
        HookKind.ResultValidator => ResultValidator,
        _ => Hook
    };
}

/// <summary>
/// What the engine's <see cref="IHookRegistry"/> and its <see cref="IStepValidator"/> services offer: the named hooks a step
/// can bind. It reads a throw-away engine collection (the one of the catalog, with
/// <see cref="WorkflowDesignerOptions.ConfigureEngineServices"/>), so a host registers hooks the same way for the designer,
/// the validation and the runs.
/// </summary>
public sealed class HookCatalog(WorkflowDesignerOptions options)
{
    private readonly PackageUnits _units = new(options);

    /// <summary>
    /// <see cref="List"/> plus the hooks, validators and result validators of the package's C# unit (its shared file and schemas are
    /// compiled; step bodies do not declare hooks). A shared file that does not compile adds no hooks and reports why.
    /// </summary>
    public async Task<PackageHooksDto> ListForAsync(IPackageFolder package, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        IReadOnlyList<HookInfoDto> engine = List();
        (IReadOnlyList<ScriptFunctionDto> functions, IReadOnlyList<string> problems) = await PackageScripts.FunctionsAsync(options, package, cancellationToken);
        using PackageUnit unit = await _units.CompileSharedAsync(package, cancellationToken);
        if (!unit.Ok)
        {
            return new PackageHooksDto(engine, unit.Errors) { ScriptFunctions = functions, ScriptProblems = problems };
        }

        (IReadOnlyList<HookInfoDto> hooks, List<WorkflowError> clashes) = Validation.WorkflowCompiler.MergeHooks(engine, unit);
        return new PackageHooksDto(hooks, clashes, unit.SchemaNames) { ScriptFunctions = functions, ScriptProblems = problems };
    }

    /// <summary>Every hook and validator, sorted by name (a name is unique across kinds).</summary>
    public IReadOnlyList<HookInfoDto> List()
    {
        using ServiceProvider services = EngineServices.Create(options, environment: null, LlmServiceMode.None).BuildServiceProvider();
        List<HookInfoDto> hooks = [];
        if (services.GetService<IHookRegistry>() is { } registry)
        {
            hooks.AddRange(registry.List().Select(h => new HookInfoDto(
                h.Name, HookKinds.Of(h.Kind), HookSignatures.Describe(h.DelegateType), h.Description, h.Source)));
        }

        // IStepValidator services are referenced by Id (the same rule as the factory's binder).
        foreach (IStepValidator validator in services.GetServices<IStepValidator>())
        {
            if (!hooks.Any(h => h.Name == validator.Id))
            {
                hooks.Add(new HookInfoDto(validator.Id, HookKinds.StepValidator, nameof(IStepValidator), null, "di"));
            }
        }

        return [.. hooks.OrderBy(h => h.Name, StringComparer.Ordinal)];
    }
}

/// <summary>Signature text of a hook delegate as the designer shows it: C# keywords and tuples (<c>Func&lt;ValidateArgs, Task&lt;(bool IsValid, string? Error)&gt;&gt;</c>).</summary>
internal static class HookSignatures
{
    public static string Describe(Type type)
    {
        if (type == typeof(bool))
        {
            return "bool";
        }

        if (type == typeof(string))
        {
            return "string";
        }

        if (!type.IsGenericType)
        {
            return type.Name;
        }

        Type[] arguments = type.GetGenericArguments();
        if (type.FullName?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) == true)
        {
            return "(" + string.Join(", ", arguments.Select(Describe)) + ")";
        }

        return type.Name[..type.Name.IndexOf('`')] + "<" + string.Join(", ", arguments.Select(Describe)) + ">";
    }
}
