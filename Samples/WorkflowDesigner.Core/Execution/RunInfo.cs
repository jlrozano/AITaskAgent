using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Documents;

namespace WorkflowDesigner.Core.Execution;

/// <summary>Which copy of a package a run executes (<c>source</c> of <c>POST /runs</c>).</summary>
public enum PackageSource
{
    /// <summary>The working copy of the open edit session: what the editor shows, unsaved edits included (the default).</summary>
    [JsonStringEnumMemberName("working")]
    Working,

    /// <summary>The saved zip, extracted to <c>&lt;data&gt;/work/run-&lt;runId&gt;/</c> for the run and deleted when it ends.</summary>
    [JsonStringEnumMemberName("saved")]
    Saved
}

/// <summary>
/// What to run: a package (by id, by zip file, or by folder) and its input. Exactly one of <see cref="PackageId"/>,
/// <see cref="PackageFile"/> and <see cref="PackageDirectory"/> is given.
/// </summary>
public sealed record RunRequest
{
    /// <summary>Id of a package of the workspace; <see cref="Source"/> says which copy of it runs.</summary>
    [JsonPropertyName("package")]
    public string? PackageId { get; init; }

    /// <summary>Working copy or saved zip (only for <see cref="PackageId"/>; the default is the working copy).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<PackageSource>))]
    [JsonPropertyName("source")]
    public PackageSource Source { get; init; } = PackageSource.Working;

    /// <summary>A zip anywhere on disk (the CLI's <c>run x.zip</c>): validated (RN-01..05) and extracted for the run.</summary>
    [JsonIgnore]
    public string? PackageFile { get; init; }

    /// <summary>A folder with the structure of a package (<c>--source-dir</c>): used as it is, never deleted.</summary>
    [JsonIgnore]
    public string? PackageDirectory { get; init; }

    /// <summary>A document to run instead of the package's <c>workflow.yaml</c> (unsaved edits); schemas, prompts and configuration still come from the package.</summary>
    [JsonPropertyName("document")]
    public WorkflowDocument? Document { get; init; }

    /// <summary>Input of the first step (checked against its <c>inputSchema</c> when it declares one).</summary>
    [JsonPropertyName("input")]
    public JsonNode? Input { get; init; }

    /// <summary>
    /// True when whoever starts the run has confirmed that the package may execute external commands (<c>ExecStep</c>): the web host
    /// sets it after its trust check, the CLI always (the person at the keyboard decides). Never read from JSON, and false by default:
    /// the designer's <c>IExecStepPolicy</c> denies every <c>ExecStep</c> of a run that does not have it.
    /// </summary>
    [JsonIgnore]
    public bool ExecTrusted { get; init; }

    /// <summary>Initial context: metadata and the conversation to continue (architecture §10.3).</summary>
    [JsonPropertyName("context")]
    public RunContextRequest? Context { get; init; }
}

/// <summary>State of a run (<c>GET /runs/{id}</c>).</summary>
public sealed record RunInfo
{
    [JsonPropertyName("runId")]
    public required string RunId { get; init; }

    /// <summary>Name of the package that ran (its visible name when the run started).</summary>
    [JsonPropertyName("workflow")]
    public string? Workflow { get; init; }

    /// <summary>Id of the package that ran.</summary>
    [JsonPropertyName("packageId")]
    public string? PackageId { get; init; }

    /// <summary>One of <see cref="RunStatuses"/>.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("startedAt")]
    public DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("finishedAt")]
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Value of the last step, as JSON, when the run completed.</summary>
    [JsonPropertyName("result")]
    public JsonNode? Result { get; init; }

    /// <summary>Error message of a failed run.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }

    /// <summary>Kind of the failure of a failed run (<see cref="ErrorTypes"/>): <c>Timeout</c>, <c>WorkflowTimeout</c>, <c>LlmHttp401</c>, <c>Exception:&lt;Type&gt;</c>...</summary>
    [JsonPropertyName("errorType")]
    public string? ErrorType { get; init; }

    /// <summary>What the run waits for, when it is <see cref="RunStatuses.Suspended"/>.</summary>
    [JsonPropertyName("suspension")]
    public SuspensionDto? Suspension { get; init; }

    /// <summary>The suspended run this run resumed.</summary>
    [JsonPropertyName("resumedFrom")]
    public string? ResumedFrom { get; init; }
}

/// <summary>Values of <see cref="RunInfo.Status"/>.</summary>
public static class RunStatuses
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    /// <summary>A step asked for a response; <c>POST /runs/{id}/resume</c> continues it as a new run.</summary>
    public const string Suspended = "suspended";
}

/// <summary>A run was rejected because <see cref="WorkflowDesignerOptions.MaxConcurrentRuns"/> are already running.</summary>
public sealed class RunLimitExceededException(int limit)
    : InvalidOperationException($"{limit} run(s) are already in progress; wait for one to finish or cancel it.")
{
    /// <summary>The configured limit.</summary>
    public int Limit { get; } = limit;
}
