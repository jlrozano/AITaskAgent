using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Library;

/// <summary>The two kinds of library item (<c>library/configs</c> and <c>library/templates</c>).</summary>
public enum LibraryKind
{
    /// <summary>A configuration (<c>manifest.kind = config</c>): a <c>config.json</c>.</summary>
    Config,

    /// <summary>A step template (<c>manifest.kind = template</c>).</summary>
    Template
}

/// <summary>Conversions of <see cref="LibraryKind"/> to the route segment and the manifest kind.</summary>
public static class LibraryKinds
{
    /// <summary>The folder / route segment: <c>configs</c> or <c>templates</c>.</summary>
    public static string Segment(this LibraryKind kind) => kind == LibraryKind.Config ? "configs" : "templates";

    /// <summary>The <c>manifest.kind</c>: <c>config</c> or <c>template</c>.</summary>
    public static string ManifestKind(this LibraryKind kind) => kind == LibraryKind.Config ? PackageFormat.KindConfig : PackageFormat.KindTemplate;

    /// <summary>Parses <c>configs</c> / <c>templates</c> (also the singular forms); false for anything else.</summary>
    public static bool TryParse(string? segment, out LibraryKind kind)
    {
        switch (segment?.ToLowerInvariant())
        {
            case "configs" or "config":
                kind = LibraryKind.Config;
                return true;
            case "templates" or "template":
                kind = LibraryKind.Template;
                return true;
            default:
                kind = default;
                return false;
        }
    }
}

/// <summary>A library item in a listing (<c>GET /library/configs</c>, <c>GET /library/templates</c>).</summary>
public sealed record LibraryItemSummary
{
    /// <summary><c>config</c> or <c>template</c>.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary>The name: the file name without <c>.zip</c>.</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>The file name (<c>name.zip</c>), never a path.</summary>
    [JsonPropertyName("file")]
    public required string File { get; init; }

    /// <summary><c>manifest.id</c>; null for a zip that is not valid (see <see cref="Problems"/>).</summary>
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    /// <summary>The manifest's description.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>When the manifest says the content last changed.</summary>
    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>True when <c>config.json</c> holds an encrypted secret (<c>enc:</c>); configurations only.</summary>
    [JsonPropertyName("hasSecrets")]
    public bool HasSecrets { get; init; }

    /// <summary>Templates: number of steps (nested ones included).</summary>
    [JsonPropertyName("steps")]
    public int? Steps { get; init; }

    /// <summary>Templates: names of the parameters.</summary>
    [JsonPropertyName("parameters")]
    public IReadOnlyList<string>? Parameters { get; init; }

    /// <summary>Templates: what the template needs from a package.</summary>
    [JsonPropertyName("requires")]
    public TemplateRequirements? Requires { get; init; }

    /// <summary>Templates: hash of the content (what <c>manifest.templates[].sha256</c> of a package that inserted it records).</summary>
    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }

    /// <summary><c>invalid: &lt;reason&gt;</c> for a zip that cannot be read.</summary>
    [JsonPropertyName("problems")]
    public IReadOnlyList<string> Problems { get; init; } = [];
}

/// <summary>A template with everything the editor and the insertion form need (<c>GET /library/templates/{n}</c>).</summary>
public sealed record TemplateDetail
{
    /// <summary>The manifest (id, name, description, dates).</summary>
    [JsonPropertyName("manifest")]
    public required PackageManifest Manifest { get; init; }

    /// <summary>The template (name, description, parameters, steps).</summary>
    [JsonPropertyName("template")]
    public required TemplateDocument Template { get; init; }

    /// <summary>Positions of the steps (relative), for the read-only preview; null when the template has none.</summary>
    [JsonPropertyName("layout")]
    public WorkflowLayout? Layout { get; init; }

    /// <summary>The JSON Schema of the parameters (also in <see cref="Template"/>).</summary>
    [JsonPropertyName("parameters")]
    public JsonObject? Parameters { get; init; }

    /// <summary>What it needs from a package.</summary>
    [JsonPropertyName("requires")]
    public required TemplateRequirements Requires { get; init; }

    /// <summary>Names of the schemas it carries.</summary>
    [JsonPropertyName("schemas")]
    public IReadOnlyList<string> Schemas { get; init; } = [];

