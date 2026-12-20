using AITaskAgent.CSharp;
using AITaskAgent.YAML.Execution;
using AITaskAgent.YAML.Schemas;
using AITaskAgent.YAML.Steps;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Validation;

/// <summary>
/// The checks shared by validation and runs: what the designer checks itself before compiling, and the compilation
/// with the real factory, its error turned into a <see cref="WorkflowError"/> located with the YAML's line map.
/// </summary>
internal static partial class WorkflowCompiler
{
    /// <summary>
    /// The environment the engine of a validation or a run gets: API keys decrypted in memory. A key that cannot be
    /// decrypted only matters to a workflow with LLM steps (the same rule as the other environment errors): without
    /// them the stored environment is used as it is and no key is ever read.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is not a JSON object.</exception>
    /// <exception cref="ApiKeyDecryptionException">A key does not decrypt and the workflow has LLM steps.</exception>
    public static JsonObject? EngineEnvironment(ConfigStore store, WorkflowDocument document, StepCatalog catalog)
    {
        // Specification case 18: a workflow without LLM steps (and so without tools) never reads a key, so it neither needs
        // the master password nor pays the key derivation.
        if (!UsesLlm(document, catalog))
        {
            return store.ReadRaw();
        }

        return store.ReadForEngine(includeMcpSecrets: UsesTools(document, catalog));
    }

    /// <summary>True when some step (nested ones included) is an LLM step.</summary>
    public static bool UsesLlm(WorkflowDocument document, StepCatalog catalog)
        => document.AllSteps().Any(s => catalog.Find(s.Type) is { } info && typeof(YamlLlmStep).IsAssignableFrom(info.Type));

    /// <summary>
    /// What the factory does not see or reports one at a time: empty, repeated or <c>/</c> ids, schemas missing from the
    /// workspace, LLM profiles missing from the environment (and an invalid environment when the workflow uses an LLM step).
    /// </summary>
    /// <summary>True when some LLM step names tools (<c>tools: [...]</c>): only then are the tools built.</summary>
    public static bool UsesTools(WorkflowDocument document, StepCatalog catalog)
        => document.AllSteps().Any(s => IsLlmStep(s, catalog) && s.Properties["tools"] is JsonArray { Count: > 0 });

    private static bool IsLlmStep(StepNode step, StepCatalog catalog)
        => catalog.Find(step.Type) is { } info && typeof(YamlLlmStep).IsAssignableFrom(info.Type);

