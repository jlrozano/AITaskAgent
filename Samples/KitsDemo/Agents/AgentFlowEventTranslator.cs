using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using AITaskAgent.Agents;
using AITaskAgent.Agents.Events;
using AITaskAgent.Core.Commands;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Tools.Base;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;

namespace KitsDemo.Agents;

/// <summary>
/// Turns the framework events of one flow into the events of the session log: the coordinator's own events
/// (<c>agent.*</c>), the activations of the principal (<c>principal.started</c> / <c>principal.completed</c>), the
/// question the principal asks the user with the coordinator's <c>ask_user</c> (<c>principal.question</c>, and
/// <c>principal.question_timed_out</c> when nobody answers in time) and the LLM and tool traffic of the principal and
/// of each sub-agent, in the shapes of <c>chat-protocol/1</c>
/// (<c>text.delta</c>, <c>thinking.delta</c>, <c>tool.started</c>, <c>tool.completed</c>, <c>usage</c>).
/// </summary>
/// <remarks>
/// The LLM and tool events of the framework carry the step name and no step path, so the traffic is attributed by
/// step name: the principal's step is the principal, an agent's step is that agent. The process id of an agent's
/// traffic is given only while exactly one process of that agent is running; with several, it is null.
/// <para>
/// Every text that goes to the log passes through the flow's <see cref="AgentFlowRedactor"/>. The deltas go as deltas of a
/// stream of the log (<see cref="AgentFlowEventLog.AppendDelta"/>): an activation of the principal
/// (<see cref="PrincipalStream"/>) or the traffic of an agent as it is attributed (<see cref="AgentStream"/>); any other
/// event of that stream, or of the activation or the process it belongs to, ends it, so the log can join its deltas.
/// </para>
/// One instance per flow, driven by a single reader: no locking of its own.
/// </remarks>
internal sealed partial class AgentFlowEventTranslator
{
    private const int MaxToolOutputChars = 16384;

    private readonly AgentFlowEventLog _log;
    private readonly string _flowId;
    private readonly string _principal;
    private readonly Dictionary<string, string> _agentByStep = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StepStream> _streams = new(StringComparer.Ordinal);

    /// <summary>
    /// The step path every activation of a process runs under, minus the activation (<c>…/{processId}/</c>), by process: an LLM or tool event
    /// whose <c>StepPath</c> starts with it is that process's, even while another process of the same agent runs.
    /// </summary>
    private readonly Dictionary<string, string> _processPaths = new(StringComparer.Ordinal);

    // Per stream of the log and kind of delta: the end of the text held back because it may be the start of a secret, with
    // the event to send it in (see AgentFlowRedactor.Holdback).
    private readonly Dictionary<string, Held> _held = new(StringComparer.Ordinal);
    private readonly Func<string> _nextCallId;
    private readonly Action<AgentPrincipalQuestion, int> _openQuestion;
    private readonly Action<string> _questionTimedOut;
    private readonly AgentFlowRedactor _redactor;
    private readonly ILogger _logger;
    private int _activation;
    private string? _question;

    /// <param name="log">The session log the events go to.</param>
    /// <param name="flowId">The flow (the run's correlation id).</param>
    /// <param name="coordinator">The coordinator of the flow: its principal and agents name the steps.</param>
    /// <param name="nextCallId">Gives a tool call id that is unique in the session.</param>
    /// <param name="openQuestion">
    /// Takes a question the principal asked the user, with the activation that asked it: the session keeps it as its
    /// open question and logs <c>principal.question</c>, both in one step.
    /// </param>
    /// <param name="questionTimedOut">
    /// Takes the id of a question of the principal that the coordinator withdrew because nobody answered in time: the
    /// session closes it and logs <c>principal.question_timed_out</c>, both in one step.
    /// </param>
    /// <param name="redactor">The secrets to keep out of every text the events carry.</param>
    /// <param name="logger">Logger.</param>
    public AgentFlowEventTranslator(
        AgentFlowEventLog log, string flowId, AgentCoordinatorStep coordinator, Func<string> nextCallId,
        Action<AgentPrincipalQuestion, int> openQuestion, Action<string> questionTimedOut, AgentFlowRedactor? redactor, ILogger logger)
    {
        _log = log;
        _flowId = flowId;
        _principal = coordinator.Principal.Name;
        foreach (AgentCatalogEntry agent in coordinator.Agents)
        {
            _agentByStep[agent.Step.Name] = agent.Name;
        }

        _nextCallId = nextCallId;
        _openQuestion = openQuestion;
        _questionTimedOut = questionTimedOut;
        _redactor = redactor ?? AgentFlowRedactor.None;
        _logger = logger;
    }

