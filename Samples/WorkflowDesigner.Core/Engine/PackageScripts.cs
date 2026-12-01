using AITaskAgent.Script.Hosting;
using AITaskAgent.Script.Steps;
using AITaskAgent.Script.Validators;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// What a run adds to its engine for the package's JavaScript (architecture §18): the libraries, and the host grant of a trusted run
/// (<c>null</c> = nothing is granted: default deny).
/// </summary>
internal sealed record ScriptSupport(IReadOnlyList<ScriptLibrary> Libraries, ScriptHostOptions? Host);

/// <summary>One JavaScript library of a package as a reviewer sees it.</summary>
/// <param name="Name">Library name (what <c>uses</c> lists).</param>
/// <param name="Code">The text.</param>
/// <param name="LineCount">Number of lines.</param>
/// <param name="Sha256">SHA-256 (lower-case hex) of the text with <c>\n</c> line ends.</param>
public sealed record ScriptLibrarySummary(string Name, string Code, int LineCount, string Sha256);

/// <summary>A host function the package asks for, with whether this host would grant it.</summary>
/// <param name="Name">Function name (<c>file.readText</c>).</param>
/// <param name="Description">What it does, from the catalog; null when the host does not know it.</param>
/// <param name="Granted">True when a trusted run would be granted it (the host allows it and knows it).</param>
public sealed record ScriptHostRequest(string Name, string? Description, bool Granted);

/// <summary>The JavaScript a package carries, for trust and for the CLI's notices.</summary>
/// <param name="Libraries">The libraries, by name.</param>
/// <param name="HostFunctions">What the package asks of the host.</param>
public sealed record PackageScriptInfo(IReadOnlyList<ScriptLibrarySummary> Libraries, IReadOnlyList<ScriptHostRequest> HostFunctions)
{
    /// <summary>True when there is nothing to review.</summary>
    public bool IsEmpty => Libraries.Count == 0 && HostFunctions.Count == 0;

    /// <summary>
    /// What goes into the trust hash (architecture §18.4): each library and the hash of its text, and the requested functions; sorted, so
    /// moving things changes nothing. Libraries alone are sandboxed JavaScript and need no trust, but the hash still covers them so that
    /// editing one after the user trusted the host functions asks again.
    /// </summary>
    public IEnumerable<string> Canonical()
        => Libraries.Select(l => $"lib:{l.Name}:{l.Sha256}").Order(StringComparer.Ordinal)
            .Concat(HostFunctions.Select(f => $"host:{f.Name}").Order(StringComparer.Ordinal));
}

