using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AITaskAgent.Agents;

/// <summary>When the coordinator asks the user to confirm a plan of the principal before running it.</summary>
public enum PlanConfirmation
{
    /// <summary>Never: a plan runs as soon as the principal calls <see cref="AgentToolNames.RunPlan"/>.</summary>
    Never,

    /// <summary>When the plan has more than one agent step (the default): a single step runs at once.</summary>
    MultiStep,

    /// <summary>Always, whatever the number of steps.</summary>
    Always
}

/// <summary>The kind of a step of a plan: the three step types a plan may have.</summary>
public enum AgentPlanStepKind
{
    /// <summary><c>AgentStep</c>: one agent and its task; it runs as a process of its own.</summary>
    Agent,

    /// <summary><c>GroupStep</c>: its steps in sequence.</summary>
    Group,

    /// <summary><c>ParallelStep</c>: its branches at the same time.</summary>
    Parallel
}

/// <summary>
/// One step of a plan, in the shape of a YAML workflow of the framework: an agent step (<see cref="Agent"/> and
/// <see cref="Task"/>), a <c>GroupStep</c> whose <see cref="Steps"/> run in sequence, or a <c>ParallelStep</c> whose
/// <see cref="Steps"/> (its branches) run at the same time.
/// </summary>
public sealed record AgentPlanStep
{
    /// <summary>The type name of an agent step, as a plan or a workflow writes it.</summary>
    public const string AgentStepType = "AgentStep";

    /// <summary>The type name of a sequence, as a plan or a workflow writes it.</summary>
    public const string GroupStepType = "GroupStep";

    /// <summary>The type name of a parallel block, as a plan or a workflow writes it.</summary>
    public const string ParallelStepType = "ParallelStep";

    /// <summary>What the step is.</summary>
    public AgentPlanStepKind Kind { get; init; }

    /// <summary>Its id, unique in the plan (given by the plan, or set by the coordinator).</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>The agent of an agent step, as the plan names it; null for the other kinds.</summary>
    public string? Agent { get; init; }

    /// <summary>The task of an agent step; null for the other kinds.</summary>
    public string? Task { get; init; }

    /// <summary>The process of an agent step (<c>p-N.M</c>, M its place among the agent steps of the plan); null for the other kinds.</summary>
    public string? ProcessId { get; init; }

    /// <summary>The steps of a group, or the branches of a parallel block, in order; empty for an agent step.</summary>
    public IReadOnlyList<AgentPlanStep> Steps { get; init; } = [];

    /// <summary>The type name of the step (<see cref="AgentStepType"/>, <see cref="GroupStepType"/>, <see cref="ParallelStepType"/>).</summary>
    public string TypeName => Kind switch
    {
        AgentPlanStepKind.Agent => AgentStepType,
        AgentPlanStepKind.Group => GroupStepType,
        _ => ParallelStepType
    };

    /// <summary>The agent steps under this one (itself, for an agent step), in the order of the plan.</summary>
    public IEnumerable<AgentPlanStep> AgentSteps() =>
        Kind == AgentPlanStepKind.Agent ? [this] : Steps.SelectMany(s => s.AgentSteps());

    /// <summary>This step and every step under it, in the order of the plan (each before its children).</summary>
    public IEnumerable<AgentPlanStep> All() => [this, .. Steps.SelectMany(s => s.All())];

    /// <summary>The step as JSON, in the shape of the plan (<c>type</c>, <c>id</c>, <c>agent</c>, <c>task</c>, <c>processId</c>, <c>steps</c> or <c>branches</c>).</summary>
    public JObject ToJson()
    {
        JObject json = new() { ["type"] = TypeName, ["id"] = Id };
        switch (Kind)
        {
            case AgentPlanStepKind.Agent:
                json["agent"] = Agent;
                json["task"] = Task;
                if (ProcessId != null)
                {
                    json["processId"] = ProcessId;
                }

                break;
            case AgentPlanStepKind.Group:
                json["steps"] = new JArray(Steps.Select(s => s.ToJson()));
                break;
            default:
                json["branches"] = new JArray(Steps.Select(s => s.ToJson()));
                break;
        }

        return json;
    }
}