    /// <param name="document">The workflow.</param>
    /// <param name="map">Lines of its YAML.</param>
    /// <param name="catalog">Registered steps.</param>
    /// <param name="schemaNames">Schemas of the workspace.</param>
    /// <param name="environment">The engine's environment.</param>
    /// <param name="toolNames">Tools available to the run (null: tools are not checked, the workflow names none).</param>
    /// <param name="toolProblems">Why some tools may be missing (an MCP server that did not answer), added to an unknown-tool error.</param>
    /// <param name="ambiguousTools">Tool names offered both by a plugin and by an MCP server of the package (name → who offers it):
    /// a step that names one is an error with code <c>tool_ambiguous</c>.</param>
    public static List<WorkflowError> PreCheck(
        WorkflowDocument document, YamlLineMap map, StepCatalog catalog, IReadOnlyCollection<string> schemaNames, JsonObject? environment,
        IReadOnlyCollection<string>? toolNames = null, IReadOnlyList<string>? toolProblems = null, IReadOnlyDictionary<string, string>? ambiguousTools = null)
    {
        List<WorkflowError> errors = [];
        Dictionary<string, StepNode> seen = new(StringComparer.Ordinal);
        HashSet<string> schemas = new(schemaNames.Select(SchemaRegistry.Normalize), StringComparer.OrdinalIgnoreCase);
        bool usesLlm = false;

        foreach (StepNode step in document.AllSteps())
        {
            string id = step.Id ?? string.Empty;
            if (string.IsNullOrWhiteSpace(id))
            {
                errors.Add(new WorkflowError("A step has no id. Every step needs a unique id.", map.LineOf(step)));
            }
            else if (id.Contains('/'))
            {
                errors.Add(new WorkflowError($"Step id '{id}' must not contain '/': it separates step paths.", map.LineOf(step, "id"), StepId: id));
            }
            else if (!seen.TryAdd(id, step))
            {
                errors.Add(new WorkflowError(
                    $"Duplicate step id '{id}' (first used at line {map.LineOf(seen[id])}). Ids must be unique in the whole workflow, nested steps included.",
                    map.LineOf(step, "id"), StepId: id));
            }

            // The timeout of any step is whole seconds in the document; checked before the factory sees it (it would only say it cannot convert).
            if (step.Properties[StepTimeout.Key] is { } timeout && !StepTimeout.TryGetSeconds(timeout, out _))
            {
                errors.Add(new WorkflowError(
                    $"Step '{id}': timeout {timeout.ToJsonString()} is not valid: it must be a whole number of seconds from 1 (or a duration such as 00:01:30 in the YAML).",
                    map.LineOf(step, StepTimeout.Key), StepId: id));
            }

            foreach ((string key, string? name) in new[] { ("inputSchema", step.InputSchema), ("outputSchema", step.OutputSchema) })
            {
                if (name != null && !schemas.Contains(SchemaRegistry.Normalize(name)))
                {
                    string available = schemas.Count > 0 ? string.Join(", ", schemas.Order(StringComparer.OrdinalIgnoreCase)) : "(none)";
                    errors.Add(new WorkflowError(
                        $"Step '{id}': {key} '{name}' does not exist in the workspace schemas. Available schemas: {available}.",
                        map.LineOf(step, key), StepId: id));
                }
            }

            if (catalog.Find(step.Type) is { } info && typeof(YamlLlmStep).IsAssignableFrom(info.Type))
            {
                usesLlm = true;
                // The designer has no catalog of agents (.md): a step's profileName can only name a profile of the environment.
                string profile = step.Properties["profileName"] is JsonValue value && value.TryGetValue(out string? named) && !string.IsNullOrWhiteSpace(named)
                    ? named
                    : ConfigStore.DefaultProfile(environment);
                IReadOnlyCollection<string> profiles = ConfigStore.ProfileNames(environment);
                if (!profiles.Contains(profile, StringComparer.OrdinalIgnoreCase))
                {
                    string available = profiles.Count > 0 ? string.Join(", ", profiles) : "(none configured)";
                    errors.Add(new WorkflowError(
                        $"Step '{id}': LLM profile '{profile}' is not configured in the environment. Available profiles: {available}.",
                        map.LineOf(step, step.Properties.ContainsKey("profileName") ? "profileName" : null), StepId: id));
                }
            }
        }

        if (usesLlm && environment != null)
        {
            errors.AddRange(ConfigStore.Validate(environment).Select(e => new WorkflowError("Environment: " + e)));
        }

        // Every run may store a context (suspension) or a conversation and applies the time limits; tools only matter to a workflow that names some.
        errors.AddRange(EnvironmentSections.ValidateStorage(environment).Select(e => new WorkflowError("Environment: " + e)));
        errors.AddRange(EnvironmentSections.ValidateTimeouts(environment).Select(e => new WorkflowError("Environment: " + e)));
        if (UsesTools(document, catalog))
        {
            errors.AddRange(EnvironmentSections.ValidateFileTools(environment).Select(e => new WorkflowError("Environment: " + e)));
            errors.AddRange(EnvironmentSections.ValidateMcp(environment).Select(e => new WorkflowError("Environment: " + e)));
            if (toolNames != null)
            {
                errors.AddRange(CheckToolNames(document, map, catalog, toolNames, toolProblems ?? [], ambiguousTools));
            }
        }

        return errors;
    }

