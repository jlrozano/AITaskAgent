using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesignerWeb.Api;

/// <summary><c>GET /workflows/{name}</c>.</summary>
public sealed record WorkflowFileResponse(WorkflowDocument Document, WorkflowLayout Layout, string Yaml);

/// <summary>Body of <c>PUT /workflows/{name}</c>; a missing layout keeps the stored one.</summary>
public sealed record SaveWorkflowRequest(WorkflowDocument? Document, WorkflowLayout? Layout);

/// <summary>Response with a YAML text.</summary>
public sealed record YamlResponse(string Yaml);

/// <summary>Body of the document-only endpoints (<c>to-yaml</c>, <c>validate</c>).</summary>
public sealed record DocumentRequest(WorkflowDocument? Document);

/// <summary>Body of <c>from-yaml</c>.</summary>
public sealed record FromYamlRequest(string? Yaml);

/// <summary>Response of <c>from-yaml</c>.</summary>
public sealed record DocumentResponse(WorkflowDocument Document);

/// <summary>Body and response of a prompt.</summary>
public sealed record PromptBody(string? Text);

/// <summary>Body of <c>GET/PUT /api/packages/{id}/csharp/shared</c>: the text of <c>csharp/shared.cs</c> (null on a GET when the package has none; an empty text on a PUT deletes it).</summary>
public sealed record SharedCSharpBody(string? Text);

/// <summary>Response of <c>POST /runs</c>.</summary>
public sealed record RunStartedResponse(string RunId);

/// <summary>Response of <c>POST /runs/{id}/cancel</c>.</summary>
public sealed record RunCancelResponse(string RunId, string Status);

/// <summary>Body of <c>POST /runs/{id}/resume</c>: the answer to the step that suspended (any JSON; a text is text).</summary>
public sealed record ResumeRequest(JsonNode? Response);

// ── Packages (architecture §12, specification §9.2) ────────────────────────────

/// <summary>Body of <c>POST /packages</c>. <c>fromConfig</c> is the name of a library configuration to copy.</summary>
public sealed record CreatePackageRequest(string? Name, string? FromConfig, string? Description);

/// <summary>Body of <c>POST /packages/{id}/open</c> (optional): what to do with an orphan working copy, <c>ask</c> (default), <c>recover</c> or <c>discard</c>.</summary>
public sealed record OpenPackageRequest(string? Recovery);

/// <summary>Body of <c>POST /packages/{id}/save</c> (optional).</summary>
public sealed record SavePackageRequest(bool? Force);

/// <summary>Body of <c>POST /packages/{id}/save-as</c> and <c>/rename</c>.</summary>
public sealed record PackageNameRequest(string? Name);

/// <summary>Body of <c>POST /packages/{id}/close</c> (optional).</summary>
public sealed record ClosePackageRequest(bool? Discard);

/// <summary>
/// Body of <c>POST /packages/{id}/trust</c> (optional): the <c>hash</c> the user was shown (a stale one is a 409) and, when the
/// dialog was opened by a run of the workflow on screen, that <c>document</c>: the commands confirmed are the ones it has, not
/// the working copy's (which lacks the unsaved edits).
/// </summary>
public sealed record TrustRequest(string? Hash, WorkflowDocument? Document = null);

/// <summary>
/// Edit session of an open package. <c>recoverable</c> (and no <c>editId</c>) means nothing was opened: an earlier session
/// left unsaved changes and the client must ask again with <c>recovery</c> = <c>recover</c> or <c>discard</c>.
/// </summary>
public sealed record PackageOpenResponse(
    string? EditId, bool ReadOnly, string? LockedBy, bool? Recovered, bool? Recoverable, bool? Dirty, WorkflowDesignerWeb.Hosting.TrustDto? Trust);

/// <summary>Response of <c>GET /packages/{id}</c>: the summary, the edit session when this backend has it open, and the trust.</summary>
public sealed record PackageDetailResponse(
    WorkflowDesigner.Core.Packages.PackageSummary Package, PackageOpenResponse? Session, WorkflowDesignerWeb.Hosting.TrustDto Trust);

/// <summary>
/// Response of <c>POST /packages/{id}/save</c>: <c>changed</c> is false when nothing had changed and the zip was left alone;
/// <c>warnings</c> says what could not be resealed to <c>enc:v2</c> (no password unlocked, a value that does not decrypt).
/// </summary>
public sealed record SavePackageResponse(bool Changed, WorkflowDesigner.Core.Packages.PackageSummary Package, IReadOnlyList<string> Warnings);

/// <summary>Body of <c>POST /workspace/migrate</c>; a missing <c>dryRun</c> counts as true (nothing is moved unless asked).</summary>
public sealed record MigrateRequest(bool? DryRun);

/// <summary>Body of <c>POST /secrets/unlock</c>. The password lives only in the memory of the process; it is never echoed or logged.</summary>
public sealed record UnlockRequest(string? Password);

/// <summary>Response of <c>PUT /packages/{id}/config</c> (and of a library configuration) when the save has something to say; without warnings the answer is 204.</summary>
/// <c>SavedToPackage</c> is true for a package configuration: its <c>config.json</c> entry was also written into the zip.
public sealed record WarningsResponse(IReadOnlyList<string> Warnings, bool Changed, bool? SavedToPackage = null);