/// <summary>A plan of the principal, as the coordinator runs it (or proposes it to the user).</summary>
/// <param name="ProcessId">The id of the plan's own process (<c>p-N</c>); its agent steps are <c>p-N.1</c>, <c>p-N.2</c>...</param>
/// <param name="Title">What the plan is for, as the principal wrote it (or the workflow's description).</param>
/// <param name="Root">The steps: a sequence whose children are the top-level steps of the plan.</param>
public sealed record AgentPlanInfo(string ProcessId, string Title, AgentPlanStep Root)
{
    /// <summary>The workflow it was loaded from (<see cref="AgentCoordinatorOptions.WorkflowsDirectory"/>), or null for a plan the principal wrote.</summary>
    public string? Workflow { get; init; }

    /// <summary>The brief every agent step receives before its own task, or null.</summary>
    public string? Brief { get; init; }

    /// <summary>The processes whose results the first steps receive as inputs; empty when none.</summary>
    public IReadOnlyList<string> Inputs { get; init; } = [];

    /// <summary>The plan as JSON (what the saved state of a flow keeps).</summary>
    internal JObject ToJson() => new()
    {
        ["processId"] = ProcessId,
        ["title"] = Title,
        ["workflow"] = Workflow,
        ["brief"] = Brief,
        ["inputs"] = new JArray(Inputs.Select(i => (JToken)i)),
        ["root"] = Root.ToJson()
    };

    /// <summary>A plan the saved state kept; null when it is not one.</summary>
    internal static AgentPlanInfo? FromJson(JToken? json)
    {
        if (json is not JObject saved || saved.Value<string>("processId") is not { } id
            || !AgentPlanParser.TryParseNode(saved["root"], "root", out AgentPlanStep? root, out _))
        {
            return null;
        }

        return new AgentPlanInfo(id, saved.Value<string>("title") ?? string.Empty, root!)
        {
            Workflow = saved.Value<string>("workflow"),
            Brief = saved.Value<string>("brief"),
            Inputs = [.. saved["inputs"]?.Values<string>().OfType<string>() ?? []]
        };
    }
}

/// <summary>
/// Reads a plan (the <c>steps</c> of <see cref="AgentToolNames.RunPlan"/>, or those of a YAML workflow) into
/// <see cref="AgentPlanStep"/>s, and refuses anything that is not an agent step, a <c>GroupStep</c> or a
/// <c>ParallelStep</c>: a plan never runs code nor any other step of the framework.
/// </summary>
internal static partial class AgentPlanParser
{
    /// <summary>Deepest nesting of groups and parallel blocks.</summary>
    public const int MaxDepth = 8;

    /// <summary>Most steps (of every kind) a plan may have.</summary>
    public const int MaxSteps = 60;

    private static readonly string[] AgentKeys = ["type", "id", "agent", "task", "description", "name", "processId"];
    private static readonly string[] GroupKeys = ["type", "id", "steps", "description", "name"];
    private static readonly string[] ParallelKeys = ["type", "id", "branches", "description", "name"];

    private sealed class PlanException(string message) : Exception(message);

