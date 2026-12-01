using AITaskAgent.LLM.Tools.Implementation;
using Microsoft.Extensions.DependencyInjection;

namespace OddAgent;

/// <summary>
/// Registers the tools of the ODD agent in the engine (<see cref="AvailableTools"/> is process-wide, as in <c>AnalysisToolRegistration</c>).
/// The tools hold no state: the allow list, the limits and the turn state come from each run's <c>PipelineContext</c>
/// (<see cref="OddRuntime.PrepareContext"/>), so two runtimes in one process do not step on each other.
/// <list type="table">
/// <item><term><c>run_command</c></term><description><c>command</c> (required), <c>args</c> (string list), <c>reason</c></description></item>
/// <item><term><c>memory_save</c></term><description><c>path</c>, <c>title</c>, <c>content</c> (required), <c>type</c>, <c>topic_key</c></description></item>
/// <item><term><c>memory_search</c></term><description><c>query</c> (required), <c>level</c>, <c>type</c>, <c>limit</c></description></item>
/// <item><term><c>memory_context</c></term><description><c>project</c>, <c>recent</c></description></item>
/// <item><term><c>memory_session_summary</c></term><description><c>project</c>, <c>conversationId</c>, <c>summary</c> (required), <c>title</c></description></item>
/// </list>
/// </summary>
public static class OddToolRegistration
{
    /// <summary>Names of the tools registered, to reference from <c>workflow.yaml</c>.</summary>
    public static IReadOnlyList<string> ToolNames { get; } =
        [RunCommandTool.ToolName, MemorySaveTool.ToolName, MemorySearchTool.ToolName, MemoryContextTool.ToolName, MemorySessionSummaryTool.ToolName];

    /// <summary>Registers the tools in <paramref name="target"/> (default: the engine's <see cref="AvailableTools.Instance"/>). Idempotent.</summary>
    public static void Register(AvailableTools? target = null)
    {
        AvailableTools tools = target ?? AvailableTools.Instance;
        tools.Register(PermissionLoopStop.Wrap(new RunCommandTool()));
        tools.Register(new MemorySaveTool());
        tools.Register(new MemorySearchTool());
        tools.Register(new MemoryContextTool());
        tools.Register(new MemorySessionSummaryTool());
    }

    /// <summary>Registers the tools when the service collection is configured.</summary>
    public static IServiceCollection AddOddTools(this IServiceCollection services)
    {
        Register();
        return services;
    }
}