/// <summary>Body of <c>GET /packages/{id}/export?secrets=strip&amp;format=json</c>: the zip in base64 and what the recipient has to supply.</summary>
public sealed record ExportJsonResponse(string FileName, string ContentBase64, IReadOnlyList<string> RequiredVariables, IReadOnlyList<string> Blanked);

// ── Library (specification §9.2, core-api §10.2-§10.3) ────────────────────────────

/// <summary>Body of <c>POST /library/configs</c>: save a package's configuration (<c>secrets</c> keep|strip, <c>style</c> variables|empty).</summary>
public sealed record CreateConfigRequest(string? Name, string? FromPackage, string? Secrets, string? Style, string? Description, bool? Overwrite);

/// <summary>Body of <c>POST /library/configs/{n}/apply</c>: <c>mode</c> replace (default) or merge; <c>sections</c> = only those of ConfigSections (absent = everything).</summary>
public sealed record ApplyConfigRequest(string? Package, string? Mode, List<string>? Sections = null);

/// <summary>Body of <c>POST /library/configs/from-package</c>: <c>fromPackage</c> = id of another saved package, <c>package</c> = the open one, <c>mode</c> merge (default) or replace, <c>sections</c> as in apply.</summary>
public sealed record ApplyConfigFromPackageRequest(string? Package, string? FromPackage, string? Mode, List<string>? Sections = null);

/// <summary>Body of the library renames.</summary>
public sealed record RenameRequest(string? Name);

/// <summary>Body of <c>POST /library/templates</c>: save a selection of the open package as a template.</summary>
public sealed record SaveTemplateRequest(
    string? Name,
    string? Description,
    string? FromPackage,
    IReadOnlyList<string>? StepIds,
    IReadOnlyList<WorkflowDesigner.Core.Library.TemplateParameterChoice>? Parameters,
    WorkflowDesigner.Core.Documents.WorkflowDocument? Document,
    bool? Overwrite);

/// <summary>Body of <c>POST /library/templates/suggest</c>: the dialog «Guardar como plantilla» asks for the candidates of a selection.</summary>
public sealed record SuggestTemplateRequest(
    string? Package, IReadOnlyList<string>? StepIds, WorkflowDesigner.Core.Documents.WorkflowDocument? Document);

/// <summary>Body of <c>POST /library/templates/{n}/instantiate</c>.</summary>
public sealed record InstantiateTemplateRequest(
    string? Package, JsonObject? Params, string? Prefix, IReadOnlyList<string>? ExistingIds, double? X, double? Y);

/// <summary>Body of <c>PUT /api/packages/{id}/nuget</c> (architecture §16.5): the NuGet packages the package declares.</summary>
/// <summary>Body of <c>PUT /api/packages/{id}/scripts/{name}</c>: the text of the library (empty deletes it).</summary>
public sealed record ScriptTextBody(string? Text);

/// <summary>Body of <c>PUT /api/packages/{id}/script-host</c>: the host functions the package asks for.</summary>
public sealed record ScriptHostBody(List<string>? HostFunctions);

public sealed record NugetRequirementsBody(List<AITaskAgent.NugetLoader.NugetRequirement>? Requires);

/// <summary>Body of <c>POST /api/packages/{id}/nuget/restore</c>; <c>force</c> resolves the versions again even when the lock matches.</summary>
public sealed record NugetRestoreBody(bool? Force);

/// <summary>A message of a restore (<c>level</c>: <c>info</c> or <c>warning</c>).</summary>
public sealed record NugetNoteDto(string Level, string Message);

/// <summary>The lock as the API shows it; <c>stale</c> when it was made for other declarations.</summary>
public sealed record NugetLockDto(
    IReadOnlyList<AITaskAgent.NugetLoader.NugetLockPackage> Packages,
    IReadOnlyList<AITaskAgent.NugetLoader.NugetProvidedPackage> Provided,
    bool Stale);

/// <summary>Response of the NuGet routes of a package: declarations, lock, status (<c>none</c>, <c>notRestored</c>, <c>stale</c>, <c>ready</c>), sources and, after a restore, its notes.</summary>
public sealed record NugetStateDto(
    IReadOnlyList<AITaskAgent.NugetLoader.NugetRequirement> Requires,
    NugetLockDto? Lock,
    string Status,
    IReadOnlyList<string> Sources,
    IReadOnlyList<NugetNoteDto>? Notes = null,
    bool? Resolved = null)
{
    /// <summary>The state of a package in the API's terms.</summary>
    public static NugetStateDto Of(
        WorkflowDesigner.Core.Nuget.PackageNugetState state, IReadOnlyList<string> sources,
        IReadOnlyList<AITaskAgent.NugetLoader.NugetNote>? notes = null, bool? resolved = null) => new(
        state.Requires,
        state.Lock == null ? null : new NugetLockDto(state.Lock.Packages, state.Lock.Provided, state.Status == WorkflowDesigner.Core.Nuget.NugetStatus.Stale),
        state.Status switch
        {
            WorkflowDesigner.Core.Nuget.NugetStatus.None => "none",
            WorkflowDesigner.Core.Nuget.NugetStatus.NotRestored => "notRestored",
            WorkflowDesigner.Core.Nuget.NugetStatus.Stale => "stale",
            _ => "ready"
        },
        sources,
        notes?.Select(n => new NugetNoteDto(n.Level == AITaskAgent.NugetLoader.NugetNoteLevel.Warning ? "warning" : "info", n.Message)).ToList(),
        resolved);
}