    /// <summary>
    /// The process of the flow as its coordinator sees it now (for the origin of its agent and the command of the user that
    /// launched it); null when the coordinator does not know it. Without it every process is from the catalog.
    /// </summary>
    public Func<string, AgentProcessInfo?>? ProcessOf { get; init; }

    /// <summary>The system prompt of a created agent, by name and origin, for <c>agent.created</c>; null when unknown.</summary>
    public Func<string, AgentOrigin, Task<string?>>? PromptOf { get; init; }

    /// <summary>An entry of the <c>/</c> space as the client shows it (the host's language); by default, as it is.</summary>
    public Func<SlashEntry, SlashEntry>? Describe { get; init; }

    /// <summary>The stream of the log of an activation of the principal of a flow.</summary>
    internal static string PrincipalStream(string flowId, int activation) => string.Create(CultureInfo.InvariantCulture, $"{flowId}|p|{activation}|");

    /// <summary>The streams of the log of every process of an agent of a flow (a prefix of <see cref="AgentStream"/>).</summary>
    internal static string AgentStreams(string flowId, string agent) => $"{flowId}|a|{agent}|";

    /// <summary>The stream of the log of the traffic of an agent attributed to a process (or to none: several were running).</summary>
    internal static string AgentStream(string flowId, string agent, string? processId) => $"{AgentStreams(flowId, agent)}{processId}|";

    /// <summary>Longest system prompt <c>agent.created</c> carries.</summary>
    private const int MaxPromptChars = 8000;

