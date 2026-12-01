using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.CSharp;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.Script.Steps;
using Microsoft.Extensions.DependencyInjection;
using NJsonSchema;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json.Nodes;
using AITaskAgent.NugetLoader;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Plugins;

namespace WorkflowDesigner.Core.Catalog;

/// <summary>
/// The step types and plugins of the engine the designer drives, as <see cref="CatalogDto"/>, plus what the reader
/// and the validator need per tag (step type, container properties, parameter types).
/// </summary>
public sealed class StepCatalog
{
    /// <summary>Keys every step may carry that are not step properties.</summary>
    public static readonly IReadOnlySet<string> StructuralKeys =
        new HashSet<string>(["id", "type", "dependsOn", "inputSchema", "outputSchema", "hooks", "validators", "resultValidators"], StringComparer.Ordinal);

    /// <summary>Tag assumed for a step with <c>steps</c> and no <c>type</c>.</summary>
    public const string ImplicitGroupTag = "GroupStep";

    private readonly Func<State> _build;
    private readonly Lock _refreshLock = new();
    private State _state;

    /// <summary>What the Core knows about one registered tag.</summary>
    /// <param name="Tag">Registered tag.</param>
    /// <param name="Type">Step class.</param>
    /// <param name="Containers">Container properties by YAML key.</param>
    /// <param name="ParameterTypes">Declared JSON type of each non-container property by YAML key.</param>
    public sealed record StepTypeInfo(
        string Tag,
        Type Type,
        IReadOnlyDictionary<string, ContainerKind> Containers,
        IReadOnlyDictionary<string, JsonObjectType> ParameterTypes);

    /// <summary>One immutable picture of the catalog: <see cref="Refresh"/> swaps it whole, so a reader never sees half of one.</summary>
    private sealed record State(CatalogDto Dto, IReadOnlyDictionary<string, StepTypeInfo> Types, long Revision);

    private StepCatalog(Func<State> build, PluginService? plugins)
    {
        _build = build;
        _state = build();
        Plugins = plugins;
    }

    /// <summary>The plugin service of the workspace (architecture §25.9), or null when the host has none (a catalog built from a registry, a test).</summary>
    public PluginService? Plugins { get; }

    /// <summary>The catalog DTO of the current picture (the same object until the next <see cref="Refresh"/>).</summary>
    public CatalogDto Catalog => Volatile.Read(ref _state).Dto;

    /// <summary>How many times the catalog was refreshed (0 = as built).</summary>
    public long Revision => Volatile.Read(ref _state).Revision;

    /// <summary>Looks up a tag (case-sensitive, like the registry).</summary>
    public bool TryGet(string tag, out StepTypeInfo info) => Volatile.Read(ref _state).Types.TryGetValue(tag, out info!);

    /// <summary>Info for a step's tag, the implicit group when it has none; null when the tag is not registered.</summary>
    public StepTypeInfo? Find(string? tag) => Volatile.Read(ref _state).Types.GetValueOrDefault(tag ?? ImplicitGroupTag);

    /// <summary>The tag a step class is registered under (the first, in tag order, when several share it); null when none is.</summary>
    public string? TagOf(Type stepType)
        => Volatile.Read(ref _state).Types.Where(kv => kv.Value.Type == stepType).Select(kv => kv.Key).Order(StringComparer.Ordinal).FirstOrDefault();

    /// <summary>
    /// Builds the catalog again with the logic it was created with (<see cref="Create"/>: a new engine collection, so the plugins
    /// loaded since then are in it; <see cref="FromRegistry"/>: the same registry, read again) and swaps it in place: every service that
    /// holds this instance sees the new one. Safe to call from any thread; two refreshes run one after the other, so the last one wins with
    /// the newest registry. Nothing is ever removed from a registry, so a refreshed catalog only adds tags. Does nothing on a
    /// <see cref="Snapshot"/>.
    /// </summary>
    public void Refresh()
    {
        lock (_refreshLock)
        {
            State next = _build();
            Volatile.Write(ref _state, next with { Revision = Volatile.Read(ref _state).Revision + 1 });
        }
    }