    /// <summary>
    /// Each name in an LLM step's <c>tools</c> must be an available tool (ignoring case, as the step resolves them). <paramref name="toolNames"/> holds
    /// the bare names and the qualified ones (<c>FileTools:view_file</c>); <paramref name="ambiguous"/> is keyed by bare name, so a qualified name
    /// is never ambiguous: it is the way out of <c>tool_ambiguous</c>.
    /// </summary>
    private static IEnumerable<WorkflowError> CheckToolNames(
        WorkflowDocument document, YamlLineMap map, StepCatalog catalog, IReadOnlyCollection<string> toolNames, IReadOnlyList<string> problems,
        IReadOnlyDictionary<string, string>? ambiguous)
    {
        Dictionary<string, string> twice = new(ambiguous ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        HashSet<string> available = new(toolNames, StringComparer.OrdinalIgnoreCase);
        string list = available.Count > 0 ? string.Join(", ", available.Order(StringComparer.OrdinalIgnoreCase)) : "(none)";
        string why = problems.Count > 0 ? " " + string.Join(" ", problems) : string.Empty;

        foreach (StepNode step in document.AllSteps().Where(s => IsLlmStep(s, catalog)))
        {
            if (step.Properties["tools"] is not JsonArray tools)
            {
                continue;
            }

            foreach (JsonNode? item in tools)
            {
                string? name = item is JsonValue value && value.TryGetValue(out string? text) ? text : null;
                if (string.IsNullOrWhiteSpace(name) || !available.Contains(name.Trim()))
                {
                    yield return new WorkflowError(
                        $"Step '{step.Id}': tool '{name ?? item?.ToJsonString()}' is not available. Available tools: {list}.{why}",
                        map.LineOf(step, "tools"), StepId: step.Id);
                }
                else if (twice.TryGetValue(name.Trim(), out string? owners))
                {
                    yield return new WorkflowError(
                        $"Step '{step.Id}': tool '{name.Trim()}' is ambiguous: {owners} offer a tool with that name. Rename or disable one of them "
                        + "(the MCP server) or uninstall the plugin.",
                        map.LineOf(step, "tools"), StepId: step.Id, Code: "tool_ambiguous");
                }
            }
        }
    }

    /// <summary>
    /// The registry's hooks plus the unit's, as the checks list them; a name registered by both is an error (never a silent shadowing), and
    /// the unit's one is left out so the checks still have a unique name per hook.
    /// </summary>
    internal static (IReadOnlyList<HookInfoDto> Hooks, List<WorkflowError> Errors) MergeHooks(IReadOnlyList<HookInfoDto> registered, PackageUnit unit)
    {
        Dictionary<string, HookInfoDto> byName = registered.ToDictionary(h => h.Name, StringComparer.Ordinal);
        List<WorkflowError> errors = [];
        List<HookInfoDto> all = [.. registered];
        foreach (HookInfoDto hook in unit.Hooks)
        {
            if (byName.TryGetValue(hook.Name, out HookInfoDto? other))
            {
                errors.Add(new WorkflowError(
                    $"Hook name '{hook.Name}' is defined more than once: the package's C# unit and another source ('{other.Source}') both register it.",
                    File: "csharp/shared.cs"));
            }
            else
            {
                all.Add(hook);
            }
        }

        return ([.. all.OrderBy(h => h.Name, StringComparer.Ordinal)], errors);
    }

    /// <summary>
    /// Loads the workspace schemas into the provider's <see cref="SchemaRegistry"/> and then the response types of the package's C# unit
    /// (<paramref name="unit"/>); an invalid schema file, or a name that is both, is an error.
    /// </summary>
    public static async Task<WorkflowError?> LoadSchemasAsync(IServiceProvider services, WorkspaceStore workspace, CSharpUnit? unit = null)
    {
        try
        {
            // A package folder the designer does not own (a user's source folder) may have no schemas/ at all.
            if (Directory.Exists(workspace.SchemasDirectory))
            {
                await services.GetRequiredService<SchemaRegistry>().LoadFromFolderAsync(workspace.SchemasDirectory);
            }

            if (unit != null)
            {
                SchemaRegistry registry = services.GetRequiredService<SchemaRegistry>();
                foreach (UnitResponseType type in unit.ResponseTypes.Where(t => t.Schema != null))
                {
                    registry.Add(type.Name, type.Schema!);
                }
            }

            // The [ResponseType] classes of the plugins of the collection (architecture §25.9); a name a package schema or the unit has is an error.
            foreach (Plugins.PluginSchemaSet set in services.GetServices<Plugins.PluginSchemaSet>())
            {
                SchemaRegistry registry = services.GetRequiredService<SchemaRegistry>();
                foreach ((string name, NJsonSchema.JsonSchema schema, string owner) in set.Schemas)
                {
                    try
                    {
                        registry.Add(name, schema);
                    }
                    catch (InvalidOperationException ex)
                    {
                        throw new InvalidOperationException($"Response type '{name}' of plugin '{owner}': {ex.Message}", ex);
                    }
                }
            }

            return null;
        }
        catch (InvalidOperationException ex)
        {
            return new WorkflowError(ex.Message);
        }
    }

    /// <summary>Builds the pipeline with the provider's factory; the factory's first error comes back located.</summary>
    public static (YamlPipeline? Pipeline, WorkflowError? Error) Compile(IServiceProvider services, string yaml, YamlLineMap map)
    {
        try
        {
            return (services.GetRequiredService<YamlPipelineFactory>().CreateFromYaml(yaml), null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException)
        {
            return (null, Locate(ex.Message, map));
        }
    }

    /// <summary>
    /// Turns a factory message into an error: line and column from its "(line N, column M)", step from that line, or
    /// from its first "Step 'x'" (then the line of that step, or of its <c>dependsOn</c> for dependency errors).
    /// </summary>
    internal static WorkflowError Locate(string message, YamlLineMap map)
    {
        Match position = PositionRegex().Match(message);
        int? line = position.Success ? int.Parse(position.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
        int? column = position.Success ? int.Parse(position.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) : null;

        string? stepId = line is int l ? map.StepAt(l) : null;
        if (stepId == null && StepRegex().Match(message) is { Success: true } step)
        {
            stepId = step.Groups[1].Value;
            line ??= map.LineOf(stepId, message.Contains(" depends on ", StringComparison.Ordinal) ? "dependsOn" : null);
        }

        return new WorkflowError(message, line, column, stepId);
    }

    [GeneratedRegex(@"line (\d+), column (\d+)")]
    private static partial Regex PositionRegex();

    [GeneratedRegex(@"[Ss]tep '([^']+)'")]
    private static partial Regex StepRegex();
}
