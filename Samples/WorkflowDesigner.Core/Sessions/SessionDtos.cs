using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Execution;

namespace WorkflowDesigner.Core.Sessions;

/// <summary>A session in a list (<c>GET /sessions</c>, architecture §11).</summary>
public record SessionSummaryDto
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary>Visible name of the session's package (its name when the session was created if the package no longer exists).</summary>
    [JsonPropertyName("workflow")]
    public required string Workflow { get; init; }

    /// <summary>Id of the package the session belongs to; null for a session of the old flat workspace that was not migrated.</summary>
    [JsonPropertyName("packageId")]
    public string? PackageId { get; init; }

    /// <summary>True when the package no longer exists (deleted, or never migrated): the history can be read but no turn can start.</summary>
    [JsonPropertyName("orphaned")]
    public bool? Orphaned { get; init; }

    /// <summary>Given at creation, or the start of the first input (60 characters).</summary>
    [JsonPropertyName("title")]
    public required string Title { get; init; }

    /// <summary>Number of turns.</summary>
    [JsonPropertyName("turns")]
    public int Turns { get; init; }

    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>A whole session (<c>GET /sessions/{id}</c>): its memory and its turns.</summary>
public sealed record SessionDto : SessionSummaryDto
{
    /// <summary>The conversation of <c>Storage.Conversation</c> every turn continues (<c>sess-&lt;id&gt;</c>).</summary>
    [JsonPropertyName("conversationId")]
    public required string ConversationId { get; init; }

    /// <summary>The <c>context.set</c> keys carried from one turn to the next (<see cref="SessionMemory"/>).</summary>
    [JsonPropertyName("memory")]
    public JsonObject Memory { get; init; } = [];

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("items")]
    public List<TurnDto> Items { get; init; } = [];
}

/// <summary>One turn of a session: one message of the user, one run (plus the runs that resumed it).</summary>
public sealed record TurnDto
{
    /// <summary>1-based number.</summary>
    [JsonPropertyName("n")]
    public int N { get; init; }

    /// <summary>The run of the last attempt (a resume replaces it; <see cref="ResumedFrom"/> keeps the previous one).</summary>
    [JsonPropertyName("runId")]
    public required string RunId { get; init; }

    /// <summary><c>running</c>, <c>completed</c>, <c>failed</c>, <c>cancelled</c> or <c>suspended</c>.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    /// <summary>The input (cut to <see cref="WorkflowDesignerOptions.MaxTurnValueChars"/>, see <see cref="InputTruncated"/>).</summary>
    [JsonPropertyName("input")]
    public JsonNode? Input { get; init; }

    /// <summary>True when <see cref="Input"/> is the start of a longer value, as text.</summary>
    [JsonPropertyName("inputTruncated")]
    public bool? InputTruncated { get; init; }

    /// <summary>The final answer (the run's result) of a completed turn, cut like <see cref="Input"/>.</summary>
    [JsonPropertyName("output")]
    public JsonNode? Output { get; init; }

    [JsonPropertyName("outputTruncated")]
    public bool? OutputTruncated { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    /// <summary>Kind of the failure (<see cref="Execution.ErrorTypes"/>) of a failed turn; absent otherwise.</summary>
    [JsonPropertyName("errorType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorType { get; init; }

    [JsonPropertyName("startedAt")]
    public DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("finishedAt")]
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Execution time of all its runs (the time spent waiting while suspended does not count).</summary>
    [JsonPropertyName("durationMs")]
    public long? DurationMs { get; init; }

    /// <summary>Sum of the <c>llm.response</c> events of all its runs.</summary>
    [JsonPropertyName("promptTokens")]
    public long? PromptTokens { get; init; }

    [JsonPropertyName("completionTokens")]
    public long? CompletionTokens { get; init; }

    [JsonPropertyName("costUsd")]
    public decimal? CostUsd { get; init; }

    /// <summary>What the turn waits for, while <c>suspended</c>.</summary>
    [JsonPropertyName("suspension")]
    public SuspensionDto? Suspension { get; init; }

    /// <summary>The suspended run the current <see cref="RunId"/> resumed.</summary>
    [JsonPropertyName("resumedFrom")]
    public string? ResumedFrom { get; init; }

    /// <summary>Memory keys that were not carried (not JSON, over the limit); key names only.</summary>
    [JsonPropertyName("warnings")]
    public List<string>? Warnings { get; init; }
}

/// <summary>Response of <c>POST /sessions/{id}/turns</c>.</summary>
public sealed record TurnStartedDto(
    [property: JsonPropertyName("n")] int N,
    [property: JsonPropertyName("runId")] string RunId);

/// <summary>
/// The session cannot do that now (409): a turn is running or suspended without an answer, or the session has a turn in
/// progress and cannot be deleted.
/// </summary>
public sealed class SessionConflictException(string message) : InvalidOperationException(message);