    /// <summary>Names of the prompts it carries.</summary>
    [JsonPropertyName("prompts")]
    public IReadOnlyList<string> Prompts { get; init; } = [];

    /// <summary>Hash of the content.</summary>
    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }

    /// <summary>Problems that do not stop the template from being read or used (a schema it names and does not carry).</summary>
    [JsonPropertyName("warnings")]
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>The content of a template for replacing it (<c>PUT /library/templates/{n}</c>, the editor in template mode).</summary>
public sealed class TemplateContent
{
    /// <summary>Description (also written to the manifest).</summary>
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>JSON Schema of the parameters; null or empty for none.</summary>
    [JsonPropertyName("parameters")]
    public JsonObject? Parameters { get; set; }

    /// <summary>The steps.</summary>
    [JsonPropertyName("steps")]
    public List<StepNode> Steps { get; set; } = [];

    /// <summary>Positions; null removes the layout.</summary>
    [JsonPropertyName("layout")]
    public WorkflowLayout? Layout { get; set; }

    /// <summary>
    /// Schemas by name (the JSON text); when set, the template carries exactly these. Null means «not sent»: a new template has none and
    /// a replaced one keeps the schemas it already had (<c>GET</c> returns only their names, so an editor cannot send them back).
    /// </summary>
    [JsonPropertyName("schemas")]
    public Dictionary<string, string>? Schemas { get; set; }

    /// <summary>Prompts by name (the text); when set, the template carries exactly these. Null means «not sent», as for <see cref="Schemas"/>.</summary>
    [JsonPropertyName("prompts")]
    public Dictionary<string, string>? Prompts { get; set; }
}

/// <summary>A value of <see cref="InstantiateRequest"/> and what the form sends (<c>POST /library/templates/{n}/instantiate</c>).</summary>
public sealed record InstantiateRequest
{
    /// <summary>Values of the parameters by name.</summary>
    [JsonPropertyName("params")]
    public JsonObject? Params { get; init; }

    /// <summary>Instance prefix: every id becomes <c>prefix_id</c> (then the <c>_n</c> rule).</summary>
    [JsonPropertyName("prefix")]
    public string? Prefix { get; init; }

    /// <summary>Ids already in the document being edited (it may have unsaved steps); those of the saved <c>workflow.yaml</c> are added.</summary>
    [JsonPropertyName("existingIds")]
    public IReadOnlyList<string>? ExistingIds { get; init; }

    /// <summary>Canvas position of the top-left corner of the inserted steps (default 0, 0).</summary>
    [JsonPropertyName("x")]
    public double? X { get; init; }

    /// <summary>See <see cref="X"/>.</summary>
    [JsonPropertyName("y")]
    public double? Y { get; init; }
}

/// <summary>What happened to the schemas and prompts of a template when it was inserted.</summary>
public sealed record InstantiatedResources
{
    /// <summary>Schemas written into the package (new, or under a new name).</summary>
    [JsonPropertyName("schemas")]
    public IReadOnlyList<string> Schemas { get; init; } = [];

    /// <summary>Prompts written into the package.</summary>
    [JsonPropertyName("prompts")]
    public IReadOnlyList<string> Prompts { get; init; } = [];

    /// <summary>Resources the package already had with the same content (<c>schemas/x</c>, <c>prompts/y</c>).</summary>
    [JsonPropertyName("reused")]
    public IReadOnlyList<string> Reused { get; init; } = [];

    /// <summary>Old name to new name for what was copied under another name (<c>schemas/Person</c> to <c>Person_2</c>, <c>prompts/p</c> to <c>p_2</c>).</summary>
    [JsonPropertyName("renamed")]
    public IReadOnlyDictionary<string, string> Renamed { get; init; } = new Dictionary<string, string>();
}

/// <summary>The outcome of inserting a template: the steps for the frontend to put in the document, and what was written to the package.</summary>
public sealed record InstantiateResult
{
    /// <summary>The steps, with their final ids and every <c>${{ }}</c> resolved (plain steps, nothing refers to the template).</summary>
    [JsonPropertyName("steps")]
    public required IReadOnlyList<StepNode> Steps { get; init; }

