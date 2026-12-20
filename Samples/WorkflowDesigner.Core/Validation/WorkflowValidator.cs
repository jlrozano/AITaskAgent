using AITaskAgent.CSharp;
using AITaskAgent.YAML.Schemas;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Validation;

/// <summary>A non-blocking remark about a workflow (<c>{ message, stepId? }</c>); it never changes <c>ok</c>.</summary>
public sealed record WorkflowWarning(
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("stepId")] string? StepId = null);

/// <summary>Outcome of a validation (<c>{ ok, errors, warnings }</c>); <c>ok</c> depends on <c>errors</c> only.</summary>
public sealed record ValidationResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("errors")] IReadOnlyList<WorkflowError> Errors,
    [property: JsonPropertyName("warnings")] IReadOnlyList<WorkflowWarning> Warnings)
{
    /// <summary>A result from a list of errors, with no warnings.</summary>
    public static ValidationResult From(IReadOnlyList<WorkflowError> errors) => new(errors.Count == 0, errors, []);

    /// <summary>A result from a list of errors and a list of warnings.</summary>
    public static ValidationResult From(IReadOnlyList<WorkflowError> errors, IReadOnlyList<WorkflowWarning> warnings)
        => new(errors.Count == 0, errors, warnings);
}

/// <summary>A workflow that does not compile; thrown by <see cref="Execution.RunManager.StartAsync"/>.</summary>
public sealed class WorkflowValidationException(IReadOnlyList<WorkflowError> errors)
    : InvalidOperationException(errors.Count > 0 ? errors[0].Message : "The workflow is not valid.")
{
    /// <summary>Every problem found, located.</summary>
    public IReadOnlyList<WorkflowError> Errors { get; } = errors;
}