    /// <summary>
    /// The top-level steps of a plan (a JSON array) as a sequence named <c>plan</c>, with an id for every step and the
    /// agent steps numbered (<see cref="AgentPlanStep.ProcessId"/> is set later, when the plan has its process).
    /// </summary>
    public static bool TryParseSteps(JToken? steps, out AgentPlanStep? root, out string? error)
    {
        root = null;
        error = null;
        try
        {
            if (steps is not JArray { Count: > 0 } items)
            {
                throw new PlanException("'steps' must be a non-empty array of steps.");
            }

            int count = 0;
            List<AgentPlanStep> parsed = [.. items.Select((s, i) => Parse(s, $"steps[{i}]", 1, ref count))];
            root = Identify(new AgentPlanStep { Kind = AgentPlanStepKind.Group, Id = "plan", Steps = parsed });
            return true;
        }
        catch (PlanException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>One node as the saved state or an event wrote it (ids and process ids kept).</summary>
    public static bool TryParseNode(JToken? node, string path, out AgentPlanStep? step, out string? error)
    {
        step = null;
        error = null;
        try
        {
            int count = 0;
            step = Parse(node, path, 0, ref count);
            return true;
        }
        catch (PlanException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>The plan with the process id of each agent step: <c>{planId}.{n}</c>, n its place among them (from 1).</summary>
    public static AgentPlanStep WithProcessIds(AgentPlanStep root, string planId)
    {
        int n = 0;
        return Number(root);

        AgentPlanStep Number(AgentPlanStep step) => step.Kind == AgentPlanStepKind.Agent
            ? step with { ProcessId = $"{planId}.{(++n).ToString(CultureInfo.InvariantCulture)}" }
            : step with { Steps = [.. step.Steps.Select(Number)] };
    }

    private static AgentPlanStep Parse(JToken? token, string path, int depth, ref int count)
    {
        if (token is not JObject node)
        {
            throw new PlanException($"{path}: a step must be an object.");
        }

        if (++count > MaxSteps)
        {
            throw new PlanException($"the plan has more than {MaxSteps} steps.");
        }

        if (depth > MaxDepth)
        {
            throw new PlanException($"{path}: groups and parallel blocks nest more than {MaxDepth} levels.");
        }

        string? type = node["type"] is { Type: not JTokenType.Null } t ? t.ToString().Trim() : null;
        AgentPlanStepKind kind = type switch
        {
            null when node.ContainsKey("steps") => AgentPlanStepKind.Group,
            null when node.ContainsKey("branches") => AgentPlanStepKind.Parallel,
            null when node.ContainsKey("agent") => AgentPlanStepKind.Agent,
            null => throw new PlanException($"{path}: the step has no 'type' (one of {AgentPlanStep.AgentStepType}, {AgentPlanStep.GroupStepType}, {AgentPlanStep.ParallelStepType})."),
            _ when Is(type, AgentPlanStep.AgentStepType, "agent") => AgentPlanStepKind.Agent,
            _ when Is(type, AgentPlanStep.GroupStepType, "group") => AgentPlanStepKind.Group,
            _ when Is(type, AgentPlanStep.ParallelStepType, "parallel") => AgentPlanStepKind.Parallel,
            _ => throw new PlanException(
                $"{path}: type '{type}' is not allowed in a plan. A plan has only {AgentPlanStep.AgentStepType} (an agent and its task), " +
                $"{AgentPlanStep.GroupStepType} (steps in sequence) and {AgentPlanStep.ParallelStepType} (branches at the same time).")
        };

        string[] allowed = kind switch
        {
            AgentPlanStepKind.Agent => AgentKeys,
            AgentPlanStepKind.Group => GroupKeys,
            _ => ParallelKeys
        };
        if (node.Properties().FirstOrDefault(p => !allowed.Contains(p.Name, StringComparer.Ordinal)) is { } unknown)
        {
            throw new PlanException($"{path}: '{unknown.Name}' is not a property of {Name(kind)}; it takes {string.Join(", ", allowed.Where(k => k is not ("processId" or "name" or "description")))}.");
        }

        string? id = node["id"] is { Type: not JTokenType.Null } rawId ? rawId.ToString().Trim() : null;
        if (id != null && !ValidId().IsMatch(id))
        {
            throw new PlanException($"{path}: id '{id}' is not valid: letters, digits, '-' and '_', up to 40, starting with a letter or a digit.");
        }

        switch (kind)
        {
            case AgentPlanStepKind.Agent:
                string agent = Text(node, "agent") ?? throw new PlanException($"{path}: an {AgentPlanStep.AgentStepType} needs 'agent' (the name of the agent).");
                string task = Text(node, "task") ?? throw new PlanException($"{path}: an {AgentPlanStep.AgentStepType} needs 'task' (what the agent must do).");
                return new AgentPlanStep { Kind = kind, Id = id ?? string.Empty, Agent = agent, Task = task, ProcessId = Text(node, "processId") };

            default:
                string key = kind == AgentPlanStepKind.Group ? "steps" : "branches";
                if (node[key] is not JArray { Count: > 0 } children)
                {
                    throw new PlanException($"{path}: a {Name(kind)} needs '{key}', a non-empty array of steps.");
                }

                List<AgentPlanStep> steps = [];
                for (int i = 0; i < children.Count; i++)
                {
                    steps.Add(Parse(children[i], $"{path}.{key}[{i}]", depth + 1, ref count));
                }

                return new AgentPlanStep { Kind = kind, Id = id ?? string.Empty, Steps = steps };
        }
    }

    /// <summary>
    /// Gives every step an id, unique in the plan: the one it has, or the name of its agent (an agent step) or
    /// <c>group-n</c> / <c>parallel-n</c>, with <c>-2</c>, <c>-3</c>... when taken. A repeated id of the plan is an error.
    /// </summary>
    private static AgentPlanStep Identify(AgentPlanStep root)
    {
        HashSet<string> taken = new(StringComparer.OrdinalIgnoreCase) { root.Id };
        foreach (AgentPlanStep step in root.All().Skip(1).Where(s => s.Id.Length > 0))
        {
            if (!taken.Add(step.Id))
            {
                throw new PlanException($"two steps of the plan have the id '{step.Id}'; ids must be unique.");
            }
        }

        int groups = 0;
        int parallels = 0;
        return Assign(root);

        AgentPlanStep Assign(AgentPlanStep step)
        {
            string id = step.Id;
            if (id.Length == 0)
            {
                string stem = step.Kind switch
                {
                    AgentPlanStepKind.Agent => Stem(step.Agent!),
                    AgentPlanStepKind.Group => $"group-{++groups}",
                    _ => $"parallel-{++parallels}"
                };
                id = stem;
                for (int n = 2; !taken.Add(id); n++)
                {
                    id = $"{stem}-{n}";
                }
            }

            return step with { Id = id, Steps = [.. step.Steps.Select(Assign)] };
        }
    }

    private static string Stem(string agent)
    {
        string stem = new([.. agent.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        stem = stem.Trim('-');
        return stem.Length == 0 ? "step" : stem.Length <= 30 ? stem : stem[..30];
    }

    private static bool Is(string type, string name, string alias) =>
        string.Equals(type, name, StringComparison.OrdinalIgnoreCase) || string.Equals(type, alias, StringComparison.OrdinalIgnoreCase);

    private static string Name(AgentPlanStepKind kind) => kind switch
    {
        AgentPlanStepKind.Agent => AgentPlanStep.AgentStepType,
        AgentPlanStepKind.Group => AgentPlanStep.GroupStepType,
        _ => AgentPlanStep.ParallelStepType
    };

    private static string? Text(JObject node, string key) =>
        node[key] is { Type: JTokenType.String } value && !string.IsNullOrWhiteSpace(value.ToString()) ? value.ToString().Trim() : null;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidId();
}

/// <summary>The live part of a plan's process: what it runs and, once a step failed, which one and why.</summary>
internal sealed class PlanRun(AgentPlanInfo info)
{
    private readonly Dictionary<string, int> _order = info.Root.All()
        .Select((s, i) => (Name: StepName(s), Index: i))
        .ToDictionary(x => x.Name, x => x.Index, StringComparer.Ordinal);

    public AgentPlanInfo Info { get; } = info;

    /// <summary>The first step that failed (its id), the process it ran, if any, and why; null while none did. Under the session's lock.</summary>
    public (string StepId, string? ProcessId, string Reason)? Failure { get; set; }

    /// <summary>The name of the framework step a plan step runs as: an agent step by its process id, a group or a parallel block by its id.</summary>
    public static string StepName(AgentPlanStep step) => step.Kind == AgentPlanStepKind.Agent ? step.ProcessId ?? step.Id : step.Id;

    /// <summary>The place of a framework step in the plan, to read the branches of a parallel block in the plan's order.</summary>
    public int OrderOf(string stepName) => _order.TryGetValue(stepName, out int index) ? index : int.MaxValue;

    /// <summary>
    /// The processes whose results a step receives: what the step before it produced, as the framework hands it on. The
    /// output of an agent step (and the plan's own input) is a <c>StepResult&lt;string&gt;</c> with the ids, one per
    /// line; that of a parallel block is a <see cref="ParallelResult"/>, read branch by branch in the plan's order.
    /// </summary>
    public List<string> InputIds(IStepResult input) => input switch
    {
        ParallelResult parallel => [.. parallel.Value.OrderBy(kv => OrderOf(kv.Key)).SelectMany(kv => InputIds(kv.Value)).Distinct(StringComparer.Ordinal)],
        { HasError: false, Value: string ids } => [.. ids.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
        _ => []
    };
}

/// <summary>
/// An agent step of a plan as the framework runs it: inside a real <see cref="GroupStep"/> or <see cref="ParallelStep"/>,
/// it starts (or, for a restored plan, finds) the process of its step, waits until that process ends and returns its
/// id, which the framework hands on to the next step as its input.
/// </summary>
internal sealed class PlanAgentStep : StepBase
{
    private readonly AgentSession _session;
    private readonly AgentProcess _plan;
    private readonly AgentPlanStep _step;

    public PlanAgentStep(AgentSession session, AgentProcess plan, AgentPlanStep step)
        : base(PlanRun.StepName(step), typeof(IStepResult), typeof(StepResult<string>))
    {
        _session = session;
        _plan = plan;
        _step = step;
        MaxRetries = 1;

        // It lasts as long as its process, which may wait for the user.
        Timeout = System.Threading.Timeout.InfiniteTimeSpan;
    }

    protected override Task<IStepResult> ExecuteAsync(
        IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken) =>
        _session.RunPlanStepAsync(_plan, _step, this, input, cancellationToken);
}
