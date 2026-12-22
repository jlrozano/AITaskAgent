using AITaskAgent.Core;
using AITaskAgent.Core.Base;
using System.Diagnostics;

namespace AITaskAgent.Agents;

/// <summary>
/// The spans of the agents a session runs: one <c>Agent.&lt;name&gt;</c> each time a worker runs one, from its launch (or from
/// the answer that wakes it) until it ends or asks a question. The wait for an answer is the gap between two of them.
/// The principal has one per turn, <c>Agent.principal</c>.
/// </summary>
/// <remarks>
/// The parent of a span says who launched it. What it <b>uses</b> can come from several places, so it goes in links, with the
/// reason in <c>link.type</c>: together they make the run an acyclic graph. A link needs the span of the other end, so what
/// comes from an earlier flow, or from before a restore, is only in the tag with the ids.
/// </remarks>
internal static class AgentTelemetry
{
    /// <summary>The span handed the result of the linked one to an agent with its launch.</summary>
    public const string InputLink = "input";

    /// <summary>The span read or presented the result of the linked one.</summary>
    public const string ResultLink = "result";

    /// <summary>The end of the linked activation woke the principal.</summary>
    public const string FinishedLink = "finished";

    /// <summary>A question the linked activation asked the coordinator woke the principal.</summary>
    public const string QuestionLink = "question";

    /// <summary>The span started from the linked one, of another trace (the request that brought an answer).</summary>
    public const string RequestLink = "request";

    /// <summary>
    /// The span a process launched now hangs from: the current one when it belongs to the trace of the flow (a tool of the
    /// principal, a plan's step), and the coordinator's otherwise (a launch that comes in a request of the host).
    /// </summary>
    public static ActivityContext LaunchContext(ActivityContext flow) =>
        Telemetry.Current is { } current && (flow == default || current.TraceId == flow.TraceId) ? current.Context : flow;

    /// <summary>
    /// Starts the span of a worker under <see cref="AgentProcess.TraceParent"/>. When the worker was started from another
    /// trace (the request that brought the answer), that one is linked.
    /// </summary>
    public static Activity? Start(AgentProcess process, Activation start, string flowId, string conversationId, IReadOnlyList<AgentProcess> inputs)
    {
        ActivityLink[]? links = Activity.Current is { } cause && process.TraceParent != default && cause.TraceId != process.TraceParent.TraceId
            ? [new ActivityLink(cause.Context, new ActivityTagsCollection { [AITaskAgentConstants.TelemetryTags.LinkType] = RequestLink })]
            : null;
        Activity? span = Telemetry.StartActivity($"Agent.{process.Definition.Name}", ActivityKind.Internal, process.TraceParent, links);
        if (span is null)
        {
            return null;
        }

        span.SetTag(AITaskAgentConstants.TelemetryTags.AgentName, process.Definition.Name);
        span.SetTag(AITaskAgentConstants.TelemetryTags.AgentProcessId, process.ProcessId);
        span.SetTag("agent.plan_id", process.PlanId);
        span.SetTag("agent.plan_step_id", process.PlanStepId);
        span.SetTag("agent.start_reason", start switch
        {
            { TimedOut: true } => "question_timed_out",
            { Answered: not null } => "answer",
            _ when process.Activations == 0 => "launch",
            _ => "message"
        });
        process.LastSpan = span.Context;
        span.SetTag(AITaskAgentConstants.TelemetryTags.CorrelationId, flowId);
        span.SetTag(AITaskAgentConstants.TelemetryTags.ConversationId, conversationId);
        if (process.Activations == 0 && process.Inputs.Count > 0)
        {
            span.SetTag("agent.inputs", string.Join(",", process.Inputs));
            Link(span, InputLink, inputs);
        }

        Telemetry.SetContent(span, "agent.task", process.Task);
        return span;
    }

    /// <summary>Starts the span of a turn of the principal, linked to what woke it.</summary>
    public static Activity? StartPrincipal(string name, int activation, string flowId, string conversationId, IReadOnlyList<(string Type, AgentProcess Process)> wokenBy)
    {
        Activity? span = Telemetry.StartActivity("Agent.principal");
        if (span is null)
        {
            return null;
        }

        span.SetTag(AITaskAgentConstants.TelemetryTags.AgentName, name);
        span.SetTag("agent.activation", activation);
        span.SetTag(AITaskAgentConstants.TelemetryTags.CorrelationId, flowId);
        span.SetTag(AITaskAgentConstants.TelemetryTags.ConversationId, conversationId);
        foreach ((string type, AgentProcess process) in wokenBy)
        {
            Link(span, type, [process]);
        }

        return span;
    }

    /// <summary>Links <paramref name="span"/> to the last activation of each process, with the reason.</summary>
    public static void Link(Activity? span, string type, IEnumerable<AgentProcess> processes)
    {
        if (span is not { IsAllDataRequested: true })
        {
            return;
        }

        foreach (AgentProcess process in processes)
        {
            if (process.LastSpan != default)
            {
                span.AddLink(new ActivityLink(process.LastSpan, new ActivityTagsCollection
                {
                    [AITaskAgentConstants.TelemetryTags.LinkType] = type,
                    [AITaskAgentConstants.TelemetryTags.AgentName] = process.Definition.Name,
                    [AITaskAgentConstants.TelemetryTags.AgentProcessId] = process.ProcessId
                }));
            }
        }
    }

    /// <summary>What the worker left the process in: <c>waiting_user</c>, <c>completed</c>, <c>failed</c>...</summary>
    public static void SetOutcome(Activity? span, AgentProcess process)
    {
        if (span is null)
        {
            return;
        }

        span.SetTag("agent.activation", process.Activations);
        span.SetTag("agent.outcome", process.State switch
        {
            AgentProcessState.WaitingUser => "waiting_user",
            AgentProcessState.WaitingCoordinator => "waiting_coordinator",
            _ => process.State.ToString().ToLowerInvariant()
        });
        if (process.State == AgentProcessState.Failed)
        {
            Telemetry.SetError(span, process.Fault, process.Error);
        }
        else
        {
            span.SetStatus(ActivityStatusCode.Ok);
        }

        if (process.State == AgentProcessState.Completed)
        {
            Telemetry.SetContent(span, "agent.result", process.Result);
        }
    }
}
