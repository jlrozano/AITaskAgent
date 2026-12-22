using AITaskAgent.Core;
using AITaskAgent.Core.Base;
using System.Diagnostics;

namespace AITaskAgent.Agents;

/// <summary>
/// The spans of the agents a session runs: one <c>Agent.&lt;name&gt;</c> each time a worker runs one, from its launch (or from
/// the answer that wakes it) until it ends or asks a question. The wait for an answer is the gap between two of them.
/// </summary>
internal static class AgentTelemetry
{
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
    public static Activity? Start(AgentProcess process, Activation start, string flowId)
    {
        ActivityLink[]? links = Activity.Current is { } cause && process.TraceParent != default && cause.TraceId != process.TraceParent.TraceId
            ? [new ActivityLink(cause.Context)]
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
        span.SetTag(AITaskAgentConstants.TelemetryTags.CorrelationId, flowId);
        Telemetry.SetContent(span, "agent.task", process.Task);
        return span;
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
