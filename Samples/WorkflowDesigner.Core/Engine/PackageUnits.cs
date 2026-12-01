using AITaskAgent.CSharp;
using AITaskAgent.NugetLoader;
using WorkflowDesigner.Core.Nuget;
using AITaskAgent.Core.Hooks;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// What compiling a package's C# unit gave (architecture §15): the unit (the caller owns it: hand it to the engine collection, whose
/// provider disposes it, or dispose it), the problems in the designer's terms, and what the unit adds to the designer's knowledge.
/// </summary>
/// <param name="Unit">The loaded unit; null when it did not compile. An empty unit when the package has no C#.</param>
/// <param name="Errors">Compiler errors as located <see cref="WorkflowError"/>s (empty when it compiled).</param>
/// <param name="Warnings">Compiler warnings.</param>
/// <param name="Hooks">The hooks, validators and result validators the unit declares, as the designer lists them (source <c>unit:&lt;package&gt;</c>).</param>
/// <param name="SchemaNames">Names of the response types the unit registers as schemas.</param>
/// <param name="Compilation">The compiler's own outcome (hash, cache source, time); null when the package has no C#.</param>
internal sealed record PackageUnit(
    CSharpUnit? Unit,
    IReadOnlyList<WorkflowError> Errors,
    IReadOnlyList<WorkflowWarning> Warnings,
    IReadOnlyList<HookInfoDto> Hooks,
    IReadOnlyList<string> SchemaNames,
    UnitCompilation? Compilation = null) : IDisposable
{
    /// <summary>A package with no C#.</summary>
    public static PackageUnit None { get; } = new(CSharpUnit.Empty, [], [], [], []);

    /// <summary>True when there is a unit to run.</summary>
    public bool Ok => Errors.Count == 0;

    /// <summary>Unloads the unit; a unit already handed to a provider is the provider's.</summary>
    public void Dispose() => Unit?.Dispose();
}

/// <summary>
/// Compiles the C# of a package for the shared designer Core, so the CLI and the Web behave the same: it collects the sources (the
/// <c>CSharpStep</c>s of the document, <c>csharp/shared.cs</c>, the package's schemas), compiles them with
/// <see cref="CSharpUnitCompiler"/> (emitted assemblies cached by hash in <c>&lt;data&gt;/csharp-cache</c>) and turns the compiler's
/// diagnostics into <see cref="WorkflowError"/>s located in the YAML.
/// </summary>
internal sealed class PackageUnits(WorkflowDesignerOptions options)
{
    private readonly string _cacheDirectory = Path.Combine(options.ResolveDataDirectory(), "csharp-cache");
    private readonly PackageNuget _nuget = new(options);

    // The host assemblies every unit references besides the framework's allowlist (UnitHostReferences).
    private readonly Lazy<IReadOnlyList<string>> _hostReferences = new(UnitHostReferences.Files);

    private CSharpUnitCompiler? _plain;

    /// <summary>True when the package has C# at all: a <c>CSharpStep</c> or the shared file.</summary>
    public static bool Has(WorkflowDocument? document, StepCatalog catalog, WorkspaceStore workspace)
        => !CSharpCode.Find(document, catalog, workspace.ReadSharedCSharp()).IsEmpty;

    /// <summary>
    /// Compiles the unit of <paramref name="package"/> for <paramref name="document"/>; <paramref name="yaml"/> and <paramref name="map"/> locate
    /// the code of each step (lines of the text that is compiled).
    /// </summary>
    public async Task<PackageUnit> CompileAsync(
        IPackageFolder package, WorkflowDocument document, string yaml, YamlLineMap map, StepCatalog catalog, CancellationToken cancellationToken = default, bool allowNetwork = false)
    {
        WorkspaceStore workspace = package.Workspace;
        string? shared = workspace.ReadSharedCSharp();
        List<CSharpStepSource> steps = [];
        foreach (StepNode step in document.AllSteps())
        {
            if (catalog.Find(step.Type) is { } info && StepCatalog.IsCSharpStep(info.Type))
            {
                steps.Add(new CSharpStepSource(step.Id, CSharpCode.CodeOf(step) ?? string.Empty, FirstCodeLine(yaml, map, step)));
            }
        }

        if (steps.Count == 0 && string.IsNullOrWhiteSpace(shared))
        {
            return PackageUnit.None;
        }

        Dictionary<string, string> schemas = [];
        foreach (string name in workspace.ListSchemas())
        {
            schemas[name] = workspace.ReadSchema(name);
        }

        return await CompileWithPackagesAsync(package, new CSharpUnitSources(steps, shared, schemas), allowNetwork, cancellationToken);
    }