    /// <summary>What the model wrote and which tools are open, per step.</summary>
    private sealed class StepStream
    {
        public bool Streamed;
        public bool HasText;
        public bool NeedBreak;
        public Dictionary<string, Queue<string>> Open { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>Reads the subscription until it is completed (disposed) and everything buffered has been translated.</summary>
    public async Task PumpAsync(ChannelReader<IProgressEvent> reader)
    {
        await foreach (IProgressEvent e in reader.ReadAllAsync(CancellationToken.None))
        {
            try
            {
                if (e is AgentCreatedEvent created)
                {
                    await CreatedAsync(created);
                }
                else
                {
                    Handle(e);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // One event that cannot be translated must not stop the stream of the flow.
                _logger.LogWarning(ex, "Agent flow {FlowId}: the event {EventType} could not be translated.", _flowId, e.EventType);
            }
        }

        // The run is over: nothing more is written on its streams.
        End(_flowId + "|");
    }

    private void Handle(IProgressEvent e)
    {
        switch (e)
        {
            case AgentStartedEvent s:
                End(AgentStreams(_flowId, s.AgentName));
                Running(s.AgentName).Add(s.ProcessId);
                if (s.StepPath is { } activationPath && activationPath.LastIndexOf('/') is > 0 and var lastSlash)
                {
                    _processPaths[s.ProcessId] = activationPath[..(lastSlash + 1)];
                }

                AgentProcessInfo? process = ProcessOf?.Invoke(s.ProcessId);
                if (process is not null && process.Origin != AgentOrigin.Catalog)
                {
                    // A created agent: its step is named as the agent, and its traffic is attributed by that name.
                    _agentByStep.TryAdd(s.AgentName, s.AgentName);
                }

                Append("agent.started", ("processId", s.ProcessId), ("agent", s.AgentName), ("task", s.Task), ("activation", s.Activation),
                    ("origin", Origin(process?.Origin ?? AgentOrigin.Catalog)), ("commandId", process?.CommandId), ("launchCommandId", process?.LaunchCommandId),
                    ("inputs", s.Inputs.Count == 0 ? null : new JsonArray([.. s.Inputs.Select(i => (JsonNode?)JsonValue.Create(i))])),
                    ("planId", s.PlanId), ("planStep", s.PlanStepId));
                break;

            case AgentPlanStartedEvent plan:
                // A plan of the principal (run_plan) started: its tree of steps, each agent step with the process it runs as.
                Append("plan.started", ("processId", plan.ProcessId), ("title", plan.Plan.Title), ("workflow", plan.Plan.Workflow),
                    ("confirmed", plan.Confirmed), ("plan", PlanTree(plan.Plan)));
                break;

            case AgentResultPresentedEvent p:
                // present_result: the agent's result, verbatim, is the answer of this activation of the principal. The
                // tool ends the turn with it and no LLM text carries it, so it goes to the client as the principal's text.
                Text(_principal, null, p.Text);
                break;

            case CommandStartedEvent c:
                Append("command.started", ("commandId", c.CommandId), ("command", c.Command), ("arguments", c.Arguments));
                break;

            case CommandCompletedEvent c:
                // The client writes its own sentence from code and args, and draws data; message is the package's English
                // text, for a code it does not know.
                Append("command.completed", ("commandId", c.CommandId), ("command", c.Command),
                    ("status", c.Status == CommandStatus.Succeeded ? "succeeded" : "failed"),
                    ("code", c.Code), ("args", Args(c.Args)), ("data", CommandData(c)),
                    ("message", c.Message is null ? null : Bounded(c.Message)), ("processId", c.ProcessId));
                break;

            case SlashInputUnknownEvent u:
                Append("command.unknown", ("name", u.Name), ("code", u.Code), ("args", Args(u.Args)), ("message", u.Message),
                    ("entries", new JsonArray([.. u.Entries.Select(Entry)])));
                break;

            case SkillActivatedEvent k:
                Append("skill.activated", ("skills", new JsonArray([.. k.Skills.Select(n => (JsonNode?)JsonValue.Create(n))])),
                    ("activation", PrincipalActivation().Match(k.StepPath ?? string.Empty) is { Success: true } path ? int.Parse(path.Groups[1].Value, CultureInfo.InvariantCulture) : null));
                break;

            case AgentQuestionEvent q:
                // The process waits: it is not the one writing any more.
                Running(q.AgentName).Remove(q.ProcessId);
                End(AgentStreams(_flowId, q.AgentName));
                Append("agent.question", ("processId", q.ProcessId), ("agent", q.AgentName), ("questionId", q.QuestionId),
                    ("question", q.Question), ("target", Target(q.Target)),
                    ("options", new JsonArray([.. q.Options.Select(o => (JsonNode?)JsonValue.Create(o))])));
                break;

            case AgentAnsweredEvent a:
                End(AgentStreams(_flowId, a.AgentName));
                Append("agent.answered", ("processId", a.ProcessId), ("agent", a.AgentName), ("questionId", a.QuestionId), ("target", Target(a.Target)));
                break;

            case AgentQuestionTimedOutEvent t:
                End(AgentStreams(_flowId, t.AgentName));
                Append("agent.question_timed_out", ("processId", t.ProcessId), ("agent", t.AgentName), ("questionId", t.QuestionId),
                    ("timeoutSeconds", (long)t.Timeout.TotalSeconds));
                break;

            case AgentCompletedEvent c:
                Running(c.AgentName).Remove(c.ProcessId);
                End(AgentStreams(_flowId, c.AgentName));
                List<(string, JsonNode?)> completed =
                [
                    ("processId", c.ProcessId), ("agent", c.AgentName), ("status", Status(c.Status)), ("durationMs", (long)c.Duration.TotalMilliseconds),
                ];
                if (!string.IsNullOrEmpty(c.ErrorMessage))
                {
                    completed.Add(("error", Safe(c.ErrorMessage)));
                }

                Append("agent.completed", [.. completed]);
                break;

            case StepStartedEvent s when s.StepName == _principal && s.AttemptNumber == 1:
                _activation = PrincipalActivation().Match(s.StepPath ?? string.Empty) is { Success: true } m
                    ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
                    : _activation + 1;
                _streams.Remove(_principal);
                _question = null;
                Append("principal.started", ("activation", _activation));
                break;

            case CoordinatorQuestionEvent q:
                // The coordinator's ask_user sends it from inside the activation and ends the turn, so this activation's
                // principal.completed follows; it carries the id.
                _question = q.QuestionId;
                End(PrincipalStream(_flowId, _activation));
                _openQuestion(new AgentPrincipalQuestion(_flowId, q.QuestionId, _redactor.Redact(q.Question), [.. q.Options.Select(_redactor.Redact)], q.Timestamp)
                {
                    // A plan proposed to the user (run_plan): the card shows its steps.
                    Plan = q.Plan is null ? null : _redactor.Redact(PlanTree(q.Plan)),
                }, _activation);
                break;

            case CoordinatorQuestionTimedOutEvent t:
                _questionTimedOut(t.QuestionId);
                break;

            // CoordinatorAnsweredEvent is not translated: the user.message that answered already carries the questionId,
            // and one closing signal per question is enough.

            case StepCompletedEvent c when c.StepName == _principal:
                List<(string, JsonNode?)> ended = [("activation", _activation), ("ok", c.Success)];
                if (!c.Success && !string.IsNullOrEmpty(c.ErrorMessage))
                {
                    ended.Add(("error", Safe(c.ErrorMessage)));
                }

                // The activation ended with a question to the user: the question is its answer, and no text.delta carries it.
                if (_question is not null)
                {
                    ended.Add(("questionId", _question));
                }

                End(PrincipalStream(_flowId, _activation));
                Append("principal.completed", [.. ended]);
                break;

            case StepStartedEvent s when s.AttemptNumber == 1 && _agentByStep.ContainsKey(s.StepName):
                // A new activation of an agent: what its previous one wrote does not count for this one.
                _streams.Remove(StreamKey(s.StepName, ProcessOfPath(s.StepPath)));
                End(AgentStreams(_flowId, _agentByStep[s.StepName]));
                break;

            case LlmResponseEvent r when r.FinishReason == FinishReason.Streaming:
                if (r.Content.Length > 0)
                {
                    string? from = ProcessOfPath(r.StepPath);
                    if (r.IsThinking)
                    {
                        Emit(r.StepName, from, new JsonObject { ["type"] = "thinking.delta", ["text"] = r.Content }, delta: true);
                    }
                    else
                    {
                        StreamOf(r.StepName, from).Streamed = true;
                        Text(r.StepName, from, r.Content);
                    }
                }

                break;

            case LlmResponseEvent r:
                if (!r.IsThinking)
                {
                    // A provider that did not stream: the whole answer arrives here.
                    string? from = ProcessOfPath(r.StepPath);
                    StepStream stream = StreamOf(r.StepName, from);
                    if (!stream.Streamed && !string.IsNullOrEmpty(r.Content))
                    {
                        Text(r.StepName, from, r.Content);
                    }

                    stream.Streamed = false;
                    if ((r.PromptTokens ?? 0) > 0 || (r.CompletionTokens ?? 0) > 0)
                    {
                        Emit(r.StepName, from, new JsonObject
                        {
                            ["type"] = "usage", ["provider"] = r.Provider, ["model"] = r.Model,
                            ["inputTokens"] = r.PromptTokens ?? 0, ["outputTokens"] = r.CompletionTokens ?? 0,
                        });
                    }
                }

                break;

            case ToolStartedEvent s:
                string callId = _nextCallId();
                string? caller = ProcessOfPath(s.StepPath);
                Queue(StreamOf(s.StepName, caller), s.ToolName).Enqueue(callId);
                Emit(s.StepName, caller, new JsonObject
                {
                    ["type"] = "tool.started", ["callId"] = callId, ["name"] = s.ToolName, ["where"] = "server",
                    ["input"] = ParseJson(Data(s.AdditionalData, LlmTool.ParametersDataKey)),
                });
                break;

            case ToolCompletedEvent t:
                string? ran = ProcessOfPath(t.StepPath);
                StepStream owner = StreamOf(t.StepName, ran);
                string id = Queue(owner, t.ToolName).TryDequeue(out string? queued) ? queued : _nextCallId();
                string output = t.Success ? Data(t.AdditionalData, LlmTool.ResultDataKey) : Safe(t.ErrorMessage ?? string.Empty);
                bool cut = output.Length > MaxToolOutputChars;
                JsonObject done = new()
                {
                    ["type"] = "tool.completed", ["callId"] = id, ["name"] = t.ToolName, ["ok"] = t.Success,
                    ["elapsedMs"] = (long)t.Duration.TotalMilliseconds, ["summary"] = Summary(output),
                    ["output"] = cut ? output[..MaxToolOutputChars] : output,
                };
                if (cut)
                {
                    done["outputTruncated"] = true;
                }

                if (!t.Success)
                {
                    done["errorCode"] = "tool.failed";
                }

                Emit(t.StepName, ran, done);
                owner.NeedBreak = owner.HasText;
                if (t.Success && t.ToolName == KitsDemo.Tools.CreateDownloadTool.ToolName)
                {
                    FileCreated(t.StepName, ran, output);
                }

                break;

            default:
                break;
        }
    }

    /// <summary>
    /// <c>file.created</c>, after the <c>tool.completed</c> of a <c>create_download</c> that worked: the file
    /// (<c>fileId</c>, <c>name</c>, <c>size</c>, <c>url</c>) and the process that made it (<c>processId</c>; null for the
    /// principal). Only for the principal's and the agents' steps, as their traffic; a result that is not the tool's JSON is
    /// left out.
    /// </summary>
    private void FileCreated(string stepName, string? processId, string result)
    {
        string? caller;
        if (stepName == _principal)
        {
            caller = null;
        }
        else if (_agentByStep.TryGetValue(stepName, out string? agent))
        {
            HashSet<string> running = Running(agent);
            caller = processId ?? (running.Count == 1 ? running.First() : null);
        }
        else
        {
            return;
        }

        try
        {
            if (JsonNode.Parse(result) is JsonObject file && file["fileId"] is JsonValue && file["url"] is JsonValue)
            {
                Append("file.created", ("fileId", file["fileId"]!.DeepClone()), ("name", file["name"]?.DeepClone()),
                    ("size", file["size"]?.DeepClone()), ("url", file["url"]!.DeepClone()), ("processId", caller));
            }
        }
        catch (JsonException)
        {
            // Not the tool's JSON: no event.
        }
    }

    /// <summary>
    /// <c>agent.created</c>: an agent the creator created or <c>/save-agent</c> kept in the library, with its system prompt
    /// read from where it lives (the event does not carry it), so the client can show it.
    /// </summary>
    private async Task CreatedAsync(AgentCreatedEvent c)
    {
        string? prompt = PromptOf is null ? null : await PromptOf(c.AgentName, c.Origin);
        if (prompt is { Length: > MaxPromptChars })
        {
            prompt = prompt[..MaxPromptChars] + "…";
        }

        Append("agent.created", ("agent", c.AgentName), ("description", c.Description), ("origin", Origin(c.Origin)),
            ("provider", c.Provider), ("model", c.Model), ("profile", c.Profile),
            ("tools", new JsonArray([.. c.Tools.Select(n => (JsonNode?)JsonValue.Create(n))])),
            ("skills", new JsonArray([.. c.Skills.Select(n => (JsonNode?)JsonValue.Create(n))])),
            ("systemPrompt", prompt), ("processId", c.ProcessId), ("commandId", c.CommandId));
    }

    /// <summary>
    /// Appends an event of the flow with every text of it redacted (the fields are trees of the translator's own, so they
    /// are redacted in place).
    /// </summary>
    private void Append(string type, params (string Key, JsonNode? Value)[] fields)
    {
        for (int i = 0; i < fields.Length; i++)
        {
            fields[i].Value = _redactor.Redact(fields[i].Value);
        }

        _log.Append(type, _flowId, fields);
    }

    /// <summary>
    /// A plan as the client draws it: its process, title and workflow, and its tree of steps (<c>type</c>, <c>id</c>, and
    /// <c>agent</c>, <c>task</c> and <c>processId</c> for an agent step, <c>steps</c> or <c>branches</c> for a block).
    /// </summary>
    internal static JsonObject PlanTree(AgentPlanInfo plan) => new()
    {
        ["processId"] = plan.ProcessId,
        ["title"] = plan.Title,
        ["workflow"] = plan.Workflow,
        ["root"] = JsonNode.Parse(plan.Root.ToJson().ToString(Newtonsoft.Json.Formatting.None)),
    };

    /// <summary>An error message for the user: without secrets, on one line and short (the secrets go first, the cut after).</summary>
    private string Safe(string message) => ChatEndpoints.Safe(_redactor.Redact(message));

    /// <summary>
    /// The answer of a command for the user, with its lines (a list of agents, the creator's Markdown): bounded like a
    /// tool's output, not flattened and cut like an error message (the secrets go when it is appended).
    /// </summary>
    private static string Bounded(string message) => message.Length > MaxToolOutputChars ? message[..MaxToolOutputChars] + "…" : message;

    private static JsonObject Args(IReadOnlyDictionary<string, string> args)
    {
        JsonObject o = [];
        foreach ((string key, string value) in args)
        {
            o[key] = value;
        }

        return o;
    }

    /// <summary>
    /// The structured result of a command as JSON: the <c>/</c> entries of <c>/help</c> in the host's language, and any
    /// other value as the snapshot of <c>GET /state</c> is serialized (camelCase, enums as text). A value of a command of
    /// the host that cannot be serialized is left out with a warning.
    /// </summary>
    private JsonNode? CommandData(CommandCompletedEvent c)
    {
        switch (c.Data)
        {
            case null:
                return null;
            case IEnumerable<SlashEntry> entries:
                return new JsonArray([.. entries.Select(Entry)]);
            default:
                try
                {
                    return JsonSerializer.SerializeToNode(c.Data, c.Data.GetType(), AgentFlowEndpoints.SnapshotJson);
                }
                catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
                {
                    _logger.LogWarning(e, "Agent flow {FlowId}: the data of command {CommandId} could not be serialized.", _flowId, c.CommandId);
                    return null;
                }
        }
    }

    private JsonNode Entry(SlashEntry entry)
    {
        SlashEntry e = Describe?.Invoke(entry) ?? entry;
        return new JsonObject
        {
            ["kind"] = Kind(e.Kind), ["name"] = e.Name, ["description"] = e.Description, ["usage"] = e.Usage, ["group"] = e.Group,
        };
    }

    /// <summary>The kind of a <c>/</c> entry as the client reads it: <c>command</c>, <c>skill</c> or <c>agent</c>.</summary>
    internal static string Kind(SlashEntryKind kind) => kind switch
    {
        SlashEntryKind.Skill => "skill",
        SlashEntryKind.Agent => "agent",
        _ => "command",
    };

    internal static string Origin(AgentOrigin origin) => origin switch
    {
        AgentOrigin.Conversation => "conversation",
        AgentOrigin.Library => "library",
        _ => "catalog",
    };

    /// <summary>A text delta of a step; the text that follows a tool call starts a new paragraph.</summary>
    private void Text(string stepName, string? processId, string delta)
    {
        StepStream stream = StreamOf(stepName, processId);
        if (stream.NeedBreak)
        {
            stream.NeedBreak = false;
            delta = "\n\n" + delta;
        }

        stream.HasText = true;
        Emit(stepName, processId, new JsonObject { ["type"] = "text.delta", ["text"] = delta }, delta: true);
    }

    /// <summary>The process whose activation ran at <paramref name="stepPath"/> (see <see cref="_processPaths"/>), or null.</summary>
    private string? ProcessOfPath(string? stepPath)
    {
        if (string.IsNullOrEmpty(stepPath))
        {
            return null;
        }

        foreach ((string processId, string prefix) in _processPaths)
        {
            if (stepPath.StartsWith(prefix, StringComparison.Ordinal))
            {
                return processId;
            }
        }

        return null;
    }

    /// <summary>
    /// Appends the traffic of a step as the principal's or as an agent's; a step of neither is not part of the flow's view.
    /// A delta goes on its stream of the log; any other event ends that stream first.
    /// </summary>
    /// <param name="stepName">The step that sent it.</param>
    /// <param name="processId">The process its step path names, when it is an agent's and the path was known; otherwise the agent's process is the
    /// only one of it that runs, or none when several do.</param>
    /// <param name="inner">The event.</param>
    /// <param name="delta">Whether it is a delta of a stream.</param>
    private void Emit(string stepName, string? processId, JsonObject inner, bool delta = false)
    {
        string type;
        string stream;
        (string, JsonNode?)[] fields;
        if (stepName == _principal)
        {
            type = "principal.event";
            stream = PrincipalStream(_flowId, _activation);
            fields = [("activation", _activation), ("event", _redactor.Redact(inner))];
        }
        else if (_agentByStep.TryGetValue(stepName, out string? agent))
        {
            HashSet<string> running = Running(agent);
            processId ??= running.Count == 1 ? running.First() : null;
            type = "agent.event";
            stream = AgentStream(_flowId, agent, processId);
            fields = [("agent", agent), ("processId", processId), ("event", _redactor.Redact(inner))];
        }
        else
        {
            return;
        }

        if (delta)
        {
            AppendDelta(stream, type, fields);
        }
        else
        {
            End(stream);
            _log.Append(type, _flowId, fields);
        }
    }

    /// <summary>
    /// A delta, with what its stream held back before it; the end that may be the start of a secret waits for the next
    /// delta, or for the end of the stream (<see cref="End"/>). A delta that is all held back is not sent.
    /// </summary>
    private void AppendDelta(string stream, string type, (string Key, JsonNode? Value)[] fields)
    {
        int at = Array.FindIndex(fields, f => f.Key == "event");
        if (at < 0 || fields[at].Value is not JsonObject inner || (string?)inner["type"] is not { } kind || (string?)inner["text"] is not { } text)
        {
            _log.AppendDelta(stream, type, _flowId, fields);
            return;
        }

        string key = stream + "\u0001" + kind;
        string pending = (_held.Remove(key, out Held? held) ? held.Text : string.Empty) + text;
        int hold = _redactor.Holdback(pending);
        if (hold > 0)
        {
            _held[key] = new Held(stream, type, fields, kind, pending[^hold..]);
        }

        string ready = _redactor.Redact(pending[..^hold]);
        if (ready.Length == 0)
        {
            return;
        }

        inner["text"] = ready;
        _log.AppendDelta(stream, type, _flowId, fields);
    }

    /// <summary>
    /// Ends the streams whose name starts with <paramref name="prefix"/>: what they held back goes first (it was not a
    /// secret after all), then the log joins their deltas.
    /// </summary>
    private void End(string prefix)
    {
        foreach (string key in _held.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _held.Remove(key, out Held? held);
            (string Key, JsonNode? Value)[] fields = [.. held!.Fields.Select(f => f.Key == "event" ? (f.Key, (JsonNode?)new JsonObject { ["type"] = held.Kind, ["text"] = held.Text }) : (f.Key, f.Value?.DeepClone()))];
            _log.AppendDelta(held.Stream, held.Type, _flowId, fields);
        }

        _log.EndStreams(prefix);
    }

    private sealed record Held(string Stream, string Type, (string Key, JsonNode? Value)[] Fields, string Kind, string Text);

    private StepStream StreamOf(string stepName, string? processId = null)
    {
        string key = StreamKey(stepName, processId);
        if (!_streams.TryGetValue(key, out StepStream? stream))
        {
            _streams[key] = stream = new StepStream();
        }

        return stream;
    }

    /// <summary>What the model of a step wrote is kept per process when the process is known: two processes of one agent run the same step.</summary>
    private static string StreamKey(string stepName, string? processId) => processId is null ? stepName : stepName + "|" + processId;

    private HashSet<string> Running(string agent)
    {
        if (!_running.TryGetValue(agent, out HashSet<string>? set))
        {
            _running[agent] = set = new HashSet<string>(StringComparer.Ordinal);
        }

        return set;
    }

    private static Queue<string> Queue(StepStream stream, string tool)
    {
        if (!stream.Open.TryGetValue(tool, out Queue<string>? queue))
        {
            stream.Open[tool] = queue = new Queue<string>();
        }

        return queue;
    }

    internal static string Target(AgentQuestionTarget target) => target == AgentQuestionTarget.User ? "user" : "coordinator";

    private static string Status(AgentProcessState state) => state switch
    {
        AgentProcessState.Completed => "completed",
        AgentProcessState.Failed => "failed",
        _ => "cancelled",
    };

    private static string Data(Dictionary<string, object>? data, string key) =>
        data is not null && data.TryGetValue(key, out object? v) ? v as string ?? v?.ToString() ?? string.Empty : string.Empty;

    private static JsonNode? ParseJson(string json)
    {
        try
        {
            return string.IsNullOrWhiteSpace(json) ? new JsonObject() : JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return JsonValue.Create(json);
        }
    }

    private static string Summary(string output)
    {
        string flat = output.ReplaceLineEndings(" ").Trim();
        return flat.Length > 160 ? flat[..160] + "..." : flat;
    }

    // The coordinator runs activation n of its principal under ".../principal/{n}/{principal step}".
    [GeneratedRegex(@"/principal/(\d+)(/|$)")]
    private static partial Regex PrincipalActivation();
}
