using AITaskAgent.Agents.Tools;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Commands;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Agents;

/// <summary>
/// A step that lets a principal LLM step launch sub-agents as background workers inside one pipeline run, be
/// re-activated as they finish, receive user messages while they work, and answer their questions.
/// </summary>
/// <remarks>
/// <para>
/// <b>Loop.</b> Activation 1 runs the principal with the step's input. When a principal turn ends and nothing is running,
/// nobody waits for an answer (no process, and the principal has no question to the user open) and the mailbox is
/// empty, the principal's last result is the step's result: that is
/// the end of the flow. Otherwise the coordinator waits asynchronously on its mailbox, drains it and, when there is
/// something for the principal, runs it again with one input carrying all of it (user messages first). It is not a
/// <c>LoopStep</c> and does not use <c>NextSteps</c>: every activation, of the principal and of each worker, runs through
/// the pipeline runtime (middlewares apply) under a path of its own (<c>{Coordinator}/principal/{n}</c>,
/// <c>{Coordinator}/{processId}/{n}</c>), since a repeated path would return the cached result instead of executing.
/// </para>
/// <para>
/// <b>Sub-agents are tools.</b> Each catalog agent the principal may launch (not
/// <see cref="AgentCatalogEntry.DisableModelInvocation"/>) is a tool of the principal (<see cref="AgentToolNames.ForAgent"/>)
/// that starts a worker and returns at once with the process id; the principal also gets
/// <see cref="AgentToolNames.ReadResults"/>, <see cref="AgentToolNames.ListAgents"/>, <see cref="AgentToolNames.SendMessage"/>,
/// <see cref="AgentToolNames.Cancel"/>, <see cref="AgentToolNames.AnswerQuestion"/>, <see cref="AgentToolNames.RunPlan"/>,
/// <see cref="AgentToolNames.LaunchAgent"/> when <see cref="AgentCoordinatorOptions.Creation"/> is set and, when its step answers with plain
/// text, its own <see cref="AgentToolNames.AskUser"/> (<see cref="CoordinatorAskUserTool"/>) and <see cref="AgentToolNames.PresentResult"/>.
/// The question tool ends the principal's turn,
/// nothing is suspended, the flow waits while the question is open and the next user message answers it. A worker runs the agent's step on a
/// branch clone of this step's context with a conversation of its own, kept by the session across the process's
/// activations. Every tool of an agent is wrapped in <see cref="AgentInboxToolDecorator"/>, and agents whose step answers
/// with plain text (a string result, such as <c>LlmStringStepResult</c>) get <see cref="AgentToolNames.AskUser"/> and
/// <see cref="AgentToolNames.AskCoordinator"/>, which end their turn. An agent with a typed output does not get them:
/// asking ends the turn with the tool's text as its answer, which a typed output cannot parse.
/// The tools are added to the steps' <c>Tools</c> by the constructor (a new list each time, so a list shared with the
/// role is not changed); tools assigned to those steps afterwards replace them. A principal step belongs to one
/// coordinator (the constructor refuses one that already carries another's tools); an agent step may be shared.
/// </para>
/// <para>
/// <b>What agents cannot use.</b> The native input requests of the framework: a <c>SuspendTool</c> (refused by the
/// constructor) and the tag-based request (<c>RequestUserInputTagHandler</c>, not detected): both leave a run-level
/// suspension request that a worker cannot honour and that the principal's next activation would take as its own.
/// Agents ask with <see cref="AgentToolNames.AskUser"/> and <see cref="AgentToolNames.AskCoordinator"/>.
/// </para>
/// <para>
/// <b>Messages to a running agent</b> are delivered at least once: a message appended to a tool result in a turn that is
/// then cut or fails goes back to the inbox. With tool-result retention on the agent, the cut turn's tool traffic keeps
/// the block too, so the agent may read the message twice. A message delivered just before a provider fallback in the
/// middle of a turn can be lost: the fallback rewinds the conversation, and if the new round ends normally the message
/// counts as read. With
/// <c>ToolResultRetention.Summarize</c> on an agent, its tools keep their own summaries (the inbox decorator forwards them).
/// </para>
/// <para>
/// <b>Prompts.</b> The principal and the agents receive their inputs as <c>StepResult&lt;string&gt;</c> (from activation 2
/// on for the principal): their prompts must render the input (for a <c>TemplateLlmStep</c>, <c>{{ input }}</c>).
/// </para>
/// <para>
/// <b>Conversation and retention.</b> The principal runs on the run's conversation. <see cref="BaseLlmStep"/> compacts
/// each turn to a user/assistant pair and keeps the tool traffic only as its <c>ToolResultRetention</c> says; the
/// coordinator does not change it. With retention on, the principal remembers the process ids it launched across
/// activations; without it, it still has them, because every completion message names the process, its agent and its
/// task by itself.
/// </para>
/// <para>
/// <b>Suspension.</b> The native suspension is not used for agents (it is per run and refused inside branches). If the
/// principal itself returns a suspension: with nothing running or waiting it is returned as is; otherwise a warning is
/// logged, the principal is not activated again, the workers finish and then it is returned. Resuming the run resumes
/// the principal's suspended turn (the coordinator reuses the execution id and activation number of the suspended
/// path), but the sub-agent processes of the suspended execution are gone: they live in memory only, and a process id
/// from before the suspension is unknown to the resumed coordinator. A <i>pause</i> is not resumed: when a suspension
/// request inside the coordinator is not taken by the principal and the run pauses after the step, resuming re-runs the
/// coordinator from scratch.
/// </para>
/// <para>
/// <b>Paths.</b> Every path part carries an id of the execution, so running the same context again (after a failure)
/// never returns the previous execution's cached activations.
/// </para>
/// <para>
/// <b>Timeouts.</b> The step lasts as long as the whole flow, so its <see cref="StepBase.Timeout"/> is infinite unless
/// the host sets one: the coordinator bounds its own wait with <see cref="AgentCoordinatorOptions.IdleTimeout"/>. The
/// run's timeout is the host's (the pipeline always applies one): give the run one longer than the flow may last.
/// Each principal and worker activation is a step execution of its own and gets the per-step timeout of its
/// step. A question to the user waits as long as the coordinator step may run, unless
/// <see cref="AgentCoordinatorOptions.UserQuestionTimeout"/> is set. When the run is cancelled or times out, or on
/// any other exit, the coordinator cancels every worker and awaits it before returning: no worker outlives the step.
/// </para>
/// <para>
/// <b>A finite timeout of the step is a controlled close.</b> When the host gives the step a finite
/// <see cref="StepBase.Timeout"/> and it expires, the step is not cut: the timeout middleware calls
/// <see cref="OnTimeoutAsync"/> first, and the coordinator drains. It stops activating the principal and starting
/// work, waits for the activation of the principal and the workers that are running (each bounded by the timeout of
/// its own step), and then closes the flow keeping its whole state, as the idle timeout does: the run ends suspended
/// (<see cref="RestSuspendMarker"/>, with <see cref="AgentCloseReason.StepTimeout"/> in its snapshot) and resumable.
/// The step cannot know the run's limit, so the host has to leave room for the drain: a step timeout no longer than
/// the run's timeout minus the longest step timeout among the principal and the agents. If the run's token is
/// cancelled during the drain, everything is cut as before.
/// </para>
/// <para>
/// <b>Rest, saved state and resuming.</b> With <see cref="AgentCoordinatorOptions.IdleTimeout"/>, a flow that only waits
/// for the user for that long is closed by the coordinator itself: it stops taking messages, and the step returns a
/// suspended result (<see cref="RestSuspendMarker"/>), so the pipeline saves the run in the registered
/// <c>IPipelineContextStorage</c> as it does with any suspension. The state of the flow (processes, the conversation of
/// each agent, open questions, what is pending for the principal, counters) travels in the context's metadata as JSON;
/// the principal's conversation is the context's. Resuming that context with the pipeline restores the session with
/// the same flow id and process ids and goes on: the response the run is resumed with is a user message (a text) or
/// the answer to a question of a sub-agent (<see cref="AgentQuestionAnswer"/>). The state is in the context and not
/// in what <see cref="SaveStateAsync"/> returns because that method gets no context and one coordinator step may run
/// several flows at once: it returns the header that says which format the context carries, and
/// <see cref="RestoreStateAsync"/> checks it before the step runs again. While a question of the principal is open
/// the coordinator also keeps the flow saved under the same key, without ending the run, and deletes that save when
/// the question is closed or the flow ends; it is there for the controlled close and resume, not as a way to recover
/// from a crash.
/// </para>
/// <para>
/// <b>Host access.</b> Once the coordinator has decided the flow is over, user messages and answers are refused
/// (<c>false</c>) rather than accepted and never read. While it runs, the session is registered by flow id (<see cref="PipelineContext.CorrelationId"/>)
/// in <see cref="AgentFlowRegistry"/> when that service is registered (<c>AddAgentCoordination()</c>), and is always
/// reachable in process with <see cref="AgentSession.TryGet"/> and the run's context (not with the context of an agent). Two coordinators running at the
/// same time in one run share the flow id; only the first is registered.
/// </para>
/// </remarks>
public sealed class AgentCoordinatorStep : StepBase
{
    /// <summary>Creates the coordinator and adds its tools to the principal and to the agents.</summary>
    /// <param name="name">Step name.</param>
    /// <param name="principal">The principal LLM step.</param>
    /// <param name="agents">The agent catalog; names and tool names must be unique.</param>
    /// <param name="options">Limits and policies; the defaults when null.</param>
    /// <exception cref="ArgumentNullException"><paramref name="principal"/> or <paramref name="agents"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The catalog is empty, two agents map to the same tool name, the principal is also an agent of the catalog, the principal
    /// already belongs to another coordinator, a step already has a tool with the name of one the coordinator adds, an agent
    /// carries a <see cref="SuspendTool"/>, or the creation options or shared tools are not valid.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A limit of <paramref name="options"/> is less than 1, or a timeout of it is not positive.
    /// </exception>
    public AgentCoordinatorStep(string name, BaseLlmStep principal, IEnumerable<AgentCatalogEntry> agents, AgentCoordinatorOptions? options = null)
        : base(name, typeof(IStepResult), typeof(IStepResult))
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(agents);