    /// <summary>
    /// Compiles only the shared declarations and the schema classes (what the hooks listing needs: step bodies do not declare hooks);
    /// a package without a shared file has no unit hooks.
    /// </summary>
    public async Task<PackageUnit> CompileSharedAsync(IPackageFolder package, CancellationToken cancellationToken = default)
    {
        WorkspaceStore workspace = package.Workspace;
        string? shared = workspace.ReadSharedCSharp();
        if (string.IsNullOrWhiteSpace(shared))
        {
            return PackageUnit.None;
        }

        Dictionary<string, string> schemas = [];
        foreach (string name in workspace.ListSchemas())
        {
            schemas[name] = workspace.ReadSchema(name);
        }

        return await CompileWithPackagesAsync(package, new CSharpUnitSources([], shared, schemas), allowNetwork: false, cancellationToken);
    }

    /// <summary>
    /// Checks <paramref name="shared"/> as the package's <c>csharp/shared.cs</c> (with its schemas and locked NuGet packages, never downloaded):
    /// the compiler's diagnostics only, nothing emitted to disk, loaded or cached (<see cref="CSharpUnitCompiler.CheckAsync"/>). Step bodies are not
    /// part of it (they do not declare hooks or validators). A package whose packages cannot be materialized gives one error saying why.
    /// </summary>
    public async Task<IReadOnlyList<CSharpDiagnostic>> CheckSharedAsync(IPackageFolder package, string shared, CancellationToken cancellationToken = default)
    {
        WorkspaceStore workspace = package.Workspace;
        Dictionary<string, string> schemas = [];
        foreach (string name in workspace.ListSchemas())
        {
            schemas[name] = workspace.ReadSchema(name);
        }

        (CSharpUnitCompiler? compiler, string? error) = await CompilerAsync(package, allowNetwork: false, cancellationToken);
        return compiler == null
            ? [new CSharpDiagnostic("NUGET", CSharpSeverity.Error, "NuGet: " + error)]
            : await compiler.CheckAsync(new CSharpUnitSources([], shared, schemas), cancellationToken);
    }

    /// <summary>
    /// Checks <paramref name="code"/> as the body of the <c>CSharpStep</c> <paramref name="stepId"/> over the package's unit (its saved
    /// <c>csharp/shared.cs</c>, its schemas and locked NuGet packages, never downloaded): the method a run would generate for the step, compiled
    /// the same way, diagnostics only (nothing emitted to disk, loaded or cached). The other <c>CSharpStep</c>s of the workflow are not part of
    /// it: each body is its own method. The body's diagnostics carry <see cref="CSharpDiagnostic.StepId"/> and the line inside the body
    /// (<see cref="CSharpDiagnostic.CodeLine"/>).
    /// </summary>
    public async Task<IReadOnlyList<CSharpDiagnostic>> CheckStepAsync(IPackageFolder package, string stepId, string code, CancellationToken cancellationToken = default)
    {
        WorkspaceStore workspace = package.Workspace;
        Dictionary<string, string> schemas = [];
        foreach (string name in workspace.ListSchemas())
        {
            schemas[name] = workspace.ReadSchema(name);
        }

        (CSharpUnitCompiler? compiler, string? error) = await CompilerAsync(package, allowNetwork: false, cancellationToken);
        return compiler == null
            ? [new CSharpDiagnostic("NUGET", CSharpSeverity.Error, "NuGet: " + error)]
            : await compiler.CheckAsync(new CSharpUnitSources([new CSharpStepSource(stepId, code)], workspace.ReadSharedCSharp(), schemas), cancellationToken);
    }

    /// <summary>
    /// Compiles <paramref name="sources"/> against the NuGet packages the package locked (architecture §16): the unit sees their assemblies and
    /// loads them in its own context. A package whose packages cannot be materialized is an error of the unit, in the designer's terms.
    /// </summary>
    private async Task<PackageUnit> CompileWithPackagesAsync(IPackageFolder package, CSharpUnitSources sources, bool allowNetwork, CancellationToken cancellationToken)
    {
        (CSharpUnitCompiler? compiler, string? error) = await CompilerAsync(package, allowNetwork, cancellationToken);
        return compiler == null
            ? new PackageUnit(null, [new WorkflowError("NuGet: " + error)], [], [], [])
            : Convert(package, await compiler.CompileAsync(sources, cancellationToken), package.Workspace);
    }

