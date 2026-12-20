using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Engine;
using System.Text.Json.Serialization;

namespace WorkflowDesigner.Core.Catalog;

/// <summary>What the designer can place and configure (architecture §5, <c>GET /api/catalog</c>).</summary>
/// <param name="Steps">Registered step types.</param>
/// <param name="Plugins">The plugins loaded in this process (architecture §25.9), with their configuration schema.</param>
/// <param name="Llm">What the engine knows about LLM providers (<c>ServiceType</c> values).</param>
/// <param name="Timeouts">The defaults of the <c>Timeouts</c> section of a configuration.</param>
/// <param name="PluginProblems">Problems of the plugins (store, load, trust) and step types that could not be described; empty when none.</param>
public sealed record CatalogDto(
    [property: JsonPropertyName("steps")] IReadOnlyList<StepTypeDto> Steps,
    [property: JsonPropertyName("plugins")] IReadOnlyList<WorkflowDesigner.Core.Plugins.PluginDto> Plugins,
    [property: JsonPropertyName("llm")] LlmCatalogDto? Llm = null,
    [property: JsonPropertyName("timeouts")] TimeoutDefaultsDto? Timeouts = null,
    [property: JsonPropertyName("pluginProblems")] IReadOnlyList<WorkflowDesigner.Core.Plugins.PluginProblemDto>? PluginProblems = null);

/// <summary>The LLM services the engine registers.</summary>
/// <param name="ServiceTypes">The <c>ServiceType</c> values a provider can take (the keys the engine registers).</param>
public sealed record LlmCatalogDto(
    [property: JsonPropertyName("serviceTypes")] IReadOnlyList<ServiceTypeDto> ServiceTypes);

/// <summary>A <c>ServiceType</c> a provider can take, as its LLM service describes itself (<c>ILlmService.Describe</c>).</summary>
/// <param name="Name">The value written in <c>Providers.&lt;name&gt;.ServiceType</c>.</param>
/// <param name="ListsModels">True when <c>POST /api/packages/{id}/providers/{name}/models</c> can ask this service for its models.</param>
/// <param name="AllowsCustomModel">
/// With <paramref name="ListsModels"/>: true when a model that is not in the list may be used (the list is offered with free entry), false when
/// the service only works with the models it lists (a closed list). It says nothing when the service lists no models: the model is typed.
/// </param>
/// <param name="Schema">
/// JSON Schema of a provider that uses this service, as the framework emits it (<c>LlmProviderSchema</c>): one flat property per setting, named
/// by its configuration key, with <c>x-path</c> (where it lives: <c>BaseUrl</c>, <c>ApiKey</c>, <c>ApiVersion</c>, <c>Inference.&lt;Typed&gt;</c>,
/// <c>Inference.Options.&lt;Key&gt;</c>), <c>x-scope</c> (<c>provider</c> / <c>profile</c> / <c>step</c>; the former <c>role</c> means <c>profile</c>), <c>x-secret</c>, and the standard
/// <c>required</c>, <c>default</c>, <c>description</c>, <c>type</c>, <c>enum</c>; <c>additionalProperties: false</c> on the root when the service
/// ignores the options it does not list.
/// </param>
public sealed record ServiceTypeDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("listsModels")] bool ListsModels,
    [property: JsonPropertyName("allowsCustomModel")] bool AllowsCustomModel,
    [property: JsonPropertyName("schema")] JsonObject Schema);

/// <summary>Defaults and bounds of the <c>Timeouts</c> section (all in whole seconds).</summary>
/// <param name="DefaultWorkflowSeconds">Applies when <c>DefaultWorkflowTimeout</c> is absent.</param>
/// <param name="DefaultStepSeconds">Applies to a step type with no entry of its own, when <c>DefaultStepTimeout</c> is absent.</param>
/// <param name="MaxSeconds">Largest value accepted.</param>
/// <param name="ContainerTags">Step types that hold other steps: with no entry of their own they get the workflow limit, not the step one.</param>
public sealed record TimeoutDefaultsDto(
    [property: JsonPropertyName("defaultWorkflowSeconds")] int DefaultWorkflowSeconds,
    [property: JsonPropertyName("defaultStepSeconds")] int DefaultStepSeconds,
    [property: JsonPropertyName("maxSeconds")] int MaxSeconds,
    [property: JsonPropertyName("containerTags")] IReadOnlyList<string> ContainerTags);

