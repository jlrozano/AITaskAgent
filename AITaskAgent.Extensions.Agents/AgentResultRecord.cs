using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AITaskAgent.Agents;

/// <summary>
/// What an <see cref="IAgentResultStore"/> keeps of one process of a conversation: enough for the principal of a later
/// flow of the same conversation to read what it did (<see cref="AgentToolNames.ReadResults"/>), never its traces nor
/// its conversation.
/// </summary>
/// <param name="FlowId">The flow that ran it (the run's <c>CorrelationId</c>).</param>
/// <param name="ProcessId">Its id, unique in the conversation (<c>p-N</c>).</param>
/// <param name="AgentName">The agent it ran.</param>
/// <param name="Task">The task it was launched with.</param>
/// <param name="State">Its state when it was saved.</param>
/// <param name="StartedAt">When it was launched.</param>
/// <param name="EndedAt">When it ended; null while it has not.</param>
public sealed partial record AgentResultRecord(
    string FlowId,
    string ProcessId,
    string AgentName,
    string Task,
    AgentProcessState State,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt)
{
    /// <summary>Format version of <see cref="ToJson"/>.</summary>
    public const int FormatVersion = 1;

    /// <summary>What the principal sent it after its task (<see cref="AgentToolNames.SendMessage"/>), in order.</summary>
    public IReadOnlyList<string> MessagesSent { get; init; } = [];

    /// <summary>Its last result: the final text of its last completed activation; null when it never completed one.</summary>
    public string? Result { get; init; }

    /// <summary>Why it failed or was cancelled; null otherwise.</summary>
    public string? Error { get; init; }

    /// <summary>The command of the user that launched it (<c>create-agent</c>); null when the principal launched it.</summary>
    public string? CommandName { get; init; }

    /// <summary>
    /// The processes whose results it was launched with (the <c>inputs</c> of its launch tool), in order; empty when none.
    /// A record written before this field existed reads as empty.
    /// </summary>
    public IReadOnlyList<string> Inputs { get; init; } = [];

    /// <summary>When this record was written.</summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Whether the process had ended (completed, failed or cancelled) when it was saved.</summary>
    public bool IsFinal => State is AgentProcessState.Completed or AgentProcessState.Failed or AgentProcessState.Cancelled;

    /// <summary>The number of a process id of the form <c>p-N</c>; null for any other id.</summary>
    public static int? NumberOf(string? processId) =>
        processId != null && ProcessNumber().Match(processId) is { Success: true } m
            && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
            ? number
            : null;

    /// <summary>The record as plain JSON (what <see cref="FileAgentResultStore"/> writes).</summary>
    public JObject ToJson() => new()
    {
        ["version"] = FormatVersion,
        ["flowId"] = FlowId,
        ["processId"] = ProcessId,
        ["agent"] = AgentName,
        ["task"] = Task,
        ["state"] = State.ToString(),
        ["startedAt"] = Iso(StartedAt),
        ["endedAt"] = EndedAt is { } ended ? Iso(ended) : null,
        ["messagesSent"] = new JArray(MessagesSent.Select(m => (JToken)m)),
        ["result"] = Result,
        ["error"] = Error,
        ["commandName"] = CommandName,
        ["inputs"] = new JArray(Inputs.Select(i => (JToken)i)),
        ["updatedAt"] = Iso(UpdatedAt)
    };

    /// <summary>
    /// Reads what <see cref="ToJson"/> wrote. False, with the reason, when the version is not one this code reads or a
    /// required field is missing or of another type: the caller skips it with a warning. Never throws for the content
    /// of <paramref name="json"/>.
    /// </summary>
    public static bool TryFromJson(JObject json, out AgentResultRecord? record, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(json);
        record = null;
        if (json["version"] is { } version && (version.Type != JTokenType.Integer || (long)version is < 1 or > FormatVersion))
        {
            problem = $"format version '{version}' is not one this version reads (1 to {FormatVersion})";
            return false;
        }

        string? flowId = Text(json, "flowId");
        string? processId = Text(json, "processId");
        string? agent = Text(json, "agent");
        if (string.IsNullOrWhiteSpace(flowId) || string.IsNullOrWhiteSpace(processId) || string.IsNullOrWhiteSpace(agent))
        {
            problem = "flowId, processId and agent are required, as text";
            return false;
        }

        if (!Enum.TryParse(Text(json, "state"), out AgentProcessState state) || Moment(json["startedAt"]) is not { } startedAt)
        {
            problem = "state and startedAt are required";
            return false;
        }

        if (json["messagesSent"] is { Type: not JTokenType.Null } sent && (sent is not JArray array || array.Any(t => t.Type != JTokenType.String)))
        {
            problem = "messagesSent must be a list of texts";
            return false;
        }

        record = new AgentResultRecord(flowId, processId, agent, Text(json, "task") ?? string.Empty, state, startedAt, Moment(json["endedAt"]))
        {
            MessagesSent = json["messagesSent"] is JArray messages ? [.. messages.Select(t => (string)t!)] : [],
            Result = Text(json, "result"),
            Error = Text(json, "error"),
            CommandName = Text(json, "commandName"),
            Inputs = json["inputs"] is JArray inputs ? [.. inputs.Where(t => t.Type == JTokenType.String).Select(t => (string)t!)] : [],
            UpdatedAt = Moment(json["updatedAt"]) ?? startedAt
        };
        problem = null;
        return true;

        static string? Text(JObject json, string field) => json[field] is JValue { Type: JTokenType.String } value ? (string?)value : null;

        static DateTimeOffset? Moment(JToken? token) => token switch
        {
            JValue { Value: DateTimeOffset moment } => moment,
            JValue { Value: DateTime date } => new DateTimeOffset(date.ToUniversalTime(), TimeSpan.Zero),
            JValue { Value: string text } when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset read) => read,
            _ => null
        };
    }

    private static string Iso(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^p-(\d{1,9})$", RegexOptions.CultureInvariant)]
    private static partial Regex ProcessNumber();
}
