using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Execution;

/// <summary>Initial context of a run (<c>POST /runs</c> <c>context</c>, architecture §10.3).</summary>
public sealed record RunContextRequest
{
    /// <summary>Initial <c>Metadata</c> of the context (<c>{{context.key}}</c> in templates). Keys starting with <c>__</c> are reserved.</summary>
    [JsonPropertyName("metadata")]
    public JsonObject? Metadata { get; init; }

    /// <summary>
    /// Conversation to continue, loaded from <c>Storage.Conversation</c> by id (a new empty one with that id when it does
    /// not exist) and saved there when the run ends. A workspace name: <c>[A-Za-z0-9._-]+</c>.
    /// </summary>
    [JsonPropertyName("conversationId")]
    public string? ConversationId { get; init; }
}

/// <summary>What a suspended run waits for (<c>run.suspended</c>, <c>RunInfo.suspension</c>).</summary>
public sealed record SuspensionDto
{
    /// <summary>Id of the step that suspended.</summary>
    [JsonPropertyName("stepId")]
    public required string StepId { get; init; }

    /// <summary>Cache path of that step (<c>ask</c>, <c>group/ask</c>, <c>loop/Iter_2/ask</c>).</summary>
    [JsonPropertyName("stepPath")]
    public required string StepPath { get; init; }

    /// <summary>The result's <c>SuspendInfo</c> (the step's <c>marker</c>).</summary>
    [JsonPropertyName("marker")]
    public string? Marker { get; init; }

    /// <summary>The rendered question.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; init; }

    /// <summary>What to review (JSON).</summary>
    [JsonPropertyName("dataToReview")]
    public JsonNode? DataToReview { get; init; }

    /// <summary>Why the previous response was rejected (it did not match the step's <c>outputSchema</c>).</summary>
    [JsonPropertyName("rejectionReason")]
    public string? RejectionReason { get; init; }
}

/// <summary>One suspended run (<c>GET /runs/suspended</c>).</summary>
public sealed record SuspendedRunDto
{
    [JsonPropertyName("runId")]
    public required string RunId { get; init; }

    /// <summary>Name of the package that ran (as it was called when the run suspended).</summary>
    [JsonPropertyName("workflow")]
    public string? Workflow { get; init; }

    /// <summary>Id of the package that ran; null for a record of the old flat workspace that was not migrated.</summary>
    [JsonPropertyName("packageId")]
    public string? PackageId { get; init; }

    /// <summary>Visible name of the package now (its name when it suspended if the package no longer exists).</summary>
    [JsonPropertyName("packageName")]
    public string? PackageName { get; init; }

    /// <summary>True when the package no longer exists (the run resumes from its snapshot).</summary>
    [JsonPropertyName("packageMissing")]
    public bool? PackageMissing { get; init; }

    [JsonPropertyName("stepId")]
    public required string StepId { get; init; }

    [JsonPropertyName("stepPath")]
    public required string StepPath { get; init; }

    [JsonPropertyName("marker")]
    public string? Marker { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("dataToReview")]
    public JsonNode? DataToReview { get; init; }

    [JsonPropertyName("rejectionReason")]
    public string? RejectionReason { get; init; }

    [JsonPropertyName("suspendedAt")]
    public DateTimeOffset SuspendedAt { get; init; }

    /// <summary>The run this one resumed, when it is itself a resumed run.</summary>
    [JsonPropertyName("resumedFrom")]
    public string? ResumedFrom { get; init; }

    /// <summary>False when its context is gone (memory storage and the process restarted): resuming it is a 409.</summary>
    [JsonPropertyName("resumable")]
    public bool Resumable { get; init; }
}

/// <summary>The suspended run cannot be resumed now (409): its context is gone, or it is already being resumed.</summary>
public sealed class SuspendedRunConflictException(string message) : InvalidOperationException(message);

/// <summary>
/// The record of a suspended run in <c>&lt;data&gt;/runs/suspended/&lt;runId&gt;.json</c>: what it waits for and what a
/// resume needs (the YAML that ran, the context's id and where it was stored), and, next to it, the snapshot of the
/// package that ran (<c>&lt;runId&gt;.package.zip</c>). Version 1 records (the flat workspace) have no package id.
/// </summary>
internal sealed record SuspendedRunRecord
{
    [JsonPropertyName("version")]
    public int Version { get; init; } = 2;