    /// <summary>Every inserted id (nested ones included), in order.</summary>
    [JsonPropertyName("stepIds")]
    public required IReadOnlyList<string> StepIds { get; init; }

    /// <summary>Positions of the inserted steps (by their new ids), moved to the requested corner; empty when the template has no layout.</summary>
    [JsonPropertyName("layout")]
    public required WorkflowLayout Layout { get; init; }

    /// <summary>Schemas and prompts written to the working copy.</summary>
    [JsonPropertyName("resources")]
    public required InstantiatedResources Resources { get; init; }

    /// <summary>A profile or tool the package lacks, an unknown step type, an optional parameter inserted empty...: the insertion went ahead.</summary>
    [JsonPropertyName("warnings")]
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>An entry of <c>manifest.templates</c> compared with the library (<see cref="LibraryStore.TemplateOrigins"/>).</summary>
public sealed record TemplateOrigin
{
    /// <summary>The template's name when it was inserted.</summary>
    [JsonPropertyName("template")]
    public required string Template { get; init; }

    /// <summary>The template's <c>manifest.id</c>.</summary>
    [JsonPropertyName("templateId")]
    public string? TemplateId { get; init; }

    /// <summary>The recorded hash.</summary>
    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }

    /// <summary>When it was inserted.</summary>
    [JsonPropertyName("insertedAt")]
    public DateTimeOffset? InsertedAt { get; init; }

    /// <summary>The ids it inserted.</summary>
    [JsonPropertyName("stepIds")]
    public IReadOnlyList<string> StepIds { get; init; } = [];

    /// <summary><c>unchanged</c>, <c>changed</c> (the template differs from what was inserted) or <c>missing</c> (no such template in the library any more).</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }
}

/// <summary>A candidate to turn into a template parameter when saving a selection (specification §7.6).</summary>
public sealed record ParameterCandidate
{
    /// <summary>Stable key: <c>profileName:&lt;stepId&gt;</c>, <c>prompt:&lt;stepId&gt;:&lt;property&gt;</c>, <c>maxIterations:&lt;stepId&gt;</c> or <c>contextKey:&lt;key&gt;</c>.</summary>
    [JsonPropertyName("key")]
    public required string Key { get; init; }

    /// <summary><c>profile</c>, <c>prompt</c>, <c>maxIterations</c> or <c>contextKey</c>.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary>The step (null for a context key, which may be in several).</summary>
    [JsonPropertyName("stepId")]
    public string? StepId { get; init; }

    /// <summary>The property of the step.</summary>
    [JsonPropertyName("property")]
    public string? Property { get; init; }

    /// <summary>The current value (it becomes the parameter's default).</summary>
    [JsonPropertyName("value")]
    public required JsonNode Value { get; init; }

    /// <summary>A parameter name to propose.</summary>
    [JsonPropertyName("suggestedName")]
    public required string SuggestedName { get; init; }

    /// <summary>Whether the dialog proposes it ticked: only profiles are.</summary>
    [JsonPropertyName("selected")]
    public bool Selected { get; init; }
}

/// <summary>What the dialog «Guardar como plantilla» needs to open: the resolved selection and the parameter candidates.</summary>
public sealed record TemplateSelectionInfo
{
    /// <summary>Ids of the steps that would be saved (the selection, nested ones excluded), in document order.</summary>
    [JsonPropertyName("stepIds")]
    public required IReadOnlyList<string> StepIds { get; init; }

    /// <summary>Candidates to turn into parameters.</summary>
    [JsonPropertyName("candidates")]
    public required IReadOnlyList<ParameterCandidate> Candidates { get; init; }

    /// <summary>Schemas and prompts the template would carry.</summary>
    [JsonPropertyName("schemas")]
    public IReadOnlyList<string> Schemas { get; init; } = [];

    /// <summary>Prompts the template would carry.</summary>
    [JsonPropertyName("prompts")]
    public IReadOnlyList<string> Prompts { get; init; } = [];