        Principal = principal;
        Options = options ?? new AgentCoordinatorOptions();
        MaxRetries = 1;
        Prompts = AgentPromptProvider.Load(Options.PromptsDirectory);
        SharedTools = CheckSharedTools(Options.SharedTools);
        SharedSkills = [.. (Options.SharedSkills ?? []).Where(s => s != null && s.DisableModelInvocation != true).DistinctBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(AsAgentSkill)];

        // The step lasts as long as the flow and bounds its own wait (IdleTimeout); a host may still set a finite one.
        Timeout = System.Threading.Timeout.InfiniteTimeSpan;

        List<AgentCatalogEntry> catalog = [.. agents];
        if (Options.Creation is { } creation)
        {
            Creator = SetUpCreation(creation);
            if (Creator != null)
            {
                catalog.Add(Creator);
            }
        }

        Agents = catalog;
        BuiltInEntries = BuildBuiltInEntries();
        CatalogAgentEntries = [.. catalog.Where(a => !ReferenceEquals(a, Creator)).Select(AgentEntry).OfType<SlashEntry>()];
        DisabledCommands = new HashSet<string>(Options.DisabledCommands ?? new HashSet<string>(), StringComparer.Ordinal);

        // The process of a plan has a definition of its own, never run: a plan is not an agent of the catalog.
        PlanEntry = new AgentCatalogEntry(Events.AgentPlanEvents.PlanAgentName, "A plan of agent steps the coordinator runs.", principal);
        PlanConfirmation = CanAsk(principal) ? Options.PlanConfirmation : PlanConfirmation.Never;