/// <summary>A registered step type.</summary>
/// <param name="Tag">The <c>type:</c> value.</param>
/// <param name="Description">The class's <c>[Description]</c>, or empty.</param>
/// <param name="Category"><c>flow</c>, <c>llm</c>, <c>script</c> or <c>other</c>.</param>
/// <param name="Parameters">JSON Schema of the configurable properties (<c>IStepRegistry.Describe</c>) without containers and structural keys.</param>
/// <param name="Containers">Properties that hold child steps.</param>
/// <param name="Structural">Structural keys the step accepts besides <c>id</c>/<c>type</c>.</param>
/// <param name="HookSlots">Slots the step accepts under <c>hooks:</c>; empty when it does not derive from <c>StepBase</c>.</param>
/// <param name="Plugin">The plugin the step comes from (architecture §25.9); absent for the engine's and the host's own steps.</param>
public sealed record StepTypeDto(
    [property: JsonPropertyName("tag")] string Tag,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("parameters")] JsonObject Parameters,
    [property: JsonPropertyName("containers")] IReadOnlyList<ContainerDto> Containers,
    [property: JsonPropertyName("structural")] IReadOnlyList<string> Structural,
    [property: JsonPropertyName("hookSlots")] IReadOnlyList<HookSlotDto>? HookSlots = null,
    [property: JsonPropertyName("plugin")] WorkflowDesigner.Core.Plugins.PluginOriginDto? Plugin = null)
{
    /// <summary>
    /// The help topic of the step's code (<c>GET /api/help/{topic}</c>, Markdown): <c>step.ScriptStep</c>, <c>step.CSharpStep</c>; absent for
    /// a type without one. Additive (2026-11-17).
    /// </summary>
    [JsonPropertyName("help")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Help { get; init; }
}

/// <summary>A <c>hooks:</c> slot of a step type (architecture §14).</summary>
/// <param name="Name">Slot name (the key under <c>hooks:</c>).</param>
/// <param name="Signature">Delegate signature as text.</param>
/// <param name="Description">What the slot is for.</param>
/// <param name="ReturnType">Return type of the delegate as C# source (nullable annotations and tuple names included), to write a method that binds to the slot.</param>
/// <param name="Parameters">Parameters of the delegate as C# source, in order.</param>
/// <param name="UnitCompatible">False when a type of the signature lives in an assembly the package's C# unit does not reference, so a method for the slot would not compile there.</param>
/// <param name="Header">The comment block a C# method for the slot starts with (<c>//</c> lines joined with <c>\n</c>, no trailing newline): only the structure of <c>args</c>, one line per member with its type and access (<c>HookDocs</c>).</param>
/// <remarks>
/// Since 2026-10-23 <paramref name="Signature"/>, <paramref name="ReturnType"/> and <paramref name="Parameters"/> describe the form the designer
/// writes: for an around slot, the "after" form <c>Func&lt;TArgs, Task&gt;</c> (no <c>next</c>); <see cref="Signatures"/> lists every form the
/// engine binds (the around one too).
/// </remarks>
public sealed record HookSlotDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("signature")] string Signature,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("returnType")] string? ReturnType = null,
    [property: JsonPropertyName("parameters")] IReadOnlyList<HookParameterDto>? Parameters = null,
    [property: JsonPropertyName("unitCompatible")] bool? UnitCompatible = null,
    [property: JsonPropertyName("header")] string? Header = null)
{
    /// <summary>Every signature a registered hook may have to bind to the slot (the after form first, then the around form). Additive.</summary>
    [JsonPropertyName("signatures")] public IReadOnlyList<string> Signatures { get; init; } = [];

    /// <summary>The languages a hook of the slot can be written in: <c>csharp</c>, and <c>javascript</c> when the slot takes one. Additive.</summary>
    [JsonPropertyName("languages")] public IReadOnlyList<string> Languages { get; init; } = ["csharp"];

    /// <summary>Why the slot is C#-only (its arguments are objects with behaviour, or it is synchronous); null when it takes JavaScript. Additive.</summary>
    [JsonPropertyName("jsUnsupported")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JsUnsupported { get; init; }

    /// <summary>The comment block a JavaScript function for the slot starts with: the structure of <c>args</c>. Null for a C#-only slot. Additive.</summary>
    [JsonPropertyName("jsHeader")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JsHeader { get; init; }

    /// <summary>The members of <c>args</c> of a JavaScript hook of the slot, for the completion of <c>args.</c>. Null for a C#-only slot. Additive.</summary>
    [JsonPropertyName("jsMembers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<JsMemberDto>? JsMembers { get; init; }

    /// <summary>The slot's help topic (<c>GET /api/help/{topic}</c>, Markdown). Additive.</summary>
    [JsonPropertyName("help")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Help { get; init; }
}

/// <summary>A parameter of a hook delegate, as C# source.</summary>
/// <param name="Type">Type as written in a method signature (qualified unless the unit already imports its namespace).</param>
/// <param name="Name">Parameter name (<c>args</c>, <c>next</c>).</param>
public sealed record HookParameterDto(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("name")] string Name);

/// <summary>A container property of a step type.</summary>
/// <param name="Name">YAML key (<c>steps</c>, <c>branches</c>, <c>cases</c>, <c>default</c>...).</param>
/// <param name="Kind"><c>list</c> (array of steps) or <c>map</c> (object of step arrays).</param>
/// <param name="Description">The property's <c>[Description]</c>, if any.</param>
/// <param name="Execution"><c>parallel</c> when the steps of the list run side by side (ParallelStep's
/// <c>branches</c>), <c>sequential</c> when they run one after the other.</param>
public sealed record ContainerDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("execution")] string Execution = "sequential");

/// <summary>Values of <see cref="StepTypeDto.Category"/>.</summary>
public static class StepCategories
{
    public const string Flow = "flow";
    public const string Llm = "llm";
    public const string Script = "script";

    /// <summary>The C# extension's steps: code that runs in the host process (a package that carries it has to be trusted).</summary>
    public const string CSharp = "csharp";

    /// <summary>Steps that act on the host machine (run a program): the ones a package must be trusted for.</summary>
    public const string System = "system";

    public const string Other = "other";
}
