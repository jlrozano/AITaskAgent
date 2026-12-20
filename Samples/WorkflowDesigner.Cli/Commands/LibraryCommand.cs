using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Cli.Commands;

/// <summary>
/// <c>library list|import|export|template|config</c>: the workspace library (<c>library/configs/&lt;n&gt;.zip</c> and
/// <c>library/templates/&lt;n&gt;.zip</c>, specification §6 and §7), always by copy. Everything works on <c>--workspace</c>; the
/// packages it edits (<c>--package</c>, <c>--from</c>) are any zip on disk and are rewritten in place (atomically, RN-07).
/// </summary>
internal static class LibraryCommand
{
    private const string Usage = """
        library list [configs|templates] [--json]
               library import configs|templates <file.zip> [--name <name>]
               library export configs|templates <name> -o <file.zip> [--strip [--empty]]
               library template show <name> [--json]
               library template instantiate <name> --package <package.zip> [--param k=v ...] [--params-json '<json>'] [--prefix <p>]
                                            [--after <stepId> | --into <stepId>[/<container>[/<case>]]] [--json]
               library config save [<name>] --from <package.zip> [--strip [--empty]] [--description <text>] [--overwrite]
               library config apply <name> --package <package.zip> [--mode replace|merge] [--sections ...]
               library config import --source <other.zip> --package <package.zip> [--mode merge|replace] [--sections providers,profiles,mcp,timeouts,storage,filetools,plugins:<Name>] (--list-sections shows what the source has)
               (every library command needs --workspace <dir>; --data <dir> and --key-file/--key/WORKFLOW_DESIGNER_KEY are optional)
        """;

    private static readonly OptionSpec[] Options =
    [
        new("workspace", true), new("data", true), new("json", false), new("name", true), new("out", true, 'o'),
        new("package", true), new("param", true, Repeatable: true), new("params-json", true), new("prefix", true),
        new("after", true), new("into", true), new("from", true), new("strip", false), new("empty", false),
        new("description", true), new("overwrite", false), new("mode", true), new("source", true), new("sections", true), new("list-sections", false),
        .. MasterKey.Options
    ];

    private static readonly string[] Common = ["workspace", "data", "key", "key-file"];

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var parsed = CliArguments.Parse(args, Options);
        if (parsed.HelpRequested || parsed.Positionals.Count == 0)
        {
            await stdout.WriteLineAsync(Help.ForCommand(Usage));
            return parsed.HelpRequested ? ExitCodes.Success : ExitCodes.Usage;
        }

        var group = parsed.Positionals[0];
        var rest = parsed.Positionals.Skip(1).ToList();
        string[] allowed;
        string action = group;
        switch (group)
        {
            case "list":
                allowed = ["json"];
                break;
            case "import":
                allowed = ["name"];
                break;
            case "export":
                allowed = ["out", "strip", "empty"];
                break;
            case "template":
                action = rest.Count > 0 ? rest[0] : throw new UsageException("library template needs an action (show, instantiate).");
                rest = [.. rest.Skip(1)];
                allowed = action switch
                {
                    "show" => ["json"],
                    "instantiate" => ["package", "param", "params-json", "prefix", "after", "into", "json"],
                    _ => throw new UsageException($"Unknown library template action '{action}' (show, instantiate).")
                };
                break;
            case "config":
                action = rest.Count > 0 ? rest[0] : throw new UsageException("library config needs an action (save, apply).");
                rest = [.. rest.Skip(1)];
                allowed = action switch
                {
                    "save" => ["from", "strip", "empty", "description", "overwrite"],
                    "apply" => ["package", "mode", "sections"],
                    "import" => ["package", "mode", "source", "sections", "list-sections"],
                    _ => throw new UsageException($"Unknown library config action '{action}' (save, apply, import).")
                };
                break;
            default:
                throw new UsageException($"Unknown library command '{group}' (list, import, export, template, config).");
        }

        var label = group is "template" or "config" ? $"library {group} {action}" : $"library {group}";
        foreach (var option in Options.Select(o => o.Name).Where(o => parsed.Has(o) && !allowed.Contains(o) && !Common.Contains(o)))
        {
            throw new UsageException($"Option '--{option}' does not apply to '{label}'.");
        }