    /// <summary>Things the saved template will lack or change (a schema the package does not have, a <c>dependsOn</c> that is dropped).</summary>
    [JsonPropertyName("warnings")]
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>A candidate the user chose to turn into a parameter, and its name.</summary>
public sealed record TemplateParameterChoice
{
    /// <summary>The <see cref="ParameterCandidate.Key"/>.</summary>
    [JsonPropertyName("key")]
    public required string Key { get; init; }

    /// <summary>The parameter's name (letters, digits and <c>_</c>; not <c>id</c>, <c>type</c> nor <c>steps</c>).</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>Its description in the form.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }
}

/// <summary>Request of «Guardar como plantilla» (<c>POST /library/templates</c>).</summary>
public sealed record CreateTemplateRequest
{
    /// <summary>The template's name (a library file name).</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>Its description.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>The selection: one step (its subtree comes with it) or several consecutive siblings of one list.</summary>
    [JsonPropertyName("stepIds")]
    public required IReadOnlyList<string> StepIds { get; init; }

    /// <summary>The candidates that become parameters.</summary>
    [JsonPropertyName("parameters")]
    public IReadOnlyList<TemplateParameterChoice> Parameters { get; init; } = [];

    /// <summary>The document being edited (it may have unsaved changes); by default the working copy's <c>workflow.yaml</c>.</summary>
    [JsonPropertyName("document")]
    public WorkflowDocument? Document { get; init; }

    /// <summary>Replace a template that already has this name.</summary>
    [JsonPropertyName("overwrite")]
    public bool Overwrite { get; init; }
}

/// <summary>How a library configuration is applied to a package.</summary>
public enum ApplyMode
{
    /// <summary>The package's <c>config.json</c> becomes the library's.</summary>
    Replace,

    /// <summary>Providers, profiles, fallbacks and MCP servers the package lacks are added; conflicts keep the package's.</summary>
    Merge
}

/// <summary>An item of the library configuration that the package already had, and was kept (merge).</summary>
/// <param name="Kind"><c>provider</c>, <c>profile</c> or <c>mcp</c>.</param>
/// <param name="Name">The name both have.</param>
public sealed record ConfigConflict(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("name")] string Name);

/// <summary>The outcome of applying a library configuration to a package (<c>POST /library/configs/{n}/apply</c>).</summary>
public sealed record ConfigApplyResult
{
    /// <summary>The mode that was applied.</summary>
    [JsonPropertyName("mode")]
    public required string Mode { get; init; }

    /// <summary>Merge: what both had (the package's was kept).</summary>
    [JsonPropertyName("conflicts")]
    public IReadOnlyList<ConfigConflict> Conflicts { get; init; } = [];

    /// <summary>Secrets that were copied but do not decrypt with the current password or user (to type again): <c>Proveedor 'X'</c>...</summary>
    [JsonPropertyName("reenter")]
    public IReadOnlyList<string> Reenter { get; init; } = [];

    /// <summary>What the Core could not check (secrets while locked) or problems of the resulting configuration (it is written anyway: fix them in the editor).</summary>
    [JsonPropertyName("warnings")]
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The sections that were applied (<see cref="ConfigSections"/>); <c>null</c> = the whole configuration.</summary>
    [JsonPropertyName("sections")]
    public IReadOnlyList<string>? Sections { get; init; }
}

/// <summary>There is no library item with that name (404, <c>library_item_not_found</c>).</summary>
public sealed class LibraryItemNotFoundException(LibraryKind kind, string name)
    : FileNotFoundException($"No hay {(kind == LibraryKind.Config ? "ninguna configuración" : "ninguna plantilla")} llamada '{name}' en la biblioteca.")
{
    /// <summary>Config or template.</summary>
    public LibraryKind Kind { get; } = kind;

    /// <summary>The name.</summary>
    public string Name { get; } = name;
}

/// <summary>A library item with that name already exists (409, <c>library_name_conflict</c>).</summary>
public sealed class LibraryNameConflictException(LibraryKind kind, string name)
    : InvalidOperationException($"Ya hay {(kind == LibraryKind.Config ? "una configuración" : "una plantilla")} llamada '{name}' en la biblioteca.")
{
    /// <summary>Config or template.</summary>
    public LibraryKind Kind { get; } = kind;

    /// <summary>The name in use.</summary>
    public string Name { get; } = name;
}