    /// <summary>
    /// A catalog frozen on the current picture, for an operation that reads it several times (reading a document, a validation, the
    /// preparation of a run) and must not see a <see cref="Refresh"/> halfway.
    /// </summary>
    public StepCatalog Snapshot()
    {
        State state = Volatile.Read(ref _state);
        return new StepCatalog(() => state, Plugins);
    }

    /// <summary>
    /// Builds the catalog of the engine collection the Core uses (with <see cref="WorkflowDesignerOptions.ConfigureEngineServices"/> and the
    /// plugins of the workspace's <see cref="PluginService"/>, when the host created one).
    /// </summary>
    public static StepCatalog Create(WorkflowDesignerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        PluginService? plugins = PluginService.Of(options);
        return new StepCatalog(() =>
        {
            ServiceCollection services = EngineServices.Create(options, environment: null, LlmServiceMode.None);
            return Build(services.GetOrAddStepRegistry(), plugins);
        }, plugins);
    }

    /// <summary>Builds the catalog of a registry (and the plugins of <paramref name="plugins"/>, when given).</summary>
    public static StepCatalog FromRegistry(IStepRegistry registry, PluginService? plugins = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return new StepCatalog(() => Build(registry, plugins), plugins);
    }

    /// <summary>
    /// The picture of <paramref name="registry"/>. A step type that cannot be described (a property of a type from a missing assembly, an
    /// attribute whose constructor throws: a step package the loader registered before it checked this) is left out and listed in
    /// <see cref="CatalogDto.PluginProblems"/> with code <c>step-describe-failed</c>, its tag as <c>step</c> and its assembly as <c>folder</c>,
    /// instead of failing the catalog (and every host that builds one at start).
    /// </summary>
    private static State Build(IStepRegistry registry, PluginService? plugins)
    {
        Dictionary<string, StepTypeInfo> types = new(StringComparer.Ordinal);
        List<StepTypeDto> steps = [];
        List<PluginProblemDto> stepProblems = [];

        foreach ((string tag, Type type) in registry.GetRegisteredTypes().OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            try
            {
                (StepTypeDto dto, StepTypeInfo info) = DescribeStep(registry, tag, type);
                steps.Add(dto);
                types[tag] = info;
            }
            catch (Exception ex)
            {
                PluginIdentity? owner = PluginIdentity.Of(type);
                stepProblems.Add(new PluginProblemDto(owner?.Id, owner?.Version, "step-describe-failed",
                    $"Step '{tag}' ({type.FullName}) could not be described and is left out of the catalog: {ex.GetBaseException().Message}",
                    type.Assembly.GetName().Name, tag));
            }
        }

        PluginListDto? listed = plugins?.Describe();
        IReadOnlyList<PluginDto> pluginDtos = listed == null ? [] : [.. listed.Plugins.Where(p => plugins!.FindLoaded(p.Id) != null)];

        LlmCatalogDto llm = new([.. EngineServices.KnownLlmServices.Keys.Select(DescribeServiceType)]);
        TimeoutDefaultsDto timeouts = new(
            TimeoutSettings.DefaultWorkflowSeconds,
            TimeoutSettings.DefaultStepSeconds,
            TimeoutSettings.MaxSeconds,
            [.. types.Values.Where(t => t.Containers.Count > 0).Select(t => t.Tag).Order(StringComparer.Ordinal)]);

        return new State(new CatalogDto(steps, pluginDtos, llm, timeouts, [.. listed?.Problems ?? [], .. stepProblems]), types, 0);
    }

    /// <summary>A service type with what its LLM service says about itself: the schema of a provider that uses it and whether it lists models.</summary>
    private static ServiceTypeDto DescribeServiceType(string name)
    {
        LlmProviderDescription description = LlmServiceDescriptions.Describe(name);
        return new ServiceTypeDto(
            name,
            description.CanListModels,
            description.AllowsCustomModel,
            ToJson(description.Schema) ?? new JsonObject { ["type"] = "object" });
    }