/// <summary>A function a JavaScript library exports, usable as a validator: <c>js:&lt;library&gt;.&lt;function&gt;</c> (architecture §18.7).</summary>
/// <param name="Name">The name to write in <c>validators</c> or <c>resultValidators</c>.</param>
/// <param name="Library">The library that exports it.</param>
/// <param name="Function">The function's name.</param>
/// <param name="Source">Where the library comes from: <c>package</c> (<c>scripts/&lt;name&gt;.js</c>), <c>plugin:&lt;id&gt;</c> (its <c>js/</c> folder) or <c>host</c>.</param>
public sealed record ScriptFunctionDto(
    [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
    [property: System.Text.Json.Serialization.JsonPropertyName("library")] string Library,
    [property: System.Text.Json.Serialization.JsonPropertyName("function")] string Function,
    [property: System.Text.Json.Serialization.JsonPropertyName("source")] string Source);

/// <summary>A host function of <c>GET /api/script/catalog</c>.</summary>
/// <param name="Name"><c>ns.fn</c>.</param>
/// <param name="Description">What it does.</param>
/// <param name="ArgsSchema">JSON Schema of its argument, or null.</param>
/// <param name="Grantable">Whether a trusted run can be granted it (a script object's method always: registering the object is its grant).</param>
/// <param name="Object">For a method of a script object (architecture §18.7), the object's name; null for the other host functions.</param>
public sealed record ScriptHostFunctionInfo(
    [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
    [property: System.Text.Json.Serialization.JsonPropertyName("description")] string? Description,
    [property: System.Text.Json.Serialization.JsonPropertyName("argsSchema")] JsonNode? ArgsSchema,
    [property: System.Text.Json.Serialization.JsonPropertyName("grantable")] bool Grantable,
    [property: System.Text.Json.Serialization.JsonPropertyName("object")] string? Object = null);

/// <summary>A library of <c>GET /api/script/catalog</c> (the host's and the plugins', never a package's).</summary>
/// <param name="Name">The library's name.</param>
/// <param name="Description">Its description.</param>
/// <param name="Source"><c>plugin:&lt;id&gt;</c> or <c>host</c>.</param>
public sealed record ScriptLibraryInfo(
    [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
    [property: System.Text.Json.Serialization.JsonPropertyName("description")] string? Description,
    [property: System.Text.Json.Serialization.JsonPropertyName("source")] string Source);

/// <summary>The JavaScript side of a package for the shared designer Core (Web and CLI behave the same).</summary>
public static class PackageScripts
{
    private static readonly ConcurrentDictionary<string, ScriptCheckResult> SyntaxCache = new(StringComparer.Ordinal);

    /// <summary>The package's libraries as framework libraries.</summary>
    internal static IReadOnlyList<ScriptLibrary> Libraries(WorkspaceStore workspace)
        => [.. workspace.ListScripts().Select(n => new ScriptLibrary(n, workspace.ReadScript(n) ?? "", $"Biblioteca '{n}' del paquete."))];

    /// <summary>The host functions the manifest asks for (sorted).</summary>
    public static IReadOnlyList<string> Requested(PackageManifest? manifest) => manifest?.Requires?.HostFunctions ?? [];

    /// <summary>What a trusted run of the package would be granted: what it asks for, that the host allows and knows.</summary>
    internal static IReadOnlySet<string> Grantable(WorkflowDesignerOptions options, PackageManifest? manifest)
    {
        HashSet<string> known = new(BuiltInHostFunctions.Create().Select(f => f.Name), StringComparer.Ordinal);
        return new HashSet<string>(
            Requested(manifest).Where(n => options.ScriptGrantableFunctions.Contains(n) && known.Contains(n)), StringComparer.Ordinal);
    }

    /// <summary>
    /// The engine support of a run: the libraries and, only for a trusted run, the grant (<see cref="Grantable"/>, the host's file roots and
    /// the <c>Script.Config</c> values of the package's configuration).
    /// </summary>
    internal static ScriptSupport For(WorkflowDesignerOptions options, IPackageFolder package, JsonObject? environment, bool trusted)
    {
        IReadOnlyList<ScriptLibrary> libraries = Libraries(package.Workspace);
        IReadOnlySet<string> grant = Grantable(options, package.Manifest);
        if (!trusted || grant.Count == 0)
        {
            return new ScriptSupport(libraries, null);
        }

        Dictionary<string, string> config = new(StringComparer.Ordinal);
        if (EnvironmentJson.GetObject(environment, EnvironmentSections.Script) is { } section && EnvironmentJson.GetObject(section, "Config") is { } values)
        {
            foreach ((string key, JsonNode? value) in values)
            {
                if (value is JsonValue v && v.TryGetValue(out string? text) && text != null)
                {
                    config[key] = text;
                }
            }
        }

        return new ScriptSupport(libraries, new ScriptHostOptions
        {
            GrantedFunctions = new HashSet<string>(grant, StringComparer.Ordinal),
            FileRoots = [.. options.ScriptFileRoots],
            Config = config
        });
    }

    /// <summary>The JavaScript of a package as the trust dialog and the CLI show it.</summary>
    public static PackageScriptInfo Describe(WorkflowDesignerOptions options, IPackageFolder package)
        => Describe(options, package.Workspace.ListScripts().Select(n => KeyValuePair.Create(n, package.Workspace.ReadScript(n) ?? "")), Requested(package.Manifest));

    /// <summary>
    /// The same from plain data: the libraries (name and text) and the host functions the manifest asks for; what a saved zip gives without
    /// being opened.
    /// </summary>
    public static PackageScriptInfo Describe(WorkflowDesignerOptions options, IEnumerable<KeyValuePair<string, string>> libraries, IEnumerable<string> requested)
    {
        List<ScriptLibrarySummary> summaries = [];
        foreach ((string name, string text) in libraries.OrderBy(l => l.Key, StringComparer.Ordinal))
        {
            string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
            int lines = normalized.Length == 0 ? 0 : normalized.TrimEnd('\n').Split('\n').Length;
            summaries.Add(new ScriptLibrarySummary(
                name, normalized, lines, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))));
        }

        Dictionary<string, string?> descriptions = BuiltInHostFunctions.Create().ToDictionary(f => f.Name, f => f.Description, StringComparer.Ordinal);
        List<ScriptHostRequest> requests = [.. requested.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(n => new ScriptHostRequest(
                n, descriptions.GetValueOrDefault(n), options.ScriptGrantableFunctions.Contains(n) && descriptions.ContainsKey(n)))];
        return new PackageScriptInfo(summaries, requests);
    }

    /// <summary>The names of the host functions this host knows (for the catalog endpoint and for validating a request).</summary>
    public static IReadOnlyList<IScriptHostFunction> HostFunctions() => [.. BuiltInHostFunctions.Create().OrderBy(f => f.Name, StringComparer.Ordinal)];

    /// <summary>
    /// The script catalog a run of <paramref name="package"/> gets (architecture §18.7): the built-in host functions, the libraries and script
    /// objects of the host and of the loaded plugins, and the package's own libraries (none when <paramref name="package"/> is null). A
    /// collision (two libraries or two host functions with one name) is <c>Problem</c>, and the catalog falls back to the package's libraries
    /// and the built-ins.
    /// </summary>
    public static (IScriptCatalog Catalog, string? Problem) EngineCatalog(WorkflowDesignerOptions options, IPackageFolder? package)
    {
        IReadOnlyList<ScriptLibrary> own = package == null ? [] : Libraries(package.Workspace);
        try
        {
            using ServiceProvider services = EngineServices
                .Create(options, environment: null, LlmServiceMode.None, extras: new EngineExtras(Scripts: new ScriptSupport(own, null)))
                .BuildServiceProvider();
            return (services.GetRequiredService<IScriptCatalog>(), null);
        }
        catch (InvalidOperationException ex)
        {
            return (new ScriptCatalog(own, BuiltInHostFunctions.Create()), ex.Message);
        }
    }

    /// <summary>
    /// What scripts can reach on this host, without a package (<c>GET /api/script/catalog</c>): the built-in host functions, the host's own and
    /// the methods of the plugins' script objects (granted by their registration), and the libraries of the host and of the plugins.
    /// </summary>
    public static (IReadOnlyList<ScriptHostFunctionInfo> HostFunctions, IReadOnlyList<ScriptLibraryInfo> Libraries) Catalog(WorkflowDesignerOptions options)
    {
        (IScriptCatalog catalog, _) = EngineCatalog(options, null);
        HashSet<string> builtIns = new(BuiltInHostFunctions.Create().Select(f => f.Name), StringComparer.Ordinal);
        Func<string, string> source = SourceOf(options, null);
        return (
            [.. catalog.HostFunctions.Select(f => new ScriptHostFunctionInfo(
                f.Name,
                f.Description,
                f.ArgsSchema?.ToString(Newtonsoft.Json.Formatting.None) is { } schema ? JsonNode.Parse(schema) : null,
                f is ScriptObjectFunction || (builtIns.Contains(f.Name) && options.ScriptGrantableFunctions.Contains(f.Name)),
                (f as ScriptObjectFunction)?.ObjectName))],
            [.. catalog.Libraries.Select(l => new ScriptLibraryInfo(l.Name, l.Description, source(l.Name)))]);
    }

    /// <summary>Where each library of a run of <paramref name="package"/> comes from: <c>package</c>, <c>plugin:&lt;id&gt;</c> or <c>host</c>.</summary>
    internal static Func<string, string> SourceOf(WorkflowDesignerOptions options, IPackageFolder? package)
    {
        HashSet<string> own = new(package?.Workspace.ListScripts() ?? [], StringComparer.Ordinal);
        IReadOnlyDictionary<string, string> plugins = Plugins.PluginScripts.Owners(Plugins.PluginService.Of(options)?.Parts ?? []);
        return name => own.Contains(name) ? "package" : plugins.TryGetValue(name, out string? owner) ? owner : "host";
    }

    /// <summary>
    /// The functions every JavaScript library of a run of <paramref name="package"/> exports, as <c>js:&lt;library&gt;.&lt;function&gt;</c>
    /// (the worker lists them as a run does when it starts: each library runs in a throwaway context; cached by the libraries' text). A library
    /// that does not compile or throws while loading offers nothing; why is in <c>Problems</c>.
    /// </summary>
    public static async Task<(IReadOnlyList<ScriptFunctionDto> Functions, IReadOnlyList<string> Problems)> FunctionsAsync(
        WorkflowDesignerOptions options, IPackageFolder? package, CancellationToken cancellationToken = default)
    {
        (IScriptCatalog catalog, string? problem) = EngineCatalog(options, package);
        List<string> problems = problem == null ? [] : [problem];
        IReadOnlyList<IScriptLibrary> libraries = catalog.Libraries;
        if (libraries.Count == 0)
        {
            return ([], problems);
        }

        ScriptCheckResult result = await SyntaxAsync(
            [.. libraries.Select(l => new ScriptSyntaxItem("lib:" + l.Name, IsLibrary: true, l.Source))], [.. libraries.Select(l => l.Name)], cancellationToken);
        problems.AddRange(result.Issues.Select(i => i.Id.StartsWith("lib:", StringComparison.Ordinal) ? $"{i.Id[4..]}: {FirstLine(i.Message)}" : FirstLine(i.Message)));

        // One library that does not compile stops the bundle: the others are listed again without it (a second worker, cached too).
        HashSet<string> broken = new(result.Issues.Where(i => i.Id.StartsWith("lib:", StringComparison.Ordinal)).Select(i => i.Id[4..]), StringComparer.Ordinal);
        if (broken.Count > 0 && libraries.Any(l => !broken.Contains(l.Name)))
        {
            IScriptLibrary[] good = [.. libraries.Where(l => !broken.Contains(l.Name))];
            result = await SyntaxAsync(
                [.. good.Select(l => new ScriptSyntaxItem("lib:" + l.Name, IsLibrary: true, l.Source))], [.. good.Select(l => l.Name)], cancellationToken);
        }
        Func<string, string> source = SourceOf(options, package);
        List<ScriptFunctionDto> functions = [];
        foreach (ScriptLibraryExports exports in result.Exports.Values.OrderBy(e => e.Library, StringComparer.Ordinal))
        {
            if (exports.Error != null)
            {
                problems.Add($"{exports.Library}: {FirstLine(exports.Error)}");
                continue;
            }

            functions.AddRange(exports.Functions
                .Where(f => JsValidatorName.Parse(JsValidatorName.Of(exports.Library, f), out _) != null)
                .Select(f => new ScriptFunctionDto(JsValidatorName.Of(exports.Library, f), exports.Library, f, source(exports.Library))));
        }

        return (functions, problems);
    }

    /// <summary>
    /// Static checks of every <c>ScriptStep</c> (architecture §18.3): names against the package's libraries and the built-ins, what the package
    /// asks of the host, hints about calls not declared, and the syntax of each script and library (compiled, never run; one worker, cached
    /// by the hash of the texts).
    /// </summary>
    internal static async Task<(List<WorkflowError> Errors, List<WorkflowWarning> Warnings)> CheckAsync(
        WorkflowDesignerOptions options, IPackageFolder package, WorkflowDocument document, StepCatalog catalog, string yaml, YamlLineMap map,
        CancellationToken cancellationToken = default)
    {
        List<WorkflowError> errors = [];
        List<WorkflowWarning> warnings = [];
        IReadOnlyList<ScriptLibrary> libraries = Libraries(package.Workspace);
        List<StepNode> scriptSteps = [.. document.AllSteps().Where(s => catalog.Find(s.Type)?.Type == typeof(ScriptStep))];
        List<(StepNode Step, string Key, string Name)> references = [.. document.AllSteps().SelectMany(JsReferences)];
        if (scriptSteps.Count == 0 && libraries.Count == 0 && references.Count == 0)
        {
            return (errors, warnings);
        }

        // The catalog a run gets: the package's libraries, the host's and the plugins' (js/ folders), the built-ins and the plugins' script objects.
        (IScriptCatalog scriptCatalog, string? catalogProblem) = EngineCatalog(options, package);
        if (catalogProblem != null)
        {
            errors.Add(new WorkflowError("JavaScript: " + catalogProblem, null, Code: "script_catalog"));
        }

        IReadOnlySet<string> grant = Grantable(options, package.Manifest);
        List<ScriptSyntaxItem> items = [];

        foreach (StepNode step in scriptSteps)
        {
            string id = step.Id ?? string.Empty;
            string script = Text(step.Properties["script"]);
            List<string> uses = Names(step.Properties["uses"]);
            List<string> allow = Names(step.Properties["allow"]);
            int firstLine = FirstLine(yaml, map, step, "script");
            foreach (ScriptIssue issue in ScriptChecks.Check(script, uses, allow, scriptCatalog, grant))
            {
                // An allowed function the package does not ask for is the likelier cause of «not granted».
                string message = $"Step '{id}': {issue.Message}";
                if (issue.Code == "script_host_function_not_granted" && allow.Count > 0)
                {
                    string function = issue.Message.Split('\'')[1];
                    message = Requested(package.Manifest).Contains(function, StringComparer.Ordinal)
                        ? $"Step '{id}': {issue.Message} (the host does not grant it to this package)"
                        : $"Step '{id}': {issue.Message} (the package does not ask for it: add it to the host functions of the package)";
                }

                if (issue.IsError)
                {
                    errors.Add(new WorkflowError(message, map.LineOf(step, issue.Line == null ? "allow" : "script"), StepId: id, Code: issue.Code));
                }
                else
                {
                    warnings.Add(new WorkflowWarning(message, id));
                }
            }

            items.Add(new ScriptSyntaxItem(id, IsLibrary: false, script));
            _ = firstLine;
        }

        foreach (ScriptLibrary library in libraries)
        {
            items.Add(new ScriptSyntaxItem("lib:" + library.Name, IsLibrary: true, library.Source));
        }

        // JavaScript validators and hooks (architecture §18.7, §18.8): js:<library>.<function>, the library known to the run's catalog and
        // exporting the function; a hook only on a slot that takes JavaScript. The key of a hook is "hooks.<slot>"; its line is the hooks: key's.
        HashSet<string> own = new(libraries.Select(l => l.Name), StringComparer.Ordinal);
        List<(StepNode Step, string Key, string Name, string Library, string Function)> validators = [];
        foreach ((StepNode step, string key, string name) in references)
        {
            string id = step.Id ?? string.Empty;
            string lineKey = key.StartsWith("hooks.", StringComparison.Ordinal) ? "hooks" : key;
            string kind = lineKey == "hooks" ? "hook" : "validator";
            if (JsValidatorName.Parse(name, out string? problem, kind) is not { } parsed)
            {
                errors.Add(new WorkflowError($"Step '{id}': {key}: {problem}", map.LineOf(step, lineKey), StepId: id, Code: $"js_{kind}_name"));
            }
            else if (lineKey == "hooks" && JsSlotProblem(catalog, step, key["hooks.".Length..]) is { } slotProblem)
            {
                errors.Add(new WorkflowError($"Step '{id}': {key}: '{name}': {slotProblem}", map.LineOf(step, lineKey), StepId: id, Code: "js_hook_slot"));
            }
            else if (scriptCatalog.FindLibrary(parsed.Library) == null)
            {
                string known = string.Join(", ", scriptCatalog.Libraries.Select(l => l.Name));
                errors.Add(new WorkflowError(
                    $"Step '{id}': {key}: '{name}' names the JavaScript library '{parsed.Library}', which does not exist. Libraries: {(known.Length == 0 ? "(none)" : known)}.",
                    map.LineOf(step, lineKey), StepId: id, Code: $"js_{kind}_library_unknown"));
            }
            else
            {
                validators.Add((step, key, name, parsed.Library, parsed.Function));
            }
        }

        // The libraries a run would add for those validators (with what they require) and for the ScriptSteps' uses that are not the package's.
        IEnumerable<string> needed = validators.Select(v => v.Library)
            .Concat(scriptSteps.SelectMany(s => Names(s.Properties["uses"])));
        foreach (IScriptLibrary library in ScriptLibraryClosure.Of(scriptCatalog, needed).Where(l => !own.Contains(l.Name)))
        {
            items.Add(new ScriptSyntaxItem("lib:" + library.Name, IsLibrary: true, library.Source));
        }

        ScriptCheckResult checkResult = await SyntaxAsync(items, [.. validators.Select(v => v.Library).Distinct(StringComparer.Ordinal)], cancellationToken);
        foreach ((StepNode step, string key, string name, string library, string function) in validators)
        {
            if (checkResult.Exports.TryGetValue(library, out ScriptLibraryExports? exports) && exports.Problem(function) is { } problem)
            {
                string id = step.Id ?? string.Empty;
                bool hook = key.StartsWith("hooks.", StringComparison.Ordinal);
                errors.Add(new WorkflowError(
                    $"Step '{id}': {key}: '{name}': {FirstLine(problem)}", map.LineOf(step, hook ? "hooks" : key), StepId: id,
                    Code: hook ? "js_hook_function" : "js_validator_function"));
            }
        }

        foreach (ScriptSyntaxIssue issue in checkResult.Issues)
        {
            if (issue.Id.StartsWith("lib:", StringComparison.Ordinal) && !own.Contains(issue.Id[4..]))
            {
                errors.Add(new WorkflowError(
                    $"Biblioteca '{issue.Id[4..]}' ({SourceOf(options, package)(issue.Id[4..])}): {FirstLine(issue.Message)}", issue.Line, StepId: null, Code: "script_syntax"));
            }
            else if (issue.Id.StartsWith("lib:", StringComparison.Ordinal))
            {
                errors.Add(new WorkflowError(
                    $"Biblioteca '{issue.Id[4..]}': {FirstLine(issue.Message)}", issue.Line, StepId: null, Code: "script_syntax",
                    File: $"{PackageFormat.ScriptsFolder}/{issue.Id[4..]}.js"));
            }
            else if (issue.Id.Length == 0)
            {
                warnings.Add(new WorkflowWarning("No se pudo comprobar la sintaxis de los scripts: " + issue.Message));
            }
            else if (scriptSteps.FirstOrDefault(s => s.Id == issue.Id) is { } step)
            {
                int? yamlLine = FirstLine(yaml, map, step, "script") is var first && first > 0 && issue.Line is { } l ? first + l - 1 : map.LineOf(step, "script");
                errors.Add(new WorkflowError(
                    $"Step '{issue.Id}': {FirstLine(issue.Message)}", yamlLine, StepId: issue.Id, Code: "script_syntax", CodeLine: issue.Line));
            }
        }

        return (errors, warnings);
    }

    /// <summary>
    /// <see cref="CodeCompletion.CheckJavaScriptAsync"/>: <paramref name="text"/> as the library <paramref name="library"/> (replacing the package's
    /// one, or added), compiled with the other libraries of the run's catalog in one worker and listed (its top-level code runs only there, in a
    /// throwaway context with the run's limits). Another library that does not compile is reported with its file and left out of a second pass, so
    /// the checked one is still listed.
    /// </summary>
    internal static async Task<CodeCheckResult> CheckLibraryAsync(
        WorkflowDesignerOptions options, IPackageFolder package, string library, string text, string? function, CancellationToken cancellationToken)
    {
        (IScriptCatalog catalog, string? catalogProblem) = EngineCatalog(options, package);
        List<CodeCheckDiagnostic> diagnostics = [];
        if (catalogProblem != null)
        {
            diagnostics.Add(new CodeCheckDiagnostic("warning", "JavaScript: " + catalogProblem, Code: "script_catalog"));
        }

        string id = "lib:" + library;
        List<ScriptSyntaxItem> items = [new ScriptSyntaxItem(id, IsLibrary: true, text)];
        items.AddRange(catalog.Libraries.Where(l => l.Name != library).Select(l => new ScriptSyntaxItem("lib:" + l.Name, IsLibrary: true, l.Source)));
        ScriptCheckResult result = await SyntaxAsync(items, [library], cancellationToken);

        HashSet<string> broken = new(StringComparer.Ordinal);
        foreach (ScriptSyntaxIssue issue in result.Issues)
        {
            if (issue.Id.Length == 0)
            {
                diagnostics.Add(new CodeCheckDiagnostic("warning", "No se pudo comprobar el JavaScript: " + FirstLine(issue.Message), Code: "script_check"));
            }
            else if (issue.Id == id)
            {
                (int? line, int? column) = CodeCompletion.PositionIn(issue.Message);
                diagnostics.Add(new CodeCheckDiagnostic("error", FirstLine(issue.Message), line ?? issue.Line, column, Code: "script_syntax"));
            }
            else if (issue.Id.StartsWith("lib:", StringComparison.Ordinal))
            {
                broken.Add(issue.Id[4..]);
                diagnostics.Add(new CodeCheckDiagnostic(
                    "warning", $"Otra librería no compila ('{issue.Id[4..]}'): {FirstLine(issue.Message)}", File: $"{PackageFormat.ScriptsFolder}/{issue.Id[4..]}.js", Code: "script_syntax"));
            }
        }

        // The checked library compiles but another one stopped the bundle: list it again without the broken ones.
        if (broken.Count > 0 && !diagnostics.Any(d => d.Code == "script_syntax" && d.File == null))
        {
            result = await SyntaxAsync([.. items.Where(i => !broken.Contains(i.Id[4..]))], [library], cancellationToken);
        }

        IReadOnlyList<string>? exports = null;
        if (result.Exports.TryGetValue(library, out ScriptLibraryExports? listed))
        {
            if (listed.Error != null)
            {
                (int? line, int? column) = CodeCompletion.PositionIn(listed.Error);
                diagnostics.Add(new CodeCheckDiagnostic("error", "Falla al cargar la librería: " + FirstLine(listed.Error), line, column, Code: "js_load"));
            }
            else
            {
                exports = listed.Functions;
                if (!string.IsNullOrEmpty(function) && !listed.Functions.Contains(function, StringComparer.Ordinal))
                {
                    diagnostics.Add(new CodeCheckDiagnostic(
                        "error",
                        $"La librería no exporta la función '{function}' (exporta: {(listed.Functions.Count == 0 ? "ninguna" : string.Join(", ", listed.Functions))}).",
                        Code: "js_function"));
                }
            }
        }

        return CodeCheckResult.Of(diagnostics, exports);
    }

    /// <summary>
    /// <see cref="CodeCompletion.CheckJavaScriptStepAsync"/>: <paramref name="script"/> as the function of the step <paramref name="stepId"/>, in
    /// one bundle with the libraries of the run's catalog, compiled in one worker and not run (the syntax check of the validation, for one
    /// step whose text is not saved). A library that does not compile is a warning with its file: only the ones the step <c>uses</c> would
    /// stop its run. With <paramref name="uses"/>, the static hints of <see cref="ScriptChecks.Check"/> too.
    /// </summary>
    internal static async Task<CodeCheckResult> CheckStepAsync(
        WorkflowDesignerOptions options, IPackageFolder package, string stepId, string script, IReadOnlyList<string>? uses, IReadOnlyList<string>? allow,
        CancellationToken cancellationToken)
    {
        List<CodeCheckDiagnostic> diagnostics = [];
        if (string.IsNullOrWhiteSpace(script))
        {
            // What the step itself answers when it runs with no script (ScriptStep.ExecuteAsync).
            diagnostics.Add(new CodeCheckDiagnostic("error", "El script está vacío: el step fallaría con «the 'script' property is empty.».", Code: "script_empty"));
            return CodeCheckResult.Of(diagnostics);
        }

        (IScriptCatalog catalog, string? catalogProblem) = EngineCatalog(options, package);
        if (catalogProblem != null)
        {
            diagnostics.Add(new CodeCheckDiagnostic("warning", "JavaScript: " + catalogProblem, Code: "script_catalog"));
        }

        if (uses != null)
        {
            foreach (ScriptIssue issue in ScriptChecks.Check(script, uses, allow ?? [], catalog, Grantable(options, package.Manifest)))
            {
                diagnostics.Add(new CodeCheckDiagnostic(issue.IsError ? "error" : "warning", issue.Message, issue.Line, Code: issue.Code));
            }
        }

        // The id errors are reported under: the step's, unless it could be taken for a library's.
        string id = stepId.StartsWith("lib:", StringComparison.Ordinal) ? "step:" + stepId : stepId;
        List<ScriptSyntaxItem> items = [new ScriptSyntaxItem(id, IsLibrary: false, script)];
        items.AddRange(catalog.Libraries.Select(l => new ScriptSyntaxItem("lib:" + l.Name, IsLibrary: true, l.Source)));
        ScriptCheckResult result = await SyntaxAsync(items, [], cancellationToken);
        foreach (ScriptSyntaxIssue issue in result.Issues)
        {
            if (issue.Id.Length == 0)
            {
                diagnostics.Add(new CodeCheckDiagnostic("warning", "No se pudo comprobar el JavaScript: " + FirstLine(issue.Message), Code: "script_check"));
            }
            else if (issue.Id == id)
            {
                // Line and column of the step's own text (the worker's column counts the function header on the first line).
                diagnostics.Add(new CodeCheckDiagnostic("error", FirstLine(issue.Message), issue.Line, issue.Column, Code: "script_syntax"));
            }
            else if (issue.Id.StartsWith("lib:", StringComparison.Ordinal))
            {
                diagnostics.Add(new CodeCheckDiagnostic(
                    "warning", $"Una librería no compila ('{issue.Id[4..]}'): {FirstLine(issue.Message)}", File: $"{PackageFormat.ScriptsFolder}/{issue.Id[4..]}.js", Code: "script_syntax"));
            }
        }

        return CodeCheckResult.Of(diagnostics);
    }

    /// <summary>The <c>js:</c> names of a step's <c>validators</c>, <c>resultValidators</c> and <c>hooks</c> (key <c>hooks.&lt;slot&gt;</c>).</summary>
    internal static IEnumerable<(StepNode Step, string Key, string Name)> JsReferences(StepNode step)
        => (step.Validators ?? []).Select(n => (step, "validators", n))
            .Concat((step.ResultValidators ?? []).Select(n => (step, "resultValidators", n)))
            .Concat((step.Hooks ?? []).Select(h => (step, "hooks." + h.Key, h.Value)))
            .Where(r => r.Item3.StartsWith(JsValidatorName.Prefix, StringComparison.Ordinal));

    /// <summary>Why the slot <paramref name="slot"/> of <paramref name="step"/>'s type takes no JavaScript hook, or null (an unknown slot is HookChecks' to report).</summary>
    private static string? JsSlotProblem(StepCatalog catalog, StepNode step, string slot)
    {
        Type? type = catalog.Find(step.Type ?? StepCatalog.ImplicitGroupTag)?.Type;
        AITaskAgent.Core.Hooks.HookSlot? found = type == null ? null : AITaskAgent.Core.Hooks.HookSlots.For(type).FirstOrDefault(s => s.Name == slot);
        return found == null ? null : JsHookSlots.Unsupported(found);
    }

    /// <summary>Compiles <paramref name="items"/> in one worker and lists what the libraries <paramref name="exports"/> export; cached by the texts.</summary>
    private static async Task<ScriptCheckResult> SyntaxAsync(List<ScriptSyntaxItem> items, IReadOnlyList<string> exports, CancellationToken cancellationToken)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\u0001', items.OrderBy(i => i.Id, StringComparer.Ordinal).Select(i => $"{i.Id}\u0002{i.IsLibrary}\u0002{i.Script}"))
            + "\u0003" + string.Join('\u0001', exports.Order(StringComparer.Ordinal)))));
        if (SyntaxCache.TryGetValue(key, out ScriptCheckResult? known))
        {
            return known;
        }

        ScriptCheckResult result = await ScriptSyntax.CheckAsync(items, exports, cancellationToken);
        // A failure to run the check itself (no worker) is not cached: the next validation tries again.
        if (result.Issues.All(i => i.Id.Length > 0))
        {
            if (SyntaxCache.Count > 200)
            {
                SyntaxCache.Clear();
            }

            SyntaxCache[key] = result;
        }

        return result;
    }

    private static string FirstLine(string message) => message.Split('\n')[0].Trim();

    private static string Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? text) && text != null ? text : "";

    private static List<string> Names(JsonNode? node)
        => node is JsonArray array
            ? [.. array.Select(Text).Where(n => n.Length > 0)]
            : [];

    /// <summary>The 1-based line of the YAML where the first line of the step's <paramref name="key"/> text is (the line after the key for a block scalar); 0 when unknown.</summary>
    private static int FirstLine(string yaml, YamlLineMap map, StepNode step, string key)
    {
        if (map.LineOf(step, key) is not { } keyLine)
        {
            return 0;
        }

        string[] lines = yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (keyLine - 1 < lines.Length)
        {
            string line = lines[keyLine - 1];
            int colon = line.IndexOf(key + ":", StringComparison.Ordinal);
            if (colon >= 0 && line[(colon + key.Length + 1)..].TrimStart() is ['|' or '>', ..])
            {
                return keyLine + 1;
            }
        }

        return keyLine;
    }
}