        // A created agent's step is named as the agent: it must not take the name of a step of this coordinator.
        ReservedAgentNames = new HashSet<string>(
            [name, principal.Name, CreatorStepName, Events.AgentPlanEvents.PlanAgentName, .. catalog.Select(a => a.Step.Name)],
            StringComparer.OrdinalIgnoreCase);

        if (Agents.Count == 0)
        {
            throw new ArgumentException("The coordinator needs at least one agent.", nameof(agents));
        }

        if (Agents.GroupBy(a => a.ToolName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
        {
            throw new ArgumentException($"Two agents map to the tool name '{duplicate.Key}'; agent names must be unique.", nameof(agents));
        }

        if (Agents.Any(a => ReferenceEquals(a.Step, principal)))
        {
            throw new ArgumentException("The principal step cannot also be an agent of its own catalog.", nameof(agents));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(Options.MaxConcurrentAgents, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(Options.MaxTotalAgents, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(Options.MaxPrincipalActivations, 1, nameof(options));
        if (Options.UserQuestionTimeout is { } questionTimeout && questionTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), questionTimeout,
                "UserQuestionTimeout must be positive; leave it null for no timeout of its own.");
        }

        if (Options.IdleTimeout is { } idleTimeout && idleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), idleTimeout,
                "IdleTimeout must be positive; leave it null so the coordinator never closes by itself.");
        }

        if (Options.MaxInputCharacters is { } maxInputs)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxInputs, 1, nameof(options));
        }

        InstallPrincipalTools();
        foreach (BaseLlmStep step in Agents.Select(a => a.Step).Distinct())
        {
            // The agent creator designs agents: the tools and skills shared by the agents that do the work are not its.
            bool creator = Creator != null && ReferenceEquals(step, Creator.Step);
            InstallAgentTools(step, creator ? [] : SharedTools, creator ? [] : SharedSkills);
        }
    }

    /// <summary>
    /// A coordinator over the agents of <paramref name="catalog"/>: the one called <paramref name="principal"/> is its
    /// principal (its <c>mode</c> must be <c>primary</c> or <c>all</c>), and every other agent whose mode is
    /// <c>subagent</c> or <c>all</c> is a sub-agent of its catalog, with its <c>user-invocable</c> and
    /// <c>disable-model-invocation</c> (<see cref="AgentCatalogEntry.UserInvocable"/>,
    /// <see cref="AgentCatalogEntry.DisableModelInvocation"/>). Each one runs on a <see cref="VerbatimInputLlmStep"/>
    /// named as the agent, on the <see cref="AITaskAgent.LLM.Configuration.LlmAgent"/> the catalog builds with <paramref name="resolution"/>; the
    /// catalog's common tools and skills join <see cref="AgentCoordinatorOptions.SharedTools"/> and
    /// <see cref="AgentCoordinatorOptions.SharedSkills"/> (every sub-agent gets them, the principal does not).
    /// </summary>
    /// <param name="name">Step name of the coordinator.</param>
    /// <param name="catalog">The agents.</param>
    /// <param name="principal">Name of the principal in the catalog.</param>
    /// <param name="resolution">How the names of the definitions resolve (profiles, tools, skills).</param>
    /// <param name="options">Limits and policies; the defaults when null.</param>
    /// <param name="configure">Called for each step built (the principal's too) before the coordinator takes it: limits, hooks, a system prompt of the step.</param>
    /// <exception cref="ArgumentException">There is no agent <paramref name="principal"/>, or its mode is <c>subagent</c>, or no sub-agent is left.</exception>
    /// <exception cref="InvalidOperationException">An agent does not resolve; the message lists what.</exception>
    public static AgentCoordinatorStep FromCatalog(
        string name, AgentCatalog catalog, string principal, AgentResolution resolution,
        AgentCoordinatorOptions? options = null, Action<AgentSpecification, VerbatimInputLlmStep>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(resolution);
        AgentSpecification main = catalog.Find(principal)
            ?? throw new ArgumentException($"The catalog has no agent '{principal}' to be the principal. Agents: {string.Join(", ", catalog.Agents.Select(a => a.Name))}.", nameof(principal));
        if (main.Mode == AgentMode.Subagent)
        {
            throw new ArgumentException($"Agent '{main.Name}' has mode subagent: it cannot be the principal of a coordinator. Give it mode primary or all.", nameof(principal));
        }

        VerbatimInputLlmStep principalStep = new(main.Name, AgentCatalog.Build(main, resolution));
        configure?.Invoke(main, principalStep);

        List<AgentCatalogEntry> entries = [];
        foreach (AgentSpecification agent in catalog.Agents.Where(a => !ReferenceEquals(a, main) && a.Mode != AgentMode.Primary))
        {
            VerbatimInputLlmStep step = new(agent.Name, AgentCatalog.Build(agent, resolution));
            configure?.Invoke(agent, step);
            entries.Add(new AgentCatalogEntry(agent.Name, agent.Description, step)
            {
                UserInvocable = agent.UserInvocable,
                DisableModelInvocation = agent.DisableModelInvocation
            });
        }

        AgentCoordinatorOptions merged = options ?? new AgentCoordinatorOptions();
        merged = merged with
        {
            SharedTools = [.. merged.SharedTools, .. catalog.ResolveCommonTools(resolution)],
            SharedSkills = [.. merged.SharedSkills, .. catalog.ResolveCommonSkills(resolution)]
        };
        return new AgentCoordinatorStep(name, principalStep, entries, merged);
    }

    /// <summary>The principal LLM step.</summary>
    public BaseLlmStep Principal { get; }

    /// <summary>The agent catalog.</summary>
    public IReadOnlyList<AgentCatalogEntry> Agents { get; }

    /// <summary>Limits and policies.</summary>
    public AgentCoordinatorOptions Options { get; }

    /// <summary>The agent creator of the catalog (also in <see cref="Agents"/>), or null when there is none.</summary>
    public AgentCatalogEntry? Creator { get; }

    /// <summary>
    /// The tools every sub-agent gets besides its own (<see cref="AgentCoordinatorOptions.SharedTools"/>), the first of
    /// each name.
    /// </summary>
    public IReadOnlyList<ITool> SharedTools { get; }

    /// <summary>
    /// The texts this coordinator sends to models: the package's templates with those of
    /// <see cref="AgentCoordinatorOptions.PromptsDirectory"/> in their place.
    /// </summary>
    public AgentPromptProvider Prompts { get; }

    /// <summary>
    /// The skills every sub-agent gets besides its own (<see cref="AgentCoordinatorOptions.SharedSkills"/>), the first of
    /// each name, as the agents get them: offered as auto skills.
    /// </summary>
    public IReadOnlyList<SkillDefinition> SharedSkills { get; }

    /// <summary>
    /// What an agent step has of its own, as the principal reads it in the description of its launch tool and in
    /// <see cref="AgentToolNames.ListAgents"/>: the names of its tools and skills, without the question tools the
    /// coordinator adds and without the shared ones (listed once for all agents).
    /// </summary>
    internal (IReadOnlyList<string> Tools, IReadOnlyList<string> Skills) CapabilitiesOf(BaseLlmStep step)
    {
        HashSet<string> sharedTools = new(SharedTools.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        HashSet<string> sharedSkills = new(SharedSkills.Select(k => k.Name), StringComparer.OrdinalIgnoreCase);
        return (
            [.. step.EffectiveTools.Where(t => t is not AgentAskToolBase).Select(t => t.Name).Where(n => !sharedTools.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase)],
            [.. step.EffectiveSkills.Select(k => k.Name).Where(n => !sharedSkills.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>The capabilities of an agent as one sentence of a description: its own tools and skills, and whether the shared ones go with them.</summary>
    internal string CapabilitiesText(IReadOnlyList<string> tools, IReadOnlyList<string> skills)
    {
        string own = (tools.Count, skills.Count) switch
        {
            (0, 0) => "It has no tools or skills of its own",
            (_, 0) => $"Its tools: {string.Join(", ", tools)}",
            (0, _) => $"Its skills: {string.Join(", ", skills)}",
            _ => $"Its tools: {string.Join(", ", tools)}; its skills: {string.Join(", ", skills)}"
        };
        return own + (SharedTools.Count + SharedSkills.Count > 0 ? ", besides those every agent has (see " + AgentToolNames.ListAgents + ")." : ".");
    }

    /// <summary>
    /// When the user confirms a plan before it runs: <see cref="AgentCoordinatorOptions.PlanConfirmation"/>, or
    /// <see cref="PlanConfirmation.Never"/> for a principal that cannot ask (its step does not answer with plain text).
    /// </summary>
    internal PlanConfirmation PlanConfirmation { get; }

    /// <summary>Whether a plan of <paramref name="agentSteps"/> agent steps is proposed to the user before it runs.</summary>
    internal bool PlanConfirmationFor(int agentSteps) => PlanConfirmation switch
    {
        PlanConfirmation.Always => true,
        PlanConfirmation.MultiStep => agentSteps > 1,
        _ => false
    };

    /// <summary>The definition of a plan's own process (never run).</summary>
    internal AgentCatalogEntry PlanEntry { get; }

    private readonly Lock _workflowGate = new();
    private IReadOnlyList<AgentWorkflow>? _workflows;
    private List<string> _workflowWarnings = [];
    private bool _workflowWarned;
    private int _promptsWarned;

    /// <summary>The logger of this step, for the warnings of the workflows read before any flow ran.</summary>
    internal ILogger WorkflowLogger => Logger;

    /// <summary>
    /// The workflows of <see cref="AgentCoordinatorOptions.WorkflowsDirectory"/>, read once; none without it. What was
    /// left out (a file that is not valid, a missing directory) is logged once, to the first real logger that asks.
    /// </summary>
    internal IReadOnlyList<AgentWorkflow> GetWorkflows(ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(Options.WorkflowsDirectory))
        {
            return [];
        }

        List<string> warnings = [];
        IReadOnlyList<AgentWorkflow> workflows;
        lock (_workflowGate)
        {
            if (_workflows == null)
            {
                _workflows = AgentWorkflowLoader.Load(Options.WorkflowsDirectory, _workflowWarnings.Add);
            }

            workflows = _workflows;
            if (!_workflowWarned && logger is not Microsoft.Extensions.Logging.Abstractions.NullLogger)
            {
                _workflowWarned = true;
                warnings = _workflowWarnings;
                _workflowWarnings = [];
            }
        }

        foreach (string warning in warnings)
        {
            logger.LogWarning("Coordinator {Step}: {Warning}", Name, warning);
        }

        return workflows;
    }

    /// <summary>The library instance given in the creation options; null leaves it to the folder of the options or to the run's services.</summary>
    internal IAgentLibrary? Library { get; private set; }

    /// <summary>Where the conversations keep their agents when neither the options nor the services give a registry.</summary>
    internal InMemoryConversationAgentRegistry OwnConversationAgents { get; } = new();

    /// <summary>The commands the coordinator answers by itself, as the <c>/</c> space lists them.</summary>
    internal IReadOnlyList<SlashEntry> BuiltInEntries { get; }

    /// <summary>
    /// The agents of the catalog in the <c>/</c> space (<c>/name task</c>): all but the agent creator (<c>/create-agent</c>
    /// is its way in) and those whose name is not a valid <c>/</c> name; those the user may not launch carry
    /// <see cref="SlashEntry.UserInvocable"/> false, so that their name is refused with that reason.
    /// </summary>
    internal IReadOnlyList<SlashEntry> CatalogAgentEntries { get; }

    /// <summary>The names of <see cref="AgentCoordinatorOptions.DisabledCommands"/>.</summary>
    internal IReadOnlySet<string> DisabledCommands { get; }

    /// <summary>The <c>/</c> entry of an agent (<c>/name &lt;task&gt;</c>), or null when its name cannot be typed after a <c>/</c>.</summary>
    internal static SlashEntry? AgentEntry(AgentCatalogEntry agent) => AgentEntry(agent.Name, agent.Description, agent.UserInvocable, agent.Origin);

    /// <inheritdoc cref="AgentEntry(AgentCatalogEntry)"/>
    internal static SlashEntry? AgentEntry(string name, string description, bool userInvocable, AgentOrigin origin) =>
        SlashInput.IsValidName(name)
            ? new SlashEntry(SlashEntryKind.Agent, name, description, $"/{name} <task>") { UserInvocable = userInvocable, Group = OriginGroup(origin) }
            : null;

    /// <summary>
    /// The <see cref="SlashEntry.Group"/> of an agent's entry: where it comes from, <c>catalog</c>, <c>conversation</c> or
    /// <c>library</c>.
    /// </summary>
    public static string OriginGroup(AgentOrigin origin) => origin switch
    {
        AgentOrigin.Conversation => "conversation",
        AgentOrigin.Library => "library",
        _ => "catalog"
    };

    /// <summary>Names a created agent cannot have (case-insensitive): the coordinator, its principal and the steps of its catalog.</summary>
    internal IReadOnlySet<string> ReservedAgentNames { get; }

    /// <summary>
    /// The <c>/</c> space of the flows of this coordinator, as a host shows it in a menu: the commands of the host
    /// (<see cref="ICommandRegistry"/> of <paramref name="services"/>), those the coordinator answers by itself
    /// (<see cref="AgentCommandNames"/>), the skills (<see cref="ISkillRegistry"/>) and the agents of its catalog
    /// (<see cref="SlashEntryKind.Agent"/>: <c>/name task</c> launches one), sorted by name; only what the user can call
    /// (<see cref="SlashEntry.UserInvocable"/>, <see cref="AgentCoordinatorOptions.DisabledCommands"/>). A command of the host wins
    /// over a built-in one of the same name, a command over a skill and a skill over an agent. The agents created in a
    /// conversation or kept in the library are only known to a flow: <see cref="AgentSession.GetSlashEntries"/> lists them.
    /// </summary>
    public IReadOnlyList<SlashEntry> GetSlashEntries(IServiceProvider? services = null) => SlashSpace(services).GetEntries();

    /// <summary>
    /// The <c>/</c> space over the host's commands, the built-in ones, the host's skills and the agents, in that order of
    /// precedence: <paramref name="agents"/>, or the agents of the catalog when null.
    /// </summary>
    internal SlashCatalog SlashSpace(IServiceProvider? services, ISlashEntryProvider? agents = null)
    {
        List<ISlashEntryProvider> providers = [];
        if (services?.GetService(typeof(ICommandRegistry)) is ICommandRegistry commands)
        {
            providers.Add(DisabledCommands.Count == 0 ? commands : new DisablingSlashEntries(commands, DisabledCommands));
        }

        providers.Add(new DisablingSlashEntries(new BuiltInSlashEntries(BuiltInEntries), DisabledCommands));
        if (services?.GetService(typeof(ISkillRegistry)) is ISkillRegistry skills)
        {
            providers.Add(skills);
        }

        providers.Add(agents ?? new BuiltInSlashEntries(CatalogAgentEntries));
        return new SlashCatalog(providers);
    }

    private sealed class BuiltInSlashEntries(IReadOnlyList<SlashEntry> entries) : ISlashEntryProvider
    {
        public IReadOnlyList<SlashEntry> GetSlashEntries() => entries;
    }

    /// <summary>The commands of <paramref name="inner"/> named in <paramref name="disabled"/>, as entries the user cannot call.</summary>
    private sealed class DisablingSlashEntries(ISlashEntryProvider inner, IReadOnlySet<string> disabled) : ISlashEntryProvider
    {
        public IReadOnlyList<SlashEntry> GetSlashEntries() =>
            disabled.Count == 0
                ? inner.GetSlashEntries()
                : [.. inner.GetSlashEntries().Select(e => e.Kind == SlashEntryKind.Command && disabled.Contains(e.Name) ? e with { UserInvocable = false } : e)];
    }

    private IReadOnlyList<SlashEntry> BuildBuiltInEntries()
    {
        List<SlashEntry> entries =
        [
            new(SlashEntryKind.Command, AgentCommandNames.Help, "Lists the commands, skills and agents you can call with /."),
            new(SlashEntryKind.Command, AgentCommandNames.Cancel, "Cancels a process of the agents (its id, as p-2).", $"/{AgentCommandNames.Cancel} <process id>")
        ];
        if (Options.Creation != null)
        {
            entries.Add(new(SlashEntryKind.Command, AgentCommandNames.Agents, "Lists the agents: of the catalog, of this conversation and of the library."));
            entries.Add(new(SlashEntryKind.Command, AgentCommandNames.DeleteAgent, "Removes an agent from the library.", $"/{AgentCommandNames.DeleteAgent} <name>"));
            entries.Add(new(SlashEntryKind.Command, AgentCommandNames.SaveAgent, "Keeps an agent of this conversation in the library.", $"/{AgentCommandNames.SaveAgent} <name>"));
            if (Creator != null)
            {
                entries.Add(new(SlashEntryKind.Command, AgentCommandNames.CreateAgent, "Creates an agent from a description and keeps it in the library.", $"/{AgentCommandNames.CreateAgent} <what the agent should do>"));
            }
        }

        return [.. entries.OrderBy(e => e.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Checks the creation options, sets up the library they name and builds the agent creator, when they give its
    /// agent: an agent of the catalog whose tools are <see cref="AgentToolNames.ListModels"/> and
    /// <see cref="AgentToolNames.DefineAgent"/>.
    /// </summary>
    private AgentCatalogEntry? SetUpCreation(AgentCreationOptions creation)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(creation.AgentMaxToolIterations, 1, "options");
        if (creation.MaxConversationAgents is { } max)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(max, 1, "options");
        }

        if (creation.AgentTimeout is { } agentTimeout && agentTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException("options", agentTimeout, "AgentCreationOptions.AgentTimeout must be positive; leave it null for the step's default.");
        }

        if (creation.Tools.FirstOrDefault(t => t is SuspendTool || AgentToolNames.IsReservedForAgents(t.Name)) is { } refused)
        {
            throw new ArgumentException(
                $"The tool '{refused.Name}' cannot be granted to created agents: " +
                (refused is SuspendTool ? "it suspends the run natively, which an agent cannot do." : "the coordinator adds a tool of that name to every agent."),
                "options");
        }

        // A library given as a folder is opened by each session, with the logger of the run.
        Library = creation.Library;
        if (creation.CreatorAgent is not { } creator)
        {
            return null;
        }

        if (!SlashInput.IsValidName(creation.CreatorName))
        {
            throw new ArgumentException($"'{creation.CreatorName}' is not a valid name for the agent creator: use lowercase letters, digits and single hyphens.", "options");
        }

        // Its system prompt: the agent's (who it is), then how to design an agent (the options' or the built-in ones).
        string instructions = creation.CreatorInstructions ?? Prompts.Get(AgentPromptNames.Creator);
        VerbatimInputLlmStep step = new(CreatorStepName, creator, instructions)
        {
            MaxToolIterations = creation.AgentMaxToolIterations,
            Tools = [new ListModelsTool(), new DefineAgentTool()]
        };
        if (creation.AgentTimeout is { } timeout)
        {
            step.Timeout = timeout;
        }

        return new AgentCatalogEntry(creation.CreatorName, CreatorDescription, step);
    }

    /// <summary>The step name of the agent creator.</summary>
    public const string CreatorStepName = "AgentCreator";

    private const string CreatorDescription =
        "Creates a new agent for this conversation from a description of what it should do (its instructions, model, tools and skills, " +
        "among those allowed). Use it when the user asks for an agent the catalog does not have, or a task needs a specialist that does not exist. " +
        "Its result names the new agent; launch it with " + AgentToolNames.LaunchAgent + ".";

    /// <summary>
    /// The <c>SuspendInfo</c> of the result of a flow the coordinator closed keeping its state: at rest
    /// (<see cref="AgentCoordinatorOptions.IdleTimeout"/>) or because the step's own timeout expired. The run is
    /// suspended, saved by the pipeline and resumable; <see cref="AgentFlowSnapshot.CloseReason"/> of
    /// <see cref="GetRestSnapshot"/> says which of the two it was.
    /// </summary>
    public const string RestSuspendMarker = "agent-coordinator-rest";

    /// <summary>The principal and the agents are LLM steps: they need the conversation of an <see cref="LlmPipelineContext"/>.</summary>
    public override Type? RequiredContext => typeof(LlmPipelineContext);

    /// <summary>For tests: called when the idle timeout has expired, before the close is decided under the session's lock.</summary>
    internal Action<AgentSession>? IdleExpired { get; set; }

    /// <summary>For tests: called when the step's timeout has expired and the session has started to drain, before the wait for its end.</summary>
    internal Action<AgentSession>? TimeoutExpired { get; set; }

    /// <summary>
    /// The snapshot of a flow at the moment the coordinator closed it keeping its state (at rest, or with the step's
    /// time up: <see cref="AgentFlowSnapshot.CloseReason"/>), read from the suspended result of its
    /// run (or from that result as a context storage gives it back): the processes, the questions that wait for the
    /// user and the open question of the principal. Null when <paramref name="result"/> is not that result.
    /// </summary>
    public static AgentFlowSnapshot? GetRestSnapshot(IStepResult? result) =>
        result is AwaitingInputResult { SuspendInfo: string marker, DataToReview: JToken data } && marker == RestSuspendMarker
            ? data.ToObject<AgentFlowSnapshot>()
            : null;

    /// <summary>
    /// Called by the pipeline when this step returned its suspended result (a flow closed at rest). The state of the
    /// flow is already in the context's metadata, written by the execution that closed it: this method gets no context
    /// and the step may be running several flows, so it returns only the header of that state (its format and version).
    /// </summary>
    protected override Task<object?> SaveStateAsync() => Task.FromResult<object?>(AgentSession.StateHeader());

    /// <summary>
    /// Called by the pipeline before it runs this step again on a resumed run: checks that the suspended step was saved
    /// in the format this version restores. The step then runs, finds the state of the flow in the context and the
    /// response in <see cref="PipelineResume.TryGetResumeResponse"/>, and goes on where the flow was. A step that had
    /// finished is not called at all: the pipeline returns its cached result.
    /// </summary>
    /// <exception cref="InvalidOperationException">The run was not suspended by this version of the coordinator.</exception>
    protected override Task RestoreStateAsync(object? state, object? hitlResponse) =>
        AgentSession.IsStateHeader(state)
            ? Task.CompletedTask
            : throw new InvalidOperationException(
                $"Step '{Name}': the suspended run was not saved by this version of the agent coordinator, so its flow cannot be restored.");

    /// <summary>
    /// Called by the timeout middleware when the step's own time limit expires, with the step still running and its
    /// token alive: the flow that runs on <paramref name="context"/> drains (see <see cref="AgentSession"/>) and the
    /// step returns by itself, suspended with the state of the flow when there is something to go on with. This
    /// method returns once that execution of the flow is over, so the limit is put off for as long as the running
    /// activations take to finish; <paramref name="cancellationToken"/> is the run's token, which still cuts
    /// everything.
    /// </summary>
    /// <remarks>
    /// It replaces <c>StepHooks.OnTimeout</c>: a hook set on a coordinator is not called. False (the step is cut, as
    /// before) when no flow of this step runs on the context, or when the step runs inside a parallel branch, where
    /// a suspension would be lost.
    /// </remarks>
    protected override async Task<bool> OnTimeoutAsync(PipelineContext context, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!AgentContextBinding.TryGetCoordinator(context, out AgentSession? session) || !session.BelongsTo(this)
            || !session.BeginDrain(timeout))
        {
            return false;
        }

        TimeoutExpired?.Invoke(session);
        await session.Ended.WaitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc/>
    protected override async Task<IStepResult> ExecuteAsync(
        IStepResult input, PipelineContext context, int attempt,
        IStepResult? lastStepResult, CancellationToken cancellationToken)
    {
        LlmPipelineContext llmContext = context.AsLlmContext(Name);
        if (Prompts.IgnoredFiles.Count > 0 && Interlocked.Exchange(ref _promptsWarned, 1) == 0)
        {
            Logger.LogWarning("Agent prompt templates: {Files} are not names of templates and were ignored. The templates are: {Names}.",
                string.Join(", ", Prompts.IgnoredFiles), string.Join(", ", AgentPromptProvider.Names.Order(StringComparer.Ordinal)));
        }

        if (context.Runtime is not { } runtime)
        {
            return CreateErrorResult(
                $"Step '{Name}' runs its principal and agents through the pipeline: execute it with IPipeline.ExecuteAsync, not directly.");
        }

        AgentFlowRegistry? registry = context.ServiceProvider.GetService(typeof(AgentFlowRegistry)) as AgentFlowRegistry;
        AgentSession session = new(this, llmContext, runtime, Logger, cancellationToken);
        AgentContextBinding.BindCoordinator(context, session);
        bool registered = registry?.TryRegister(session) ?? false;
        if (registry != null && !registered)
        {
            Logger.LogWarning(
                "Coordinator {Step}: another coordinator of flow {FlowId} is already registered; this one is reachable only in process (AgentSession.TryGet).",
                Name, session.FlowId);
        }

        try
        {
            // The state a controlled close left in the context is taken out whatever happens next: only a run the
            // pipeline is resuming at this step goes on from it.
            JObject? saved = session.TakeSavedState();
            if (PipelineResume.TryGetResumeResponse(context, out IStepResult? response))
            {
                if (saved != null)
                {
                    await session.RestoreAsync(saved, response?.Value);
                }
                else
                {
                    Logger.LogWarning(
                        "Coordinator {Step}: the run is resumed at this step but its context carries no state of the flow; the flow starts again (flow {FlowId}).",
                        Name, session.FlowId);
                }
            }

            IStepResult result = await session.RunAsync(input);
            await session.ReleaseSavedQuestionAsync(result, cut: cancellationToken.IsCancellationRequested);
            return result;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The flow ended by a failure of its own, not by a cut: it is not resumable.
            await session.ReleaseSavedQuestionAsync(null, cut: false);
            throw;
        }
        finally
        {
            // One stage per try: a failure in one must not skip the next (no worker left behind, no stale binding or
            // registration).
            try
            {
                await session.CloseAsync();
            }
            finally
            {
                try
                {
                    AgentContextBinding.Unbind(context, session);
                }
                finally
                {
                    if (registered)
                    {
                        registry!.Unregister(session);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Adds a launch tool per agent, the management tools and, when its step answers with plain text, its question tool
    /// to the principal. A principal that already carries the tools of another coordinator is refused: it would launch
    /// that coordinator's catalog.
    /// </summary>
    private void InstallPrincipalTools()
    {
        if (Principal.EffectiveTools.Any(t => t is AgentCoordinatorToolBase))
        {
            throw new ArgumentException(
                $"Step '{Principal.Name}' is already the principal of another agent coordinator; give each coordinator its own principal step.",
                "principal");
        }

        List<ITool> own = [.. Principal.Tools];
        // An agent the principal may not launch (disable-model-invocation) gets no tool: the principal never sees it.
        List<ITool> added =
        [
            .. Agents.Where(a => !a.DisableModelInvocation).Select(a => (ITool)new LaunchAgentTool(a, this)),
            new ReadAgentResultsTool(),
            new ListAgentsTool(),
            new SendAgentMessageTool(),
            new CancelAgentTool(),
            new AnswerAgentQuestionTool(),
            new RunPlanTool(this)
        ];

        if (Options.Creation != null)
        {
            added.Add(new LaunchNamedAgentTool());
        }

        // As for an agent: asking ends the turn with the tool's text as the answer, which a typed output cannot parse.
        if (CanAsk(Principal))
        {
            added.Add(new CoordinatorAskUserTool());

            // It ends the turn with the result as the answer too, so it has the same condition.
            added.Add(new PresentResultTool());
        }

        ThrowOnNameClash(Principal, [.. Principal.EffectiveTools], added);
        Principal.Tools = [.. own, .. added];
    }

    /// <summary>
    /// Gives an agent step the shared tools and skills as the common ones of its agent (<see cref="AITaskAgent.LLM.Configuration.LlmAgent.WithCommon"/>,
    /// the same mechanism as the common ones of an <see cref="AgentCatalog"/>), then puts every tool it offers (common,
    /// the agent's and the step's) on the step wrapped in the inbox decorator, with the two question tools, and every
    /// skill it has as an auto skill. A <see cref="SuspendTool"/> is refused: its run-level suspension request cannot
    /// suspend a worker, and the principal's next activation would take it as its own.
    /// </summary>
    /// <remarks>
    /// Every skill of an agent is offered as auto (<see cref="SkillDefinition.DisableModelInvocation"/> false: indexed in
    /// its system prompt and read with <c>load_skill</c>), also one whose file says the first format's
    /// <c>invocation: explicit</c> (the flag null): such a skill waits for someone to activate it, and nobody activates a
    /// skill for a sub-agent (the user's <c>/name</c> goes to the principal). A skill whose file says
    /// <c>disable-model-invocation: true</c> is left out: no model may load it.
    /// </remarks>
    internal static void InstallAgentTools(BaseLlmStep step, IReadOnlyList<ITool> sharedTools, IReadOnlyList<SkillDefinition> sharedSkills)
    {
        step.SetAgent(step.Agent.WithCommon(sharedTools, sharedSkills));
        if (step.EffectiveTools.Select(t => t is AgentInboxToolDecorator d ? d.Inner : t).FirstOrDefault(t => t is SuspendTool) is { } suspending)
        {
            throw new ArgumentException(
                $"Agent step '{step.Name}' has the tool '{suspending.Name}', which suspends the run natively; an agent runs as a " +
                $"background worker and cannot suspend the run. Remove it: agents ask the user with '{AgentToolNames.AskUser}', which the coordinator adds.",
                "agents");
        }

        // On the step, by name over the agent's: what the model is offered is decorated, whoever brought it.
        List<ITool> own = [.. step.EffectiveTools
            .Where(t => t is not AgentAskToolBase)
            .Select(t => t is AgentInboxToolDecorator ? t : new AgentInboxToolDecorator(t))];

        // Only an agent whose answer is plain text can ask: asking ends the turn with the tool's text as the answer, and
        // a typed output would fail to parse it, losing the question the tool said it had sent.
        List<ITool> added = CanAsk(step) ? [new AgentAskUserTool(), new AgentAskCoordinatorTool()] : [];

        ThrowOnNameClash(step, own, added);
        step.Tools = [.. own, .. added];

        List<SkillDefinition> offered = [.. step.EffectiveSkills];
        if (offered.Any(s => s.DisableModelInvocation == true))
        {
            // The step's skills only add to the agent's by name: those left out must leave the agent too, or they come back.
            step.SetAgent(step.Agent with { Skills = [], CommonSkills = [] });
        }

        step.Skills = [.. offered.Where(s => s.DisableModelInvocation != true).Select(AsAgentSkill)];
    }

    /// <summary>A skill as an agent gets it: the same skill, offered as auto (see <see cref="InstallAgentTools"/>).</summary>
    internal static SkillDefinition AsAgentSkill(SkillDefinition skill) => skill.ListedToModel
        ? skill
        : skill with { DisableModelInvocation = false };

    /// <summary>
    /// The shared tools of the options, the first of each name; a <see cref="SuspendTool"/> or a tool with the name of a
    /// question tool is refused (as for the tools granted to created agents).
    /// </summary>
    private static List<ITool> CheckSharedTools(IReadOnlyList<ITool>? tools)
    {
        List<ITool> shared = [.. (tools ?? []).Where(t => t != null).DistinctBy(t => t.Name, StringComparer.OrdinalIgnoreCase)];
        if (shared.FirstOrDefault(t => t is SuspendTool || AgentToolNames.IsReservedForAgents(t.Name)) is { } refused)
        {
            throw new ArgumentException(
                $"The tool '{refused.Name}' cannot be shared by the agents: " +
                (refused is SuspendTool ? "it suspends the run natively, which an agent cannot do." : "the coordinator adds a tool of that name to every agent."),
                "options");
        }

        return shared;
    }

    /// <summary>Whether the step (an agent's, or the principal's) answers with plain text (its output is a string result).</summary>
    internal static bool CanAsk(BaseLlmStep step) => typeof(IStepResult<string>).IsAssignableFrom(step.OutputType);

    private static void ThrowOnNameClash(IStep step, List<ITool> own, List<ITool> added)
    {
        HashSet<string> names = new(own.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        if (added.FirstOrDefault(t => names.Contains(t.Name)) is { } clash)
        {
            throw new ArgumentException($"Step '{step.Name}' already has a tool named '{clash.Name}', which the agent coordinator needs.");
        }
    }
}