/// <summary>
/// Checks a workflow without running anything: the designer's own checks (ids, package schemas, LLM profiles), then the
/// real <c>YamlPipelineFactory</c> in a throw-away service provider with the package's schemas and configuration. LLM
/// services are stand-ins that refuse every call, so no provider is ever contacted.
/// </summary>
/// <remarks>
/// The factory stops at its first error, so a workflow can need several rounds. When the designer's own checks fail
/// the factory is not run (its message would repeat one of them). Everything is checked against one package
/// (<see cref="IPackageFolder"/>: an edit session, or a folder a package was extracted to): its schemas, its prompts and
/// its configuration.
/// </remarks>
public sealed class WorkflowValidator(
    StepCatalog catalog, YamlReader reader, PackageStore packages, WorkflowDesignerOptions options, ToolCatalog? tools = null, HookCatalog? hooks = null)
{
    private readonly PackageUnits _units = new(options);
    private readonly ToolCatalog _tools = tools ?? new ToolCatalog();
    private readonly HookCatalog _hooks = hooks ?? new HookCatalog(options);

    /// <summary>Validates a document against an open package; lines refer to <see cref="YamlEmitter.Emit"/>'s YAML of it.</summary>
    /// <exception cref="PackageNotOpenException">The package has no edit session.</exception>
    public Task<ValidationResult> ValidateAsync(string packageId, WorkflowDocument document)
        => ValidateAsync(packages.RequireOpen(packageId), document);

    /// <summary>Validates YAML text against an open package; lines refer to that text.</summary>
    /// <exception cref="PackageNotOpenException">The package has no edit session.</exception>
    public Task<ValidationResult> ValidateYamlAsync(string packageId, string yaml)
        => ValidateYamlAsync(packages.RequireOpen(packageId), yaml);

    /// <summary>Validates a document against a package folder; lines refer to <see cref="YamlEmitter.Emit"/>'s YAML of it.</summary>
    public Task<ValidationResult> ValidateAsync(IPackageFolder package, WorkflowDocument document)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(document);
        EmittedYaml emitted = YamlEmitter.EmitWithMap(document);
        return ValidateAsync(package, document, emitted.Yaml, emitted.LineMap, LegacyTimeoutWarnings(package, document));
    }

    /// <summary>Validates YAML text against a package folder (the CLI's <c>validate</c>); lines refer to that text.</summary>
    public Task<ValidationResult> ValidateYamlAsync(IPackageFolder package, string yaml)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(yaml);
        try
        {
            // What is compiled is the text with the numeric timeouts written as durations (same lines); the remark says so.
            WorkflowReadResult read = reader.Read(yaml);
            return ValidateAsync(package, read.Document, read.YamlFor(yaml), read.LineMap, read.AllWarnings);
        }
        catch (WorkflowYamlException ex)
        {
            return Task.FromResult(ValidationResult.From(ex.Errors));
        }
    }

    /// <summary>Validates the package folder's own <c>workflow.yaml</c>.</summary>
    /// <exception cref="FileNotFoundException">The folder has no workflow.yaml.</exception>
    public Task<ValidationResult> ValidatePackageAsync(IPackageFolder package)
        => ValidateYamlAsync(package, package.Workspace.ReadWorkflow());

    /// <summary>Text of the warning every step with a <c>dependsOn</c> gets.</summary>
    internal const string DependsOnWarning =
        "dependsOn puede reordenar la ejecución respecto al orden escrito (p. ej. A, B(dependsOn A), C se ejecuta A, C, B).";

    /// <summary>One warning per step that declares a non-empty <c>dependsOn</c> (the engine may reorder execution then).</summary>
    internal static List<WorkflowWarning> Warnings(WorkflowDocument document)
        => [.. document.AllSteps().Where(s => s.DependsOn is { Count: > 0 }).Select(s => new WorkflowWarning(DependsOnWarning, s.Id))];

    /// <summary>
    /// Warnings about resources: a schema or prompt of the package that no step references (RF-06 «huérfano»).
    /// A prompt counts as referenced when a step's <c>systemPrompt</c> or <c>userPrompt</c> is exactly its name.
    /// </summary>
    internal static List<WorkflowWarning> OrphanWarnings(WorkflowDocument document, WorkspaceStore workspace)
    {
        HashSet<string> schemas = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> prompts = new(StringComparer.OrdinalIgnoreCase);
        foreach (StepNode step in document.AllSteps())
        {
            foreach (string? schema in new[] { step.InputSchema, step.OutputSchema })
            {
                if (schema != null)
                {
                    schemas.Add(SchemaRegistry.Normalize(schema));
                }
            }

            foreach (string key in new[] { "systemPrompt", "userPrompt" })
            {
                if (step.Properties[key] is JsonValue value && value.TryGetValue(out string? text) && text != null)
                {
                    prompts.Add(text.Trim());
                }
            }
        }

        List<WorkflowWarning> warnings = [];
        warnings.AddRange(workspace.ListSchemas().Where(n => !schemas.Contains(SchemaRegistry.Normalize(n)))
            .Select(n => new WorkflowWarning($"El schema '{n}' del paquete no lo usa ningún step (huérfano).")));
        warnings.AddRange(workspace.ListPrompts().Where(n => !prompts.Contains(n))
            .Select(n => new WorkflowWarning($"El prompt '{n}' del paquete no lo usa ningún step (huérfano).")));
        return warnings;
    }

    /// <summary>
    /// The remarks the package's saved <c>workflow.yaml</c> earns when it still has numeric timeouts, for the steps the document
    /// still has: until the workflow is saved (which writes them as durations) they stand. A file that cannot be read adds none.
    /// </summary>
    private IReadOnlyList<WorkflowWarning> LegacyTimeoutWarnings(IPackageFolder package, WorkflowDocument document)
    {
        try
        {
            HashSet<string> ids = new(document.AllSteps().Select(s => s.Id), StringComparer.Ordinal);
            return [.. reader.Read(package.Workspace.ReadWorkflow()).AllWarnings.Where(w => w.StepId != null && ids.Contains(w.StepId))];
        }
        catch (Exception ex) when (ex is IOException or WorkflowYamlException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task<ValidationResult> ValidateAsync(
        IPackageFolder package, WorkflowDocument document, string yaml, YamlLineMap map, IReadOnlyList<WorkflowWarning> readWarnings)
    {
        WorkspaceStore workspace = package.Workspace;
        StepCatalog snapshot = catalog.Snapshot(); // one catalog for the whole validation, even if a step package is installed meanwhile
        ConfigStore environment = package.Config;
        List<WorkflowWarning> warnings = [.. readWarnings, .. Warnings(document)];
        warnings.AddRange(OrphanWarnings(document, workspace));
        warnings.AddRange(HookChecks.Warnings(document, snapshot));

        // The JavaScript of the package (architecture §18.3): declared names, the host functions it asks for, and the syntax of each script.
        (List<WorkflowError> scriptErrors, List<WorkflowWarning> scriptWarnings) = await PackageScripts.CheckAsync(options, package, document, snapshot, yaml, map);
        warnings.AddRange(scriptWarnings);

        // NuGet declarations of the package (architecture §16): invalid ones stop the validation, a stale lock is a remark.
        PackageNugetState nuget = PackageNuget.Describe(package);
        if (nuget.Problems.Count > 0)
        {
            return ValidationResult.From([.. nuget.Problems.Select(p => new WorkflowError("NuGet: " + p))], warnings);
        }

        if (nuget.Status == NugetStatus.Stale)
        {
            warnings.Add(new WorkflowWarning("El lock de NuGet no corresponde a los paquetes declarados: hay que restaurarlos de nuevo."));
        }
        JsonObject? env;
        try
        {
            // The same environment a run gets (keys decrypted in memory), so a key that cannot be decrypted is
            // reported here and not only when the run starts. The stand-in services never send it anywhere.
            env = WorkflowCompiler.EngineEnvironment(environment, document, snapshot);
        }
        catch (InvalidDataException ex)
        {
            return ValidationResult.From([new WorkflowError(ex.Message)], warnings);
        }
        catch (ApiKeyDecryptionException ex)
        {
            return ValidationResult.From([new WorkflowError("Environment: " + ex.Message, Code: ex.Code)], warnings);
        }

        // The package's C# is compiled first (emitting executes nothing, and loading only binds methods and reads the attributes of the unit's own types from metadata without instantiating them, so validating needs no trust): the response types it registers are
        // schemas and its hooks are hooks for the checks below, and nothing else is worth reporting while it does not compile.
        using PackageUnit unit = await _units.CompileAsync(package, document, yaml, map, snapshot);
        warnings.AddRange(unit.Warnings);
        if (nuget.Status != NugetStatus.None && unit.Compilation == null)
        {
            warnings.Add(new WorkflowWarning("El paquete declara paquetes NuGet pero no tiene código C# que los use."));
        }

        if (!unit.Ok)
        {
            return ValidationResult.From(unit.Errors, warnings);
        }

        (IReadOnlyList<HookInfoDto> hooks, List<WorkflowError> clashes) = WorkflowCompiler.MergeHooks(_hooks.List(), unit);
        if (clashes.Count > 0)
        {
            return ValidationResult.From(clashes, warnings);
        }

        IReadOnlyCollection<string> schemaNames = [.. workspace.ListSchemas(), .. unit.SchemaNames, .. PluginService.Of(options)?.ResponseTypeNames ?? []];

        // Tools are listed only for a workflow that names some (listing an MCP server starts or calls it).
        await using EngineToolSet toolSet = WorkflowCompiler.UsesTools(document, snapshot)
            ? await _tools.ForValidationAsync(env, includeMcp: true, CancellationToken.None)
            : EngineToolSet.Empty;
        warnings.AddRange(toolSet.Problems.Select(p => new WorkflowWarning(p)));

        List<WorkflowError> errors = WorkflowCompiler.PreCheck(
            document, map, snapshot, schemaNames, env,
            WorkflowCompiler.UsesTools(document, snapshot) ? toolSet.Names : null, toolSet.Problems, toolSet.Ambiguous);
        if (HookChecks.Uses(document))
        {
            errors.AddRange(HookChecks.Check(document, map, snapshot, schemaNames, hooks));
        }

        // Steps of a plugin that is not loaded (or too old): one message naming what the package needs (architecture §25.9).
        (List<WorkflowError> extensionErrors, List<WorkflowWarning> extensionWarnings) =
            PluginRequirements.Check(document, map, snapshot, PluginRequirements.Of(package.Manifest));
        errors.AddRange(extensionErrors);
        warnings.AddRange(extensionWarnings);
        errors.AddRange(scriptErrors);

        if (errors.Count > 0)
        {
            return ValidationResult.From(errors, warnings);
        }

        await using ServiceProvider services = EngineServices
            .Create(options, env, LlmServiceMode.Stub, promptsFolder: workspace.PromptsDirectory,
                extras: new EngineExtras(
                    Tools: toolSet, Unit: unit.Compilation == null ? null : unit.Unit, PackageName: package.PackageName,
                    Scripts: PackageScripts.For(options, package, env, trusted: false)))
            .BuildServiceProvider();
        _ = services.GetService<ICSharpUnit>();

        if (await WorkflowCompiler.LoadSchemasAsync(services, workspace, unit.Unit) is { } schemaError)
        {
            return ValidationResult.From([schemaError], warnings);
        }

        (_, WorkflowError? error) = WorkflowCompiler.Compile(services, yaml, map);
        return ValidationResult.From(error == null ? [] : [error], warnings);
    }
}