        var workspace = parsed.Get("workspace") ?? throw new UsageException($"{label} needs --workspace <dir> (the workspace with library/).");
        var key = MasterKey.Resolve(parsed, stderr);
        await using var host = CliHost.Open(workspace, parsed.Get("data"), key);
        var library = host.Services.GetRequiredService<LibraryStore>();

        return label switch
        {
            "library list" => await ListAsync(library, rest, parsed.Has("json"), stdout),
            "library import" => await ImportAsync(library, rest, parsed.Get("name"), stdout),
            "library export" => await ExportAsync(library, rest, parsed, host, key, stdout, stderr),
            "library template show" => await ShowTemplateAsync(library, Single(rest, "library template show needs exactly one template name."), parsed.Has("json"), stdout),
            "library template instantiate" => await InstantiateAsync(
                host, library, Single(rest, "library template instantiate needs exactly one template name."), parsed, host.Services.GetRequiredService<YamlReader>(), key, stdout, stderr),
            "library config save" => await SaveConfigAsync(library, rest, parsed, key, stdout, stderr),
            "library config import" => rest.Count == 0
                ? await ImportConfigAsync(host, parsed, key, stdout, stderr)
                : throw new UsageException("library config import takes no positional arguments (use --source and --package)."),
            _ => await ApplyConfigAsync(host, Single(rest, "library config apply needs exactly one configuration name."), parsed, key, stdout, stderr)
        };
    }

    private static string Single(List<string> rest, string message) => rest.Count == 1 ? rest[0] : throw new UsageException(message);

    private static LibraryKind ParseKind(string? segment)
        => LibraryKinds.TryParse(segment, out var kind) ? kind : throw new UsageException($"'{segment}' is not a library kind (configs or templates).");

    // ── list / import / export ──────────────────────────────────────────────

    private static async Task<int> ListAsync(LibraryStore library, List<string> rest, bool json, TextWriter stdout)
    {
        if (rest.Count > 1)
        {
            throw new UsageException("library list takes at most one kind (configs or templates).");
        }

        var kinds = rest.Count == 1 ? [ParseKind(rest[0])] : new[] { LibraryKind.Config, LibraryKind.Template };
        var items = kinds.SelectMany(library.List).ToList();
        if (json)
        {
            await stdout.WriteLineAsync(WorkflowJson.Serialize(items, indented: true));
            return ExitCodes.Success;
        }

        foreach (var kind in kinds)
        {
            await stdout.WriteLineAsync($"{kind.Segment()}:");
            var ofKind = items.Where(i => i.Kind == kind.ManifestKind()).ToList();
            if (ofKind.Count == 0)
            {
                await stdout.WriteLineAsync("  (none)");
            }

            foreach (var item in ofKind)
            {
                var details = new List<string>();
                if (item.Problems.Count > 0)
                {
                    details.Add(string.Join("; ", item.Problems));
                }
                else if (kind == LibraryKind.Config)
                {
                    details.Add(item.HasSecrets ? "encrypted keys" : "no encrypted keys");
                }
                else
                {
                    details.Add($"{item.Steps ?? 0} step(s)");
                    details.Add(item.Parameters is { Count: > 0 } p ? $"parameters: {string.Join(", ", p)}" : "no parameters");
                }

                if (!string.IsNullOrWhiteSpace(item.Description))
                {
                    details.Add(item.Description);
                }

                await stdout.WriteLineAsync($"  {item.Name}  [{string.Join("; ", details)}]");
            }
        }

        return ExitCodes.Success;
    }

    private static async Task<int> ImportAsync(LibraryStore library, List<string> rest, string? name, TextWriter stdout)
    {
        if (rest.Count != 2)
        {
            throw new UsageException("library import needs a kind (configs or templates) and a .zip file.");
        }

        var kind = ParseKind(rest[0]);
        if (!File.Exists(rest[1]))
        {
            throw new UsageException($"File '{rest[1]}' does not exist.");
        }

        await using var stream = File.OpenRead(rest[1]);
        var item = library.Import(kind, stream, name);
        await stdout.WriteLineAsync($"imported {item.Kind} '{item.Name}' into {kind.Segment()}/{item.File}");
        return ExitCodes.Success;
    }

    private static async Task<int> ExportAsync(
        LibraryStore library, List<string> rest, CliArguments parsed, CliHost host, MasterKey? key, TextWriter stdout, TextWriter stderr)
    {
        if (rest.Count != 2)
        {
            throw new UsageException("library export needs a kind (configs or templates) and a name.");
        }

        var kind = ParseKind(rest[0]);
        var output = parsed.Get("out") ?? throw new UsageException("library export needs -o <file.zip>.");
        if ((parsed.Has("strip") || parsed.Has("empty")) && kind != LibraryKind.Config)
        {
            throw new UsageException("--strip and --empty only apply to configurations: a template carries no keys.");
        }

        if (parsed.Has("empty") && !parsed.Has("strip"))
        {
            throw new UsageException("--empty goes with --strip.");
        }

        var exported = library.Export(kind, rest[1]);
        var full = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var variables = Array.Empty<string>();
        if (parsed.Has("strip"))
        {
            var reader = host.Services.GetRequiredService<YamlReader>();
            var contents = PackageArchive.Read(exported.Content, reader);
            var result = PackageSecrets.Strip(contents, parsed.Has("empty") ? StripStyle.Empty : StripStyle.Variables);
            PackageArchive.WriteFile(full, contents, reader);
            variables = [.. result.RequiredVariables];
            foreach (var blanked in result.Blanked)
            {
                await stderr.WriteLineAsync($"emptied: {blanked}");
            }
        }
        else
        {
            await File.WriteAllBytesAsync(full, exported.Content);
        }

        foreach (var variable in variables)
        {
            await stdout.WriteLineAsync(variable);
        }

        await stderr.WriteLineAsync($"exported {kind.ManifestKind()} '{rest[1]}' to {output}"
                                    + (parsed.Has("strip") ? " without its keys" + (variables.Length > 0 ? "; define the variables listed on stdout." : ".") : "."));
        return ExitCodes.Success;
    }

    // ── templates ───────────────────────────────────────────────────────────

    private static async Task<int> ShowTemplateAsync(LibraryStore library, string name, bool json, TextWriter stdout)
    {
        var detail = await library.GetTemplateAsync(name);
        if (json)
        {
            await stdout.WriteLineAsync(WorkflowJson.Serialize(detail, indented: true));
            return ExitCodes.Success;
        }

        var text = new StringBuilder();
        text.AppendLine($"{detail.Manifest.Name}  (template, id {detail.Manifest.Id})");
        if (!string.IsNullOrWhiteSpace(detail.Template.Description))
        {
            text.AppendLine($"  description: {detail.Template.Description}");
        }

        text.AppendLine($"  steps:       {detail.Template.AllSteps().Count()} ({string.Join(", ", detail.Template.Steps.Select(s => s.Id))})");
        var required = detail.Parameters?["required"] is JsonArray array ? array.Select(n => n?.GetValue<string>()).ToHashSet() : [];
        if (detail.Parameters?["properties"] is JsonObject properties && properties.Count > 0)
        {
            text.AppendLine("  parameters:");
            foreach (var (parameter, schema) in properties)
            {
                var type = schema?["type"]?.ToJsonString().Trim('"') ?? "any";
                var fallback = schema is JsonObject o && o.ContainsKey("default") ? $", default {o["default"]!.ToJsonString()}" : string.Empty;
                var describe = schema?["description"]?.GetValue<string>();
                text.AppendLine($"    {parameter} ({type}{(required.Contains(parameter) ? ", required" : string.Empty)}{fallback}){(describe != null ? ": " + describe : string.Empty)}");
            }
        }
        else
        {
            text.AppendLine("  parameters:  (none)");
        }

        text.AppendLine($"  needs:       profiles {Join(detail.Requires.Profiles)}; profile parameters {Join(detail.Requires.ProfileParameters)}; schemas {Join(detail.Requires.Schemas)}; prompts {Join(detail.Requires.Prompts)}; tools {Join(detail.Requires.Tools)}");
        foreach (var warning in detail.Warnings)
        {
            text.AppendLine($"  warning: {warning}");
        }

        await stdout.WriteAsync(text.ToString());
        return ExitCodes.Success;

        static string Join(IReadOnlyList<string> values) => values.Count == 0 ? "(none)" : string.Join(", ", values);
    }

    /// <summary>
    /// Inserts a library template into the workflow of a package zip and saves the package: the template's steps are copied
    /// (typed parameters, ids remapped against the document, schemas and prompts copied or reused) and the result is plain steps.
    /// Where: at the end of the root list, unless <c>--after &lt;stepId&gt;</c> (right after that step, in whichever list it is)
    /// or <c>--into &lt;stepId&gt;[/&lt;container&gt;[/&lt;case&gt;]]</c> (at the end of that container) say otherwise.
    /// </summary>
    private static async Task<int> InstantiateAsync(
        CliHost host, LibraryStore library, string template, CliArguments parsed, YamlReader reader, MasterKey? key, TextWriter stdout, TextWriter stderr)
    {
        var zip = parsed.Get("package") ?? throw new UsageException("library template instantiate needs --package <package.zip>.");
        if (parsed.Has("after") && parsed.Has("into"))
        {
            throw new UsageException("Use either --after or --into, not both.");
        }

        var detail = await library.GetTemplateAsync(template);
        var values = BuildParameters(parsed, detail);
        var prefix = parsed.Get("prefix");

        (InstantiateResult result, string destination) outcome;
        try
        {
            outcome = await PackageEditing.EditAsync(zip, host, key, stderr, async (lib, temp, session) =>
        {
            var document = reader.Read(session.Workspace.ReadWorkflow()).Document;
            var (list, index, placeText) = Destination(document, parsed.Get("after"), parsed.Get("into"));

            // Without a layout nothing is written; with one, the new steps go below what is already placed.
            var layout = session.Workspace.ReadLayout();
            double? top = layout is { Positions.Count: > 0 } ? layout.Positions.Values.Max(p => p.Y) + 150 : null;

            var inserted = await lib.InstantiateAsync(
                template, session,
                new InstantiateRequest
                {
                    Params = values,
                    Prefix = prefix,
                    ExistingIds = [.. document.AllSteps().Select(s => s.Id)],
                    X = top == null ? null : 0,
                    Y = top
                });

            list.InsertRange(index ?? list.Count, inserted.Steps);
            if (layout != null)
            {
                foreach (var (id, point) in inserted.Layout.Positions)
                {
                    layout.Positions[id] = point;
                }
            }

            session.Workspace.SaveWorkflow(YamlEmitter.Emit(document), layout);

            // §7.3: the result is checked against the package, as warnings (the insertion has happened).
            var check = await temp.Services.GetRequiredService<WorkflowValidator>().ValidatePackageAsync(session);
            foreach (var problem in check.Errors)
            {
                await stderr.WriteLineAsync($"warning: after the insertion the workflow does not validate: {problem.Message}"
                                            + (problem.StepId != null ? $" [step '{problem.StepId}']" : string.Empty));
            }

            return (inserted, placeText);
            });
        }
        catch (ArgumentException ex) when (ex.GetType() == typeof(ArgumentException))
        {
            // The prefix: the only argument the Core refuses with the plain exception.
            throw new UsageException(ex.Message);
        }

        var (result, destination) = outcome;

        foreach (var warning in result.Warnings)
        {
            await stderr.WriteLineAsync($"warning: {warning}");
        }

        if (parsed.Has("json"))
        {
            var summary = new JsonObject
            {
                ["template"] = template,
                ["package"] = zip,
                ["destination"] = destination,
                ["stepIds"] = new JsonArray(result.StepIds.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()),
                ["resources"] = JsonSerializer.SerializeToNode(result.Resources, WorkflowJson.Options),
                ["warnings"] = new JsonArray(result.Warnings.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray())
            };
            await stdout.WriteLineAsync(summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = WorkflowJson.Options.Encoder }));
            return ExitCodes.Success;
        }

        await stdout.WriteLineAsync($"inserted template '{template}' into {zip} {destination}: {string.Join(", ", result.StepIds)}");
        var copied = result.Resources.Schemas.Select(n => "schemas/" + n).Concat(result.Resources.Prompts.Select(n => "prompts/" + n)).ToList();
        if (copied.Count > 0)
        {
            await stdout.WriteLineAsync($"copied: {string.Join(", ", copied)}");
        }

        foreach (var (from, to) in result.Resources.Renamed)
        {
            await stdout.WriteLineAsync($"renamed: {from} -> {to}");
        }

        foreach (var reused in result.Resources.Reused)
        {
            await stdout.WriteLineAsync($"reused: {reused}");
        }

        return ExitCodes.Success;
    }

    /// <summary>
    /// The values of the parameters: <c>--params-json</c> first, then each <c>--param name=value</c> over it. A value is typed by the
    /// template's schema: a <c>string</c> parameter keeps the text as it is (<c>--param n=3</c> is the text "3"); an integer, a number,
    /// a boolean, an array or an object is read as JSON; with no declared type, JSON if it parses and text if not. A value that does
    /// not fit is the Core's to refuse (nothing is written then).
    /// </summary>
    private static JsonObject BuildParameters(CliArguments parsed, TemplateDetail detail)
    {
        var values = new JsonObject();
        if (parsed.Get("params-json") is { } json)
        {
            try
            {
                values = JsonNode.Parse(json) as JsonObject ?? throw new UsageException("--params-json must be a JSON object.");
            }
            catch (JsonException ex)
            {
                throw new UsageException($"--params-json is not valid JSON: {ex.Message}");
            }
        }

        var given = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in parsed.GetAll("param"))
        {
            var equals = pair.IndexOf('=');
            if (equals <= 0)
            {
                throw new UsageException($"--param expects name=value, not '{pair}'.");
            }

            var name = pair[..equals];
            if (!given.Add(name))
            {
                throw new UsageException($"Parameter '{name}' was given more than once.");
            }

            var type = detail.Parameters?["properties"]?[name]?["type"] is JsonValue t && t.TryGetValue(out string? declared) ? declared : null;
            values[name] = Typed(pair[(equals + 1)..], type);
        }

        return values;

        static JsonNode? Typed(string text, string? type)
        {
            if (type == "string")
            {
                return JsonValue.Create(text);
            }

            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                return JsonValue.Create(text);
            }
        }
    }

    /// <summary>Where the steps go: the end of the root, right after a step, or the end of a container.</summary>
    private static (List<StepNode> List, int? Index, string Description) Destination(WorkflowDocument document, string? after, string? into)
    {
        if (after != null)
        {
            foreach (var list in AllLists(document.Steps))
            {
                var at = list.FindIndex(s => string.Equals(s.Id, after, StringComparison.Ordinal));
                if (at >= 0)
                {
                    return (list, at + 1, $"after step '{after}'");
                }
            }

            throw new UsageException($"--after: the workflow has no step '{after}'.");
        }

        if (into == null)
        {
            return (document.Steps, null, "at the end of the root");
        }

        var parts = into.Split('/');
        var step = document.AllSteps().FirstOrDefault(s => string.Equals(s.Id, parts[0], StringComparison.Ordinal))
                   ?? throw new UsageException($"--into: the workflow has no step '{parts[0]}'.");
        if (step.Containers is not { Count: > 0 } containers)
        {
            throw new UsageException($"--into: step '{step.Id}' has no step containers.");
        }

        string containerName;
        if (parts.Length >= 2)
        {
            containerName = containers.Keys.FirstOrDefault(k => string.Equals(k, parts[1], StringComparison.OrdinalIgnoreCase))
                            ?? throw new UsageException($"--into: step '{step.Id}' has no container '{parts[1]}' (it has: {string.Join(", ", containers.Keys)}).");
        }
        else if (containers.Count == 1)
        {
            containerName = containers.Keys.First();
        }
        else
        {
            throw new UsageException($"--into: step '{step.Id}' has several containers ({string.Join(", ", containers.Keys)}): use {step.Id}/<container>.");
        }

        var container = containers[containerName];
        if (!container.IsMap)
        {
            if (parts.Length > 2)
            {
                throw new UsageException($"--into: container '{containerName}' of step '{step.Id}' is a list, not a set of named cases.");
            }

            return (container.Steps!, null, $"into '{step.Id}/{containerName}'");
        }

        var map = container.Map!;
        if (parts.Length < 3)
        {
            throw new UsageException($"--into: container '{containerName}' of step '{step.Id}' has named cases ({string.Join(", ", map.Keys)}): use {step.Id}/{containerName}/<case>.");
        }

        var caseName = map.Keys.FirstOrDefault(k => string.Equals(k, parts[2], StringComparison.OrdinalIgnoreCase))
                       ?? throw new UsageException($"--into: '{containerName}' of step '{step.Id}' has no case '{parts[2]}' (it has: {string.Join(", ", map.Keys)}).");
        return (map[caseName], null, $"into '{step.Id}/{containerName}/{caseName}'");
    }

    /// <summary>Every list of steps of a workflow: the root and each container of each step.</summary>
    private static IEnumerable<List<StepNode>> AllLists(List<StepNode> root)
    {
        yield return root;
        foreach (var step in root)
        {
            if (step.Containers == null)
            {
                continue;
            }

            foreach (var container in step.Containers.Values)
            {
                foreach (var nested in container.IsMap ? container.Map!.Values.SelectMany(AllListsOf) : AllListsOf(container.Steps!))
                {
                    yield return nested;
                }
            }
        }

        static IEnumerable<List<StepNode>> AllListsOf(List<StepNode> list) => AllLists(list);
    }

    // ── configurations ──────────────────────────────────────────────────────

    /// <summary>
    /// Saves the configuration of a package zip as <c>library/configs/&lt;name&gt;.zip</c> (RF-10). With <c>--strip</c> the keys
    /// become <c>${WD_...}</c> variables (listed on stdout) or, with <c>--empty</c>, empty values.
    /// </summary>
    private static async Task<int> SaveConfigAsync(LibraryStore library, List<string> rest, CliArguments parsed, MasterKey? key, TextWriter stdout, TextWriter stderr)
    {
        var zip = parsed.Get("from") ?? throw new UsageException("library config save needs --from <package.zip>.");
        if (rest.Count > 1)
        {
            throw new UsageException("library config save takes at most one name (default: the package's file name).");
        }

        if (parsed.Has("empty") && !parsed.Has("strip"))
        {
            throw new UsageException("--empty goes with --strip.");
        }

        if (!File.Exists(zip))
        {
            throw new UsageException($"Package file '{zip}' does not exist.");
        }

        var stem = Path.GetFileNameWithoutExtension(zip);
        var name = rest.Count == 1 ? rest[0] : WorkspaceStore.IsValidName(stem) ? stem : throw new UsageException($"'{stem}' is not a valid library name: give one.");
        var style = parsed.Has("empty") ? StripStyle.Empty : StripStyle.Variables;

        await using var temp = CliHost.OpenTemporary(key);
        var folder = TempFolders.NewPath();
        using var package = temp.Packages.ExtractFile(zip, folder);
        if (package.Manifest.Kind != PackageFormat.KindWorkflow)
        {
            throw new UsageException($"'{zip}' is a package of kind '{package.Manifest.Kind}', not a workflow.");
        }

        var item = library.SaveConfigFromPackage(
            name, package, parsed.Has("strip") ? SecretsExportMode.Strip : SecretsExportMode.Keep, style, parsed.Get("description"), parsed.Has("overwrite"));

        if (parsed.Has("strip"))
        {
            // The same replacement on a copy of the package's configuration tells which variables the library entry needs.
            var config = (JsonObject)ConfigJson.Of(PackageArchive.FromDirectory(package.Directory)).DeepClone();
            var stripped = PackageSecrets.StripConfig(config, style);
            foreach (var variable in stripped.RequiredVariables)
            {
                await stdout.WriteLineAsync(variable);
            }

            foreach (var blanked in stripped.Blanked)
            {
                await stderr.WriteLineAsync($"emptied: {blanked}");
            }
        }

        await stderr.WriteLineAsync($"saved configuration '{item.Name}' (library/configs/{item.File})"
                                    + (parsed.Has("strip") ? " without keys." : item.HasSecrets ? " with its encrypted keys." : "."));
        return ExitCodes.Success;
    }

    /// <summary>
    /// Imports the <c>config.json</c> of another package zip (<c>--source</c>) into a package zip (<c>--package</c>) and saves it:
    /// <c>merge</c> (default) adds the missing providers, profiles and MCP servers; <c>replace</c> copies the whole configuration.
    /// Keys are copied as stored (encrypted ones open with the same master password), never in plaintext.
    /// </summary>
    private static async Task<int> ImportConfigAsync(CliHost host, CliArguments parsed, MasterKey? key, TextWriter stdout, TextWriter stderr)
    {
        var source = parsed.Get("source") ?? throw new UsageException("library config import needs --source <other.zip> (where the configuration comes from).");
        if (!File.Exists(source))
        {
            throw new UsageException($"Package file '{source}' does not exist.");
        }

        if (parsed.Has("list-sections"))
        {
            // Preview: what the source has, to choose --sections from.
            var preview = PackageArchive.Read(source, host.Services.GetRequiredService<YamlReader>());
            var sourceJson = JsonNode.Parse(preview.TryGetText(PackageFormat.ConfigEntry) ?? "{}") as JsonObject ?? [];
            foreach (var section in ConfigSections.Describe(sourceJson))
            {
                await stdout.WriteLineAsync(section.Names.Count > 0 ? $"{section.Id}\t{section.Count}\t{string.Join(", ", section.Names)}" : $"{section.Id}\t{section.Count}");
            }

            return ExitCodes.Success;
        }

        var zip = parsed.Get("package") ?? throw new UsageException("library config import needs --package <package.zip> (the destination).");
        var sections = ParseSections(parsed);
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(zip), StringComparison.OrdinalIgnoreCase))
        {
            throw new UsageException("--source and --package are the same file.");
        }

        var mode = (parsed.Get("mode") ?? "merge") switch
        {
            "replace" => ApplyMode.Replace,
            "merge" => ApplyMode.Merge,
            var other => throw new UsageException($"--mode must be replace or merge, not '{other}'.")
        };

        var contents = PackageArchive.Read(source, host.Services.GetRequiredService<YamlReader>());
        if (contents.Manifest.Kind != PackageFormat.KindWorkflow)
        {
            throw new UsageException($"'{source}' is a package of kind '{contents.Manifest.Kind}', not a workflow.");
        }

        var sourceConfig = JsonNode.Parse(contents.TryGetText(PackageFormat.ConfigEntry) ?? "{}") as JsonObject ?? [];
        var applied = await PackageEditing.EditAsync(zip, host, key, stderr, (lib, _, session) => Task.FromResult(lib.ApplyConfigObject(sourceConfig, session, mode, sections)));

        await stdout.WriteLineAsync($"imported the configuration of {source} into {zip} ({applied.Mode})");
        foreach (var conflict in applied.Conflicts)
        {
            await stdout.WriteLineAsync($"kept the package's {conflict.Kind} '{conflict.Name}' (the source has one with that name)");
        }

        foreach (var reenter in applied.Reenter)
        {
            await stderr.WriteLineAsync($"warning: enter again (it does not decrypt here): {reenter}");
        }

        foreach (var warning in applied.Warnings)
        {
            await stderr.WriteLineAsync($"warning: {warning}");
        }

        return ExitCodes.Success;
    }

    /// <summary>Applies a library configuration to a package zip (RF-11, RF-12) and saves it: <c>replace</c> (default) or <c>merge</c>.</summary>
    /// <summary><c>--sections providers,profiles,plugins:Name</c> (the former <c>roles</c> is read as <c>profiles</c>): only those sections; absent = the whole configuration.</summary>
    private static IReadOnlyList<string>? ParseSections(CliArguments parsed)
    {
        if (parsed.Get("sections") is not { } text)
        {
            return null;
        }

        try
        {
            return ConfigSections.Normalize(text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        catch (ArgumentException ex)
        {
            throw new UsageException("--sections: " + ex.Message);
        }
    }

    private static async Task<int> ApplyConfigAsync(CliHost host, string name, CliArguments parsed, MasterKey? key, TextWriter stdout, TextWriter stderr)
    {
        var zip = parsed.Get("package") ?? throw new UsageException("library config apply needs --package <package.zip>.");
        var mode = (parsed.Get("mode") ?? "replace") switch
        {
            "replace" => ApplyMode.Replace,
            "merge" => ApplyMode.Merge,
            var other => throw new UsageException($"--mode must be replace or merge, not '{other}'.")
        };

        var applied = await PackageEditing.EditAsync(zip, host, key, stderr, (lib, _, session) => Task.FromResult(lib.ApplyConfig(name, session, mode, ParseSections(parsed))));

        await stdout.WriteLineAsync($"applied configuration '{name}' to {zip} ({applied.Mode})");
        foreach (var conflict in applied.Conflicts)
        {
            await stdout.WriteLineAsync($"kept the package's {conflict.Kind} '{conflict.Name}' (the library has one with that name)");
        }

        foreach (var reenter in applied.Reenter)
        {
            await stderr.WriteLineAsync($"warning: enter again (it does not decrypt here): {reenter}");
        }

        foreach (var warning in applied.Warnings)
        {
            await stderr.WriteLineAsync($"warning: {warning}");
        }

        return ExitCodes.Success;
    }
}