    /// <summary>
    /// Completes C# at the caret (the editor, architecture §8.1) with the compiler options of <see cref="CompileWithPackagesAsync"/>: the
    /// package's shared file, schemas and locked NuGet packages (never downloaded here); without a package, or when its packages cannot be
    /// materialized, only the host references.
    /// </summary>
    public async Task<CSharpCompletionList> CompleteAsync(IPackageFolder? package, CSharpCompletionRequest request, CancellationToken cancellationToken = default)
    {
        string? shared = null;
        Dictionary<string, string> schemas = [];
        CSharpUnitCompiler? compiler = null;
        if (package != null)
        {
            WorkspaceStore workspace = package.Workspace;
            shared = workspace.ReadSharedCSharp();
            foreach (string name in workspace.ListSchemas())
            {
                schemas[name] = workspace.ReadSchema(name);
            }

            (compiler, _) = await CompilerAsync(package, allowNetwork: false, cancellationToken);
        }

        compiler ??= Plain;
        return await compiler.CompleteAsync(new CSharpUnitSources([], shared, schemas), request, cancellationToken);
    }

    // The compiler of a package without NuGet packages: only the host references.
    private CSharpUnitCompiler Plain => _plain ??= new CSharpUnitCompiler(new CSharpCompileOptions
    {
        CacheDirectory = _cacheDirectory, AdditionalReferences = _hostReferences.Value, IsSharedAssembly = SharedAssemblySet.HostWins
    });

    /// <summary>
    /// The compiler for <paramref name="package"/>: the host references plus the NuGet packages it locked (architecture §16), or the
    /// message of why they cannot be materialized.
    /// </summary>
    private async Task<(CSharpUnitCompiler? Compiler, string? Error)> CompilerAsync(IPackageFolder package, bool allowNetwork, CancellationToken cancellationToken)
    {
        NugetEnvironment environment;
        try
        {
            environment = await _nuget.EnvironmentAsync(package, allowNetwork, cancellationToken);
        }
        catch (NugetException ex)
        {
            return (null, ex.Message);
        }

        // NuGet never resolves the shared set (SharedAssemblySet), so the host references and the package's do not overlap; the unit's
        // context defers that set to the host, including what the user added in settings.
        return (environment.References.Count == 0 && environment.NativeDirectories.Count == 0
            ? Plain
            : new CSharpUnitCompiler(new CSharpCompileOptions
            {
                CacheDirectory = _cacheDirectory,
                AdditionalReferences = [.. _hostReferences.Value, .. environment.References],
                NativeLibraryDirectories = environment.NativeDirectories,
                IsSharedAssembly = SharedAssemblySet.HostWins
            }), null);
    }

    private static PackageUnit Convert(IPackageFolder package, UnitCompilation compilation, WorkspaceStore workspace)
    {
        _ = workspace;
        List<WorkflowError> errors = [];
        List<WorkflowWarning> warnings = [];
        foreach (CSharpDiagnostic d in compilation.Diagnostics)
        {
            string text = d.StepId != null ? $"Step '{d.StepId}': {d.Id}: {d.Message}" : $"{d.Id}: {d.Message}";
            if (d.IsError)
            {
                string? file = d.File == CSharpUnitSources.WorkflowPath ? null : d.File;
                errors.Add(new WorkflowError(text, d.Line, d.Column, d.StepId, null, file, d.CodeLine));
            }
            else
            {
                warnings.Add(new WorkflowWarning(text, d.StepId));
            }
        }

        if (compilation.Unit is not { } unit)
        {
            return new PackageUnit(null, errors, warnings, [], [], compilation);
        }

        string source = "unit:" + package.PackageName;
        List<HookInfoDto> hooks = [.. unit.Hooks.Select(h => new HookInfoDto(
            h.Name, HookKinds.Of(h.Kind), HookSignatures.Describe(h.Delegate.GetType()), h.Description, source))];
        return new PackageUnit(unit, errors, warnings, hooks, [.. unit.ResponseTypes.Where(t => t.Schema != null).Select(t => t.Name)], compilation);
    }

    /// <summary>
    /// The 1-based line of the text where the first line of the step's <c>code</c> is: the line after the key when it is a block scalar
    /// (<c>|</c> or <c>&gt;</c>), the key's own line otherwise; 0 when the step is not in the map.
    /// </summary>
    internal static int FirstCodeLine(string yaml, YamlLineMap map, StepNode step)
    {
        if (map.LineOf(step, "code") is not { } keyLine)
        {
            return 0;
        }

        string[] lines = yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (keyLine - 1 < lines.Length)
        {
            string line = lines[keyLine - 1];
            int colon = line.IndexOf("code:", StringComparison.Ordinal);
            if (colon >= 0 && line[(colon + 5)..].TrimStart() is ['|' or '>', ..])
            {
                return keyLine + 1;
            }
        }

        return keyLine;
    }
}
