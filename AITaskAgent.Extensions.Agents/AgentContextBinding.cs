using AITaskAgent.Core.Models;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace AITaskAgent.Agents;

/// <summary>
/// Links a <see cref="PipelineContext"/> instance to the coordinator session running on it, and a worker's context to
/// its process.
/// </summary>
/// <remarks>
/// Kept outside <see cref="PipelineContext.Metadata"/> on purpose: the metadata is shared by every branch clone (so it
/// cannot tell one worker from another) and it is serialized with the context (a live session in it would break a
/// context storage). The table is keyed by instance and holds it weakly, so a context nobody references any more
/// does not keep its session alive. Every tool the coordinator adds finds its session or process here, from the
/// context it receives: the same step object can run in two workers, or two flows, at once.
/// </remarks>
internal static class AgentContextBinding
{
    private sealed record Binding(AgentSession Session, AgentProcess? Process);

    private static readonly ConditionalWeakTable<PipelineContext, Binding> Table = new();

    public static void BindCoordinator(PipelineContext context, AgentSession session) =>
        Table.AddOrUpdate(context, new Binding(session, null));

    public static void BindWorker(PipelineContext context, AgentSession session, AgentProcess process) =>
        Table.AddOrUpdate(context, new Binding(session, process));

    /// <summary>Removes the binding of <paramref name="context"/> if it still belongs to <paramref name="session"/>.</summary>
    public static void Unbind(PipelineContext context, AgentSession session)
    {
        if (Table.TryGetValue(context, out Binding? binding) && ReferenceEquals(binding.Session, session))
        {
            Table.Remove(context);
        }
    }

    /// <summary>The session of a coordinator context or of one of its worker contexts.</summary>
    public static bool TryGetSession(PipelineContext context, [NotNullWhen(true)] out AgentSession? session)
    {
        session = Table.TryGetValue(context, out Binding? binding) ? binding.Session : null;
        return session != null;
    }

    /// <summary>The coordinator session, only when <paramref name="context"/> is the coordinator's own (not a worker's).</summary>
    public static bool TryGetCoordinator(PipelineContext context, [NotNullWhen(true)] out AgentSession? session)
    {
        session = Table.TryGetValue(context, out Binding? binding) && binding.Process == null ? binding.Session : null;
        return session != null;
    }

    /// <summary>The session and process of a worker context.</summary>
    public static bool TryGetWorker(
        PipelineContext context,
        [NotNullWhen(true)] out AgentSession? session,
        [NotNullWhen(true)] out AgentProcess? process)
    {
        if (Table.TryGetValue(context, out Binding? binding) && binding.Process != null)
        {
            session = binding.Session;
            process = binding.Process;
            return true;
        }

        session = null;
        process = null;
        return false;
    }
}
