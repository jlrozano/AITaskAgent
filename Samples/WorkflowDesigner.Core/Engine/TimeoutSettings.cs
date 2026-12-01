using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Steps;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// The time limits of a run (<c>Timeouts</c> of <c>config.json</c>, in whole seconds): the whole workflow, a step by default,
/// a step by type and, optionally, one tool call. Reads a configuration already validated by <see cref="EnvironmentSections.ValidateTimeouts"/>; a value
/// of the wrong shape is taken as absent.
/// </summary>
/// <param name="Workflow">Limit of the whole run (<c>AITaskAgent:Timeouts:DefaultPipelineTimeout</c>).</param>
/// <param name="Step">Limit of a step without a more specific one (<c>AITaskAgent:Timeouts:DefaultStepTimeout</c>).</param>
/// <param name="ByType">Limit per step tag (<c>LlmStep</c>, <c>ScriptStep</c>...), case-sensitive like the registry.</param>
/// <param name="Tool">
/// Limit of one call to a tool derived from <c>LlmTool</c> that sets no <c>ExecutionTimeout</c> of its own
/// (<c>AITaskAgent:Timeouts:DefaultToolTimeout</c>); null, when <c>DefaultToolTimeout</c> is absent, leaves the framework's
/// default, which is no limit. MCP tools do not use it: they have their server's <c>TimeoutSeconds</c>.
/// </param>
internal sealed record TimeoutSettings(TimeSpan Workflow, TimeSpan Step, IReadOnlyDictionary<string, TimeSpan> ByType, TimeSpan? Tool = null)
{
    /// <summary>Default limit of the whole workflow: 30 minutes (the framework's own is 10).</summary>
    public const int DefaultWorkflowSeconds = 30 * 60;

    /// <summary>
    /// Default limit of a step: 5 minutes (the framework's own is 1, which cuts any slow model call, free models included).
    /// A step type with no entry of its own uses this one.
    /// </summary>
    public const int DefaultStepSeconds = 5 * 60;

    /// <summary>Largest value accepted (one day).</summary>
    public const int MaxSeconds = 24 * 60 * 60;

    /// <summary>The limits when <c>Timeouts</c> says nothing.</summary>
    public static TimeoutSettings Defaults { get; } = new(
        TimeSpan.FromSeconds(DefaultWorkflowSeconds), TimeSpan.FromSeconds(DefaultStepSeconds), new Dictionary<string, TimeSpan>());

    /// <summary>The limits of an environment.</summary>
    public static TimeoutSettings From(JsonObject? environment)
    {
        JsonObject? section = EnvironmentJson.GetObject(environment, EnvironmentSections.Timeouts);
        TimeSpan workflow = Seconds(EnvironmentJson.Get(section, "DefaultWorkflowTimeout")) ?? TimeSpan.FromSeconds(DefaultWorkflowSeconds);
        TimeSpan step = Seconds(EnvironmentJson.Get(section, "DefaultStepTimeout")) ?? TimeSpan.FromSeconds(DefaultStepSeconds);
        Dictionary<string, TimeSpan> byType = new(StringComparer.Ordinal);
        foreach ((string tag, JsonNode? value) in EnvironmentJson.GetObject(section, "Steps") ?? [])
        {
            if (Seconds(value) is { } limit)
            {
                byType[tag] = limit;
            }
        }

        return new TimeoutSettings(workflow, step, byType, Seconds(EnvironmentJson.Get(section, "DefaultToolTimeout")));
    }

    /// <summary>Whole seconds as a time span; null when the node is not a whole number of seconds in range.</summary>
    internal static TimeSpan? Seconds(JsonNode? node)
        => node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue(out long seconds) && seconds is >= 1 and <= MaxSeconds
            ? TimeSpan.FromSeconds(seconds)
            : null;

    /// <summary>
    /// Sets <see cref="StepBase.Timeout"/> on every step of a compiled pipeline (nested ones included) that has none of its own
    /// (a <c>timeout</c> written in the YAML wins). The step's type entry applies; a step type that holds other steps
    /// (group, loop, parallel, switch) with no entry of its own gets the workflow limit, because its time is the sum of its
    /// children's and the workflow limit already bounds it; any other step keeps the framework default, which is
    /// <see cref="Step"/> (<c>AITaskAgent:Timeouts:DefaultStepTimeout</c>).
    /// </summary>
    public void Apply(IEnumerable<IStep> steps, StepCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(catalog);
        foreach (IStep step in steps)
        {
            Visit(step, catalog);
        }
    }

    private void Visit(IStep step, StepCatalog catalog)
    {
        if (step is StepBase { Timeout: null } own && catalog.TagOf(step.GetType()) is { } tag
            && catalog.TryGet(tag, out StepCatalog.StepTypeInfo info))
        {
            if (ByType.TryGetValue(tag, out TimeSpan limit))
            {
                own.Timeout = limit;
            }
            else if (info.Containers.Count > 0)
            {
                own.Timeout = Workflow;
            }
        }

        foreach ((System.Reflection.PropertyInfo property, ContainerKind kind) in ContainerDetection.Find(step.GetType()).Values)
        {
            object? value = property.GetValue(step);
            IEnumerable<IEnumerable<IStep>> lists = kind == ContainerKind.List
                ? value is IEnumerable<IStep> list ? [list] : []
                : value is IDictionary<string, List<IStep>> map ? map.Values : [];
            foreach (IEnumerable<IStep> children in lists)
            {
                foreach (IStep child in children)
                {
                    Visit(child, catalog);
                }
            }
        }
    }
}