    /// <summary>The catalog entry and the reader's info of one registered step type (throws when the type cannot be described).</summary>
    private static (StepTypeDto Dto, StepTypeInfo Info) DescribeStep(IStepRegistry registry, string tag, Type type)
    {
        StepDescription description = registry.Describe(tag);
        IReadOnlyDictionary<string, (PropertyInfo Property, ContainerKind Kind)> containers = ContainerDetection.Find(type);

        JsonObject parameters = ToJson(description.Parameters) ?? new JsonObject { ["type"] = "object" };
        List<string> removed = [.. containers.Keys, .. StructuralKeys];
        if (parameters["properties"] is JsonObject properties)
        {
            removed.ForEach(key => properties.Remove(key));
            AddEditorHints(type, properties);
            DescribeTimeout(properties);
        }

        if (parameters["required"] is JsonArray required)
        {
            foreach (JsonNode? item in required.Where(i => removed.Contains(i?.GetValue<string>() ?? "")).ToList())
            {
                required.Remove(item);
            }
        }

        Dictionary<string, JsonObjectType> parameterTypes = new(StringComparer.Ordinal);
        foreach ((string key, JsonSchemaProperty property) in description.Parameters?.Properties ?? new Dictionary<string, JsonSchemaProperty>())
        {
            if (!removed.Contains(key))
            {
                parameterTypes[key] = property.Enumeration.Count > 0 ? JsonObjectType.String : property.Type;
            }
        }

        List<string> structural = ["dependsOn"];
        if (typeof(IJsonSchemaStep).IsAssignableFrom(type))
        {
            structural.AddRange(["inputSchema", "outputSchema"]);
        }

        IReadOnlyList<HookSlot> hookSlots = HookSlots.For(type);
        if (typeof(StepBase).IsAssignableFrom(type))
        {
            structural.AddRange(["hooks", "validators", "resultValidators"]);
        }

        StepTypeDto dto = new(
            tag,
            description.Description ?? string.Empty,
            CategoryOf(type),
            parameters,
            [.. containers.Select(c => new ContainerDto(
                c.Key,
                c.Value.Kind == ContainerKind.List ? "list" : "map",
                c.Value.Property.GetCustomAttribute<DescriptionAttribute>()?.Description,
                typeof(ParallelStep).IsAssignableFrom(type) && c.Key == "branches" ? "parallel" : "sequential"))],
            structural,
            [.. hookSlots.Select(h => HookStubs.Describe(type, h))],
            PluginIdentity.Of(type) is { } origin ? new PluginOriginDto(origin.Id, origin.Version, PluginIdentity.OriginText(origin.Origin)) : null)
        {
            // Only the engine's own code steps have a topic: a plugin's step that reuses the tag of a help file does not get it.
            Help = type == typeof(AITaskAgent.Script.Steps.ScriptStep) || IsCSharpStep(type) ? HelpTopics.ForStep(tag) : null,
        };

        StepTypeInfo info = new(tag, type, containers.ToDictionary(c => c.Key, c => c.Value.Kind, StringComparer.Ordinal), parameterTypes);
        return (dto, info);
    }

    /// <summary>
    /// Step classes of the core that act on the host machine instead of on the flow: category <c>system</c>. A rule per
    /// type (the assembly alone would put them in <c>flow</c>); a future step of this kind is added here, and to
    /// <see cref="ExecCommands"/> when a package must be trusted to run it.
    /// </summary>
    private static readonly IReadOnlySet<Type> SystemSteps = new HashSet<Type> { typeof(ExecStep) };

    /// <summary>True when <paramref name="type"/> is a step of the <c>system</c> category.</summary>
    internal static bool IsSystemStep(Type type) => SystemSteps.Contains(type);

    /// <summary>True when <paramref name="type"/> runs an external program (<see cref="ExecStep"/>): what a package is trusted for.</summary>
    internal static bool IsExecStep(Type type) => type == typeof(ExecStep);

    /// <summary>True when <paramref name="type"/> is the C# step (<see cref="CSharpStep"/>): its code is part of what a package is trusted for.</summary>
    internal static bool IsCSharpStep(Type type) => type == typeof(CSharpStep);