    /// <summary>Id of the package that ran.</summary>
    [JsonPropertyName("packageId")]
    public string? PackageId { get; init; }

    /// <summary>Name of the package when it suspended.</summary>
    [JsonPropertyName("packageName")]
    public string? PackageName { get; init; }

    [JsonPropertyName("runId")]
    public required string RunId { get; init; }

    [JsonPropertyName("workflow")]
    public string? Workflow { get; init; }

    /// <summary>The YAML that ran: a resume runs this snapshot, never the workflow as it is now.</summary>
    [JsonPropertyName("yaml")]
    public required string Yaml { get; init; }

    [JsonPropertyName("suspension")]
    public required SuspensionDto Suspension { get; init; }

    [JsonPropertyName("startedAt")]
    public DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("suspendedAt")]
    public DateTimeOffset SuspendedAt { get; init; }

    /// <summary><c>CorrelationId</c> of the stored context.</summary>
    [JsonPropertyName("correlationId")]
    public required string CorrelationId { get; init; }

    /// <summary><c>memory</c> or <c>file</c>: where the context was stored.</summary>
    [JsonPropertyName("contextStorage")]
    public required string ContextStorage { get; init; }

    /// <summary>Absolute folder of a file context storage.</summary>
    [JsonPropertyName("contextDirectory")]
    public string? ContextDirectory { get; init; }

    [JsonPropertyName("conversationId")]
    public string? ConversationId { get; init; }

    [JsonPropertyName("resumedFrom")]
    public string? ResumedFrom { get; init; }
}

/// <summary>
/// The records of the suspended runs: one JSON file per run id in <c>runs/suspended</c> of the data folder, written
/// atomically, and their snapshot zips. Run ids are 32 lower-case hex digits (the Core mints them); anything else is
/// never a file name here.
/// </summary>
internal sealed partial class SuspendedRunStore(string dataDirectory)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string Directory { get; } = Path.Combine(Path.GetFullPath(dataDirectory), "runs", "suspended");

    /// <summary>The snapshot zip of the package a run executed.</summary>
    public string SnapshotPath(string runId)
        => IsValidRunId(runId) ? Path.Combine(Directory, runId + ".package.zip") : throw new ArgumentException($"'{runId}' is not a run id.", nameof(runId));

    public static bool IsValidRunId(string? runId) => runId != null && RunIdRegex().IsMatch(runId);

    public void Save(SuspendedRunRecord record)
    {
        WorkspaceStore.WriteAtomic(PathOf(record.RunId), JsonSerializer.Serialize(record, Json));
    }

    /// <summary>The record of <paramref name="runId"/>; null when there is none, the id is not a run id, or the file is unreadable.</summary>
    public SuspendedRunRecord? TryRead(string runId)
    {
        if (!IsValidRunId(runId))
        {
            return null;
        }

        string path = PathOf(runId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            SuspendedRunRecord? record = JsonSerializer.Deserialize<SuspendedRunRecord>(File.ReadAllText(path), Json);
            return record?.RunId == runId ? record : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Every readable record, newest first.</summary>
    public IReadOnlyList<SuspendedRunRecord> List()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return [];
        }

        return [.. System.IO.Directory.EnumerateFiles(Directory, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Where(IsValidRunId)
            .Select(TryRead)
            .OfType<SuspendedRunRecord>()
            .OrderByDescending(r => r.SuspendedAt)];
    }

    public bool Delete(string runId)
    {
        if (!IsValidRunId(runId))
        {
            return false;
        }

        string path = PathOf(runId);
        bool existed = File.Exists(path);
        File.Delete(path);
        File.Delete(SnapshotPath(runId));
        return existed;
    }

    private string PathOf(string runId)
        => IsValidRunId(runId)
            ? Path.Combine(Directory, runId + ".json")
            : throw new ArgumentException($"'{runId}' is not a run id.", nameof(runId));

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex RunIdRegex();
}