    /// <summary>
    /// <c>system</c> for the steps in <see cref="SystemSteps"/>, else <c>flow</c> for the core's steps, <c>llm</c> for the LLM
    /// extension's, <c>script</c> for the JavaScript extension's, <c>csharp</c> for the C# extension's, <c>other</c> for anything else (decided by the assembly
    /// that defines the step).
    /// </summary>
    internal static string CategoryOf(Type type)
    {
        Assembly assembly = type.Assembly;
        return IsSystemStep(type) ? StepCategories.System
            : assembly == typeof(GroupStep).Assembly ? StepCategories.Flow
            : assembly == typeof(LlmExtension).Assembly ? StepCategories.Llm
            : assembly == typeof(ScriptStep).Assembly ? StepCategories.Script
            : assembly == typeof(CSharpStep).Assembly ? StepCategories.CSharp
            : StepCategories.Other;
    }

    /// <summary>
    /// <c>x-editor</c> hints (a JSON Schema extension the frontend reads to pick an editor): JavaScript for a script
    /// step's <c>script</c> (and <c>uses</c>/<c>allow</c>: names of the package's libraries and of host functions), template for an LLM step's prompts, tools for an LLM step's <c>tools</c> (names from <c>GET /api/tools</c>).
    /// </summary>
    private static void AddEditorHints(Type type, JsonObject properties)
    {
        string category = CategoryOf(type);
        foreach ((string key, JsonNode? node) in properties)
        {
            string? hint = (category, key) switch
            {
                (StepCategories.Script, "script") => "code:javascript",
                (StepCategories.Script, "uses") => "script-libraries",
                (StepCategories.Script, "allow") => "script-host",
                (StepCategories.CSharp, "code") => "code:csharp",
                (StepCategories.Llm, "userPrompt" or "systemPrompt") => "template",
                (StepCategories.Llm, "tools") => "tools",
                _ => null
            };

            if (hint != null && node is JsonObject property)
            {
                property["x-editor"] = hint;
            }

            if (type == typeof(ExecStep) && node is JsonObject exec)
            {
                DescribeExecProperty(key, exec);
            }
        }
    }

    /// <summary>
    /// What the framework's schema of <see cref="ExecStep"/> does not say and the inspector needs: <c>inheritEnvironment</c> is
    /// one of two values (the schema gives a plain string), <c>args</c> and <c>okExitCodes</c> are typed lists, and <c>executable</c> is a literal (<c>x-literal</c>: the editor warns
    /// that templates are not accepted there).
    /// </summary>
    private static void DescribeExecProperty(string key, JsonObject property)
    {
        switch (key)
        {
            case "inheritEnvironment":
                property["type"] = "string";
                property["enum"] = new JsonArray(ExecStep.InheritMinimal, ExecStep.InheritAll);
                property["default"] = ExecStep.InheritMinimal;
                break;
            case "executable":
                property["x-literal"] = true;
                break;
            case "args":
                // The framework's schema has no type for arrays: the inspector needs the item type to pick its editor.
                property["type"] ??= "array";
                property["items"] ??= new JsonObject { ["type"] = "string" };
                break;
            case "okExitCodes":
                property["type"] ??= "array";
                property["items"] ??= new JsonObject { ["type"] = "integer" };
                break;
        }
    }

    /// <summary>
    /// The step's <c>timeout</c> (a <c>TimeSpan</c> in the framework, a schema with no type) as the designer edits it: whole seconds
    /// from 1, empty meaning no limit of its own (the <c>Timeouts</c> of the configuration apply). The YAML carries a duration;
    /// <see cref="Documents.StepTimeout"/> converts both ways.
    /// </summary>
    private static void DescribeTimeout(JsonObject properties)
    {
        if (properties.ContainsKey(Documents.StepTimeout.Key))
        {
            properties[Documents.StepTimeout.Key] = new JsonObject
            {
                ["type"] = "integer",
                ["minimum"] = 1,
                ["description"] = "Límite de tiempo del step, en segundos (entero, mínimo 1). Vacío: usa el de la pestaña «Tiempos».",
                ["x-editor"] = "seconds"
            };
        }
    }

    private static JsonObject? ToJson(JsonSchema? schema)
        => schema == null ? null : JsonNode.Parse(schema.ToJson()) as JsonObject;
}
