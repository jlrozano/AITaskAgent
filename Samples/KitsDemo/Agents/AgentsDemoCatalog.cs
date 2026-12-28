using AITaskAgent.Agents;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Commands;
using AITaskAgent.LLM.Skills;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.Support.Template;
using KitsDemo.Tools;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace KitsDemo.Agents;

/// <summary>
/// The agents of the demo: a principal that coordinates and three sub-agents (<c>researcher</c>, <c>writer</c>,
/// <c>reviewer</c>), defined as agent files (<c>agents/catalog/*.md</c>, frontmatter + system prompt) and all on the same
/// profile. With <c>simulated</c> the profile is a scripted model built here (<see cref="SimulatedAgentsLlm"/>); otherwise
/// it is the profile asked for, or the default one of <c>llm.json</c>, resolved with the framework's <see cref="ILlmAgentResolver"/>.
/// </summary>
/// <remarks>
/// Configuration (<c>KitsDemo:Agents</c>): <c>FlowTimeoutMinutes</c> (30) bounds one run of a flow, <c>StepTimeoutMinutes</c>
/// (10) one activation of the principal or of an agent, <c>IdleTimeoutMinutes</c> (10) is how long a flow may only wait
/// for the user before the coordinator puts it to rest, and <c>SimulatedDelayMs</c> (100) is the base pause of the
/// scripted model. The coordinator step has a limit of its own, shorter than the run's (<see cref="CoordinatorTimeout"/>):
/// when it expires the coordinator waits for what is running and closes the flow keeping its state, instead of
/// leaving the run's limit to cut it with nothing saved. The principal, the agents and the agents created have the
/// tool-iteration limit of <c>KitsDemo:Chat:MaxToolIterations</c> (<see cref="ToolIterations"/>).
/// <para>
/// Agent creation (<c>KitsDemo:Agents:Creation:Enabled</c>, true by default; each flow may turn it off with its
/// <c>creation</c> option) adds the agent creator (<c>agents/catalog/creator.md</c>) to the catalog and <c>launch_agent</c>
/// to the principal: new agents may have the profiles of the configuration (in the simulated mode, only the scripted
/// model), the demo's tools and its example skills.
/// </para>
/// </remarks>
/// <para>
/// The overrides of the Configuration tab (<see cref="InvocationOverrides"/>) are laid over the catalog's agents and the
/// coordinator's commands every time a coordinator is built, so a change reaches the next flow and the <c>/</c> menu at
/// once; the skills get theirs from the registry (<see cref="OverriddenSkillRegistry"/>). The instructions the tab changed
/// (<see cref="AgentOverrides"/>: description, system prompt and profile of a shipped agent, principal and creator included)
/// are laid over them the same way. In the real mode an override's profile pins that agent (not the principal, whose
/// profile is the flow's) to it; without one, every agent runs on the flow's profile.
/// </para>
public sealed class AgentsDemoCatalog(ToolCatalog tools, IConfiguration configuration, ISkillRegistry? skills = null, InvocationOverrides? overrides = null, AgentOverrides? agentOverrides = null) : IAgentFlowFactory
{
    private const string PrincipalStep = "Principal";

    /// <summary>
    /// The descriptions of the coordinator's own commands in each language of the demo (the package writes them in
    /// English; the demo's own wording replaces them in both languages).
    /// </summary>
    private static readonly Dictionary<string, (Text Description, Text? Usage)> CommandTexts = new(StringComparer.Ordinal)
    {
        [AgentCommandNames.Help] = (new("Lists the commands, skills and agents you can call with /.", "Lista los comandos, las skills y los agentes que puedes llamar con /."), null),
        [AgentCommandNames.Cancel] = (new("Cancels a process of the agents (its id, such as p-2).", "Cancela un proceso de los agentes (su id, como p-2)."),
            new("/cancel <process id>", "/cancel <id del proceso>")),
        [AgentCommandNames.Agents] = (new("Lists the agents: those of the catalog, those of this conversation and those of the library.",
            "Lista los agentes: los del catálogo, los de esta conversación y los de la biblioteca."), null),
        [AgentCommandNames.CreateAgent] = (new("Creates an agent from a description and saves it in the library.", "Crea un agente a partir de una descripción y lo guarda en la biblioteca."),
            new("/create-agent <what the agent should do>", "/create-agent <qué debe hacer el agente>")),
        [AgentCommandNames.DeleteAgent] = (new("Removes an agent from the library.", "Quita un agente de la biblioteca."), new("/delete-agent <name>", "/delete-agent <nombre>")),
        [AgentCommandNames.SaveAgent] = (new("Saves in the library an agent created in this conversation.", "Guarda en la biblioteca un agente creado en esta conversación."),
            new("/save-agent <name>", "/save-agent <nombre>")),
    };

    /// <summary>
    /// The example skills in English: their <c>SKILL.md</c> are written in Spanish, and in Spanish they are shown as the
    /// file says. A usage of null keeps the skill's own.
    /// </summary>
    private static readonly Dictionary<string, (string Description, string? Usage)> SkillTextsEn = new(StringComparer.Ordinal)
    {
        ["excalidraw-diagrams"] = ("Returns a diagram as an Excalidraw scene (an ```excalidraw block the chat draws and lets you download as .excalidraw). Use it for a drawing, a boxes-and-arrows sketch or an editable diagram.",
            "/excalidraw-diagrams <what to draw>"),
        ["redaccion-concisa"] = ("The demo's writing style for text a person will read (answers, notes, emails, summaries): short sentences, active voice and no filler. Load it before writing.", null),
    };

    // What the close of a flow whose time is up may take once nothing runs: the save of its state.
    private static readonly TimeSpan CloseMargin = TimeSpan.FromSeconds(30);

    /// <summary>The agent of the catalog that is the principal (mode <c>primary</c>).</summary>
    public const string PrincipalName = "principal";

    /// <summary>The agent of the catalog that the coordinator runs as the agent creator; never offered to the principal.</summary>
    public const string CreatorName = "creator";

    /// <summary>
    /// The tools every sub-agent of the demo has: the common tools of the catalog (<see cref="AgentCatalog.CommonTools"/>).
    /// The principal does not get them: it has <c>create_download</c> from the <c>tools</c> of its own file.
    /// </summary>
    private static readonly string[] SharedToolNames = ["get_current_time", CreateDownloadTool.ToolName];

    /// <summary>
    /// The agents and the prompts of the demo, read once from <c>KitsDemo:Agents:PromptsDirectory</c> (<c>agents</c> in
    /// the output folder), so they are changed without building: the agent files of its subfolder <c>catalog</c> and the
    /// texts the host adds (<c>principal-creation.md</c>, <c>agent-tool-limit.md</c>). A missing or malformed file fails
    /// at the first use, naming it. Its subfolders <c>coordinator/en</c> and <c>coordinator/es</c>, when there are, replace the
    /// coordinator's own texts file by file in the language of each flow (<see cref="AgentCoordinatorOptions.PromptsDirectory"/>); its subfolder <c>workflows</c>, when
    /// there is one, holds the workflows the principal runs by name (<see cref="AgentCoordinatorOptions.WorkflowsDirectory"/>).
    /// </summary>
    private readonly Lazy<DemoPrompts> _prompts = new(() => DemoPrompts.Load(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        configuration["KitsDemo:Agents:PromptsDirectory"] ?? "agents"))));

    /// <inheritdoc/>
    public IReadOnlyList<AgentFlowAgentInfo> Agents =>
        [.. _prompts.Value.Catalog.Without(PrincipalName, CreatorName).Agents.Select(Content).Select(a => new AgentFlowAgentInfo(a.Name, a.Description))];

    /// <summary>
    /// The agents of the catalog the Configuration tab lists, as their files say (no override): the sub-agents, without
    /// the principal (it is never launched) and the agent creator (<c>/create-agent</c> is its way in).
    /// </summary>
    public IReadOnlyList<AgentSpecification> CatalogAgents => _prompts.Value.Catalog.Without(PrincipalName, CreatorName).Agents;

    /// <summary>
    /// The two agents of the system as their files say (no override): the principal, and the agent creator when the demo
    /// allows creation (<see cref="CreationAvailable"/>).
    /// </summary>
    public IReadOnlyList<AgentSpecification> SystemAgents =>
        [.. new[] { PrincipalName, CreatorName }
            .Where(name => name == PrincipalName || CreationAvailable)
            .Select(name => _prompts.Value.Catalog.Find(name))
            .OfType<AgentSpecification>()];

    /// <summary>
    /// <paramref name="agent"/> with the description, system prompt and profile the Configuration tab gave it
    /// (<see cref="AgentOverrides"/>), when it has an override.
    /// </summary>
    public AgentSpecification Content(AgentSpecification agent) => agentOverrides?.Apply(agent) ?? agent;

    /// <summary>The text the host adds after the principal's instructions when the flow may create agents (<c>principal-creation.md</c>).</summary>
    public string PrincipalCreationPrompt => _prompts.Value.PrincipalCreation;

    /// <summary>The final-answer prompt an agent gets when it reaches its tool-iteration limit (<c>agent-tool-limit.md</c>).</summary>
    public string ToolLimitPrompt => _prompts.Value.ToolLimit;

    /// <summary>The folder of the demo's own coordinator texts in <paramref name="language"/> (<c>agents/coordinator/en|es</c>), or null.</summary>
    public string? CoordinatorPromptsDirectory(UiLanguage language) => _prompts.Value.CoordinatorDirectory(language);

    /// <summary>
    /// The commands the coordinator answers by itself, as the Configuration tab lists them (in <paramref name="language"/>,
    /// those of agent creation only when the demo allows it), whatever the overrides say.
    /// </summary>
    public IReadOnlyList<SlashEntry> CoordinatorCommands(UiLanguage language) =>
        [.. CommandTexts.Keys
            .Where(name => CreationAvailable || name is AgentCommandNames.Help or AgentCommandNames.Cancel)
            .Order(StringComparer.Ordinal)
            .Select(name => Describe(new SlashEntry(SlashEntryKind.Command, name, name), language))];

    /// <inheritdoc/>
    public bool SimulatedAvailable => true;

    /// <inheritdoc/>
    /// <remarks><c>KitsDemo:Agents:Creation:Enabled</c> (true by default).</remarks>
    public bool CreationAvailable => configuration.GetValue<bool?>("KitsDemo:Agents:Creation:Enabled") ?? true;

    /// <inheritdoc/>
    public IReadOnlyList<SlashEntry> GetSlashEntries(bool creation, UiLanguage language, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // A coordinator of the scripted model that never runs: its / space is the one of a flow with these options.
        TimeSpan step = TimeSpan.FromMinutes(1);
        AgentCoordinatorStep menu = Coordinator(new AgentFlowOptions { Language = language }, step, step, step, agent => SimulatedProfile(PersonaOf(agent.Name), TimeSpan.Zero, language),
            creation && CreationAvailable ? SimulatedCreation(TimeSpan.Zero, step, language) : null);
        return [.. menu.GetSlashEntries(services).Select(e => Describe(e, language))];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The coordinator's own commands in the demo's wording, the usage of an agent (<c>/name &lt;task&gt;</c>,
    /// <c>/nombre &lt;encargo&gt;</c>) and, in English, the example skills (their files are in Spanish) unless the user
    /// customized them; a command of the host or any other skill as it is.
    /// </remarks>
    public SlashEntry Describe(SlashEntry entry, UiLanguage language)
    {
        ArgumentNullException.ThrowIfNull(entry);
        switch (entry.Kind)
        {
            case SlashEntryKind.Agent:
                return entry with { Usage = language.Pick($"/{entry.Name} <task>", $"/{entry.Name} <encargo>") };
            case SlashEntryKind.Command when CommandTexts.TryGetValue(entry.Name, out var text):
                return entry with { Description = text.Description.In(language), Usage = text.Usage?.In(language) ?? entry.Usage };
            case SlashEntryKind.Skill when language == UiLanguage.En && SkillTextsEn.TryGetValue(entry.Name, out var skill) && !IsUserSkill(entry.Name):
                return entry with { Description = skill.Description, Usage = skill.Usage ?? entry.Usage };
            default:
                return entry;
        }
    }

    /// <summary>Whether <paramref name="name"/> is a skill of the user (their file says what it says, in any language).</summary>
    private bool IsUserSkill(string name) =>
        (skills is OverriddenSkillRegistry overridden ? overridden.Inner : skills) is DemoSkillStore store && store.Find(name)?.Origin == DemoSkillOrigin.User;

    /// <inheritdoc/>
    public AgentFlowBuild Build(AgentFlowRequest request, IServiceProvider requestServices)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(requestServices);

        TimeSpan flowTimeout = TimeSpan.FromMinutes(Positive("FlowTimeoutMinutes", 30));
        TimeSpan stepTimeout = TimeSpan.FromMinutes(Positive("StepTimeoutMinutes", 10));
        TimeSpan idleTimeout = IdleTimeout(request.Options, flowTimeout);
        TimeSpan coordinatorTimeout = CoordinatorTimeout(request.Options, flowTimeout, stepTimeout);
        bool creation = request.Options.Creation && CreationAvailable;
        UiLanguage language = request.Options.Language;

        // Every key of the saved configuration, and the search engine's: whatever the flow runs on, none of them may reach
        // the client (a created agent may run on any configured profile, and a provider may fall back to another one).
        AgentFlowRedactor redactor = Secrets(requestServices);

        if (request.Options.Simulated)
        {
            TimeSpan delay = TimeSpan.FromMilliseconds(configuration.GetValue<int?>("KitsDemo:Agents:SimulatedDelayMs") is { } ms and >= 0 ? ms : 100);
            AgentCoordinatorStep simulated = Coordinator(request.Options, idleTimeout, coordinatorTimeout, stepTimeout, agent => SimulatedProfile(PersonaOf(agent.Name), delay, language),
                creation ? SimulatedCreation(delay, stepTimeout, language) : null);
            return AgentFlowBuild.Ready(new AgentFlowPlan(
                simulated, Simulated: true, SimulatedAgentsLlm.ServiceName, SimulatedAgentsLlm.ModelName, Profile: null,
                new SimulatedAgentsLlm(SimulatedPersona.Principal, TimeSpan.Zero, language).EstimateTokenCount, flowTimeout, stepTimeout, redactor, language));
        }

        // The profile is resolved now, from the configuration saved at this moment (IOptionsSnapshot binds it again on every
        // request), with the framework's resolver: the profile asked for, or the default one.
        LlmProfile profile;
        string profileName;
        ILlmAgentResolver env;
        try
        {
            env = requestServices.GetRequiredService<IOptionsSnapshot<LlmEnvironment>>().Value;
            profileName = request.Options.Profile ?? env.DefaultName ?? string.Empty;
            if (!env.TryGetProfile(profileName, out LlmProfile? configured))
            {
                return request.Options.Profile is not null
                    ? AgentFlowBuild.Rejected(StatusCodes.Status400BadRequest, "agents.profileUnknown", language.Pick(
                        $"The profile '{request.Options.Profile}' does not exist in the configuration.",
                        $"El perfil '{request.Options.Profile}' no existe en la configuración."))
                    : AgentFlowBuild.Rejected(StatusCodes.Status409Conflict, "agents.notConfigured", language.Pick(
                        "There is no default profile configured: open the Configuration tab, create a provider and a profile and mark it as the default profile. Or try the simulated mode, which needs no model.",
                        "No hay perfil por defecto configurado: abre la pestaña Configuración, crea un proveedor y un perfil y márcalo como perfil por defecto. O prueba el modo simulado, que no necesita modelo."));
            }

            profile = configured;
        }
        catch (InvalidOperationException e)
        {
            return AgentFlowBuild.Rejected(StatusCodes.Status409Conflict, "agents.configInvalid",
                language.Pick("The saved configuration is not valid: ", "La configuración guardada no es válida: ") + ChatEndpoints.Safe(e.Message));
        }

        // The whole flow is tool calls: launching, reading results, asking. A model that never sees the framework tools cannot run it.
        if (!ChatTurn.ToolsReachModel(profile))
        {
            return AgentFlowBuild.Rejected(StatusCodes.Status409Conflict, "agents.toolsUnsupported", language.Pick(
                $"The profile '{profileName}' cannot run the framework's tools, and the agent coordinator works with them: " +
                "with claude-code set ToolMode to InProcess or Tags (in Native it uses its own tools and ignores the framework's), " +
                "remove ToolSupport=false if the profile or the provider declare it, or choose another profile. You can also use the simulated mode, which needs no model.",
                $"El perfil '{profileName}' no puede ejecutar las herramientas del framework, y el coordinador de agentes funciona con ellas: " +
                "con claude-code pon ToolMode en InProcess o Tags (en Native usa sus propias herramientas e ignora las del framework), " +
                "quita ToolSupport=false si el perfil o el proveedor lo declaran, o elige otro perfil. También puedes usar el modo simulado, que no necesita modelo."));
        }

        // The steps stream unless the profile or the provider say otherwise (a copy: nothing of this flow reaches the configuration).
        LlmProfile flowProfile = Streaming(profile);

        // Every agent of the catalog runs on the flow's profile (the host's choice, over what an agent file names), unless
        // the Configuration tab pinned it to another configured profile (an agent override's profile; never the
        // principal's). New agents may have any profile already configured (the package's default when Models is null:
        // the environment of the run's services), never a key or an endpoint of their own; the creator runs on the flow's
        // profile too, or on the one its override pins.
        LlmProfile ProfileOf(AgentSpecification agent) => PinnedProfile(agent.Name, env) ?? flowProfile;
        AgentCoordinatorStep coordinator = Coordinator(request.Options, idleTimeout, coordinatorTimeout, stepTimeout, ProfileOf,
            creation ? CreationOptions(CreatorAgent(PinnedProfile(CreatorName, env) ?? flowProfile), environment: null, models: null, stepTimeout) : null);
        return AgentFlowBuild.Ready(new AgentFlowPlan(
            coordinator, Simulated: false, profile.Provider.Name ?? profile.Provider.Service.Name, profile.Model, profileName,
            profile.Provider.Service.EstimateTokenCount, flowTimeout, stepTimeout, redactor.With(new AgentFlowRedactor([profile.Provider.ApiKey])), language));
    }

    /// <summary>
    /// The secrets of the configuration saved now (every provider, profile and fallback) and the key of the search engine. A
    /// configuration that cannot be bound gives only the latter: the flow that needs it is refused anyway.
    /// </summary>
    private AgentFlowRedactor Secrets(IServiceProvider requestServices)
    {
        string? search = configuration["TAVILY_API_KEY"] is { Length: > 0 } tavily ? tavily : configuration["KitsDemo:Search:TavilyApiKey"];
        LlmEnvironment? env = null;
        try
        {
            env = requestServices.GetService<IOptionsSnapshot<LlmEnvironment>>()?.Value;
        }
        catch (Exception e) when (e is InvalidOperationException or OptionsValidationException)
        {
            // Not valid: nothing of it can be read, nor used.
        }

        return new AgentFlowRedactor(AgentFlowRedactor.Of(env, search, configuration["KitsDemo:Search:TavilyApiKey"]));
    }

    /// <summary>
    /// The profile an agent override pins <paramref name="agent"/> to, as a streaming copy; null when there is none, for
    /// the principal (its profile is the flow's), or when that profile no longer exists or cannot run the framework's tools
    /// (the agent then runs on the flow's profile: the tab checks the profile when it is saved).
    /// </summary>
    private LlmProfile? PinnedProfile(string agent, ILlmAgentResolver env) =>
        agent != PrincipalName && agentOverrides?.Get(agent)?.Profile is { Length: > 0 } name
            && env.TryGetProfile(name, out LlmProfile? pinned) && ChatTurn.ToolsReachModel(pinned)
            ? Streaming(pinned)
            : null;

    /// <summary>
    /// A copy of <paramref name="profile"/> that streams unless the profile or the provider say otherwise, so the client
    /// sees the text as the model writes it.
    /// </summary>
    private static LlmProfile Streaming(LlmProfile profile)
    {
        LlmInferenceSettings inference = new() { Options = profile.Inference?.Options?.DeepClone() as JObject ?? [] };
        if (profile.Inference?.GetOption<bool?>(nameof(LlmInferenceSettings.UseStreaming)) is null && profile.Provider.Inference?.GetOption<bool?>(nameof(LlmInferenceSettings.UseStreaming)) is null)
        {
            inference.Options[nameof(LlmInferenceSettings.UseStreaming)] = true;
        }

        return profile with { Inference = inference };
    }

    private int Positive(string key, int fallback) => configuration.GetValue<int?>("KitsDemo:Agents:" + key) is { } value and > 0 ? value : fallback;

    /// <summary>
    /// The rest limit of a flow: the one the request asks for, or <c>IdleTimeoutMinutes</c>. It has to expire before the
    /// run does, or the run's limit would cut the flow first, with nothing saved: one that does not is replaced by half
    /// the run's limit.
    /// </summary>
    private TimeSpan IdleTimeout(AgentFlowOptions options, TimeSpan flowTimeout)
    {
        TimeSpan idle = options.IdleTimeoutSeconds > 0 ? TimeSpan.FromSeconds(options.IdleTimeoutSeconds) : TimeSpan.FromMinutes(Positive("IdleTimeoutMinutes", 10));
        return idle < flowTimeout ? idle : flowTimeout / 2;
    }

    /// <summary>
    /// The limit of the coordinator step: when it expires the coordinator starts no more work, waits for what is running
    /// and closes the flow keeping its state. The one the request asks for, or the run's limit minus the limit of a step
    /// (what an activation in flight may still take) minus a margin for the close. It has to expire before the run does,
    /// or the run's limit would cut the flow first, with nothing saved: one that does not, asked or computed, is replaced
    /// by half the run's limit.
    /// </summary>
    private static TimeSpan CoordinatorTimeout(AgentFlowOptions options, TimeSpan flowTimeout, TimeSpan stepTimeout)
    {
        TimeSpan limit = options.CoordinatorTimeoutSeconds > 0
            ? TimeSpan.FromSeconds(options.CoordinatorTimeoutSeconds)
            : flowTimeout - stepTimeout - CloseMargin;
        return limit > TimeSpan.Zero && limit < flowTimeout ? limit : flowTimeout / 2;
    }

    /// <summary>
    /// A coordinator with new steps, built from the agent files (<see cref="AgentCoordinatorStep.FromCatalog"/>): a principal
    /// belongs to one coordinator, so nothing is shared between flows. Every agent runs on <paramref name="profileOf"/> of
    /// its simulated persona. The coordinator step has <paramref name="coordinatorTimeout"/> (when it expires, the
    /// coordinator closes the flow keeping its state), and the coordinator puts a flow that only waits to rest after
    /// <paramref name="idleTimeout"/>; each activation of the principal or of an agent has the step limit. The coordinator's
    /// own texts (the plan's question and its options) are those of the language of <paramref name="options"/>.
    /// </summary>
    private AgentCoordinatorStep Coordinator(
        AgentFlowOptions options, TimeSpan idleTimeout, TimeSpan coordinatorTimeout, TimeSpan stepTimeout, Func<AgentSpecification, LlmProfile> profileOf,
        AgentCreationOptions? creation)
    {
        // Each agent's own tools and skills are those of its file that this host offers (web_search only with a search
        // engine configured); get_current_time and create_download are common, so the coordinator gives them to every agent
        // (the principal has create_download from its own file). The coordinator adds
        // the rest: the launch and management tools of the principal, its ask_user and present_result, and ask_user and
        // ask_coordinator of the agents. With creation on, it also adds the agent creator to the catalog and launch_agent
        // to the principal.
        DemoPrompts prompts = _prompts.Value;
        AgentCatalog catalog = Offered(prompts.Catalog).Without(CreatorName);
        AgentCoordinatorOptions coordinatorOptions = options.ToCoordinatorOptions(idleTimeout, creation) with
        {
            PromptsDirectory = prompts.CoordinatorDirectory(options.Language),
            WorkflowsDirectory = prompts.WorkflowsDirectory,
            DisabledCommands = overrides?.DisabledCommands(),
        };

        AgentCoordinatorStep coordinator = AgentCoordinatorStep.FromCatalog("Coordinator", catalog, PrincipalName,
            Resolution(profileOf), coordinatorOptions, (agent, step) =>
            {
                step.Timeout = stepTimeout;
                if (string.Equals(agent.Name, PrincipalName, StringComparison.OrdinalIgnoreCase))
                {
                    // Its instructions are those of its file; with creation on, the host adds how to use the creator (the
                    // step's part, after the agent's). No OnToolLimit hook: the loop cut by ask_user is the question itself.
                    step.MaxToolIterations = ToolIterations.Configured(configuration);
                    step.SystemPrompt = creation is null ? null : prompts.PrincipalCreation;
                    return;
                }

                step.MaxToolIterations = ToolIterations.Configured(configuration);
                step.Hooks = new LlmStepHooks
                {
                    // Only the iteration limit: a loop cut by ask_user or ask_coordinator is the question itself, and a
                    // final-answer prompt would drop it.
                    OnToolLimit = args => Task.FromResult(args.Reason == ToolLimitReason.IterationLimit
                        ? ToolLimitDecision.FinalAnswer(prompts.ToolLimit)
                        : ToolLimitDecision.Fail),
                };
            });
        coordinator.Timeout = coordinatorTimeout;
        return coordinator;
    }

    /// <summary>
    /// How the names of the agent files resolve here: the profile is the host's choice (<paramref name="profileOf"/>), the
    /// tools those of the <see cref="ToolCatalog"/> and the skills those of the registry.
    /// </summary>
    private AgentResolution Resolution(Func<AgentSpecification, LlmProfile> profileOf) => new()
    {
        ProfileFor = profileOf,
        Tools = name => tools.Select([name]).FirstOrDefault(),
        Skills = name => skills?.GetSkill(name),
    };

    /// <summary>
    /// The catalog with the tools and skills this host offers and the overrides of the Configuration tab: <c>web_search</c>
    /// exists only with a search engine, and the example skills only with a skill registry. What is not offered is left out instead of refusing the agent; the
    /// common tools too (<c>create_download</c> needs a download store).
    /// </summary>
    private AgentCatalog Offered(AgentCatalog catalog) =>
        new(catalog.Agents.Select(a => (overrides?.Apply(Content(a)) ?? Content(a)) with
        {
            Tools = [.. a.Tools.Where(t => tools.Select([t]).Count > 0)],
            Skills = [.. a.Skills.Where(s => skills?.GetSkill(s) is not null)],
        }))
        {
            CommonTools = [.. catalog.CommonTools.Where(t => tools.Select([t]).Count > 0)],
            CommonSkills = catalog.CommonSkills,
        };

    private static SimulatedPersona PersonaOf(string agent) => agent switch
    {
        PrincipalName => SimulatedPersona.Principal,
        "researcher" => SimulatedPersona.Researcher,
        "writer" => SimulatedPersona.Writer,
        CreatorName => SimulatedPersona.Creator,
        _ => SimulatedPersona.Reviewer,
    };

    private static LlmProfile SimulatedProfile(SimulatedPersona persona, TimeSpan delay, UiLanguage language) => new()
    {
        Provider = new LlmProvider { Name = SimulatedAgentsLlm.ServiceName, Service = new SimulatedAgentsLlm(persona, delay, language) },
        Model = SimulatedAgentsLlm.ModelName,
        Inference = new LlmInferenceSettings { UseStreaming = true },
    };

    /// <summary>The agent creator of <c>agents/catalog/creator.md</c> (with its override, when the tab gave it one), on <paramref name="profile"/>.</summary>
    private LlmAgent CreatorAgent(LlmProfile profile) =>
        AgentCatalog.Build(Content(_prompts.Value.Catalog.Find(CreatorName) ?? throw new InvalidOperationException("The catalog of the Agents tab has no 'creator' agent.")),
            Resolution(_ => profile));

    /// <summary>
    /// What a flow may create: the agent creator <paramref name="creator"/>, the models of <paramref name="environment"/>
    /// (or of the run's services when null), the demo's tools and its example skills. The conversation's agents go to the
    /// registry of the services (<c>AddAgentCoordination</c>) and the library is the one of the services
    /// (<c>AddAgentLibrary</c>), so they outlive the flow.
    /// </summary>
    private AgentCreationOptions CreationOptions(LlmAgent creator, LlmEnvironment? environment, IReadOnlyList<AgentModelChoice>? models, TimeSpan stepTimeout) => new()
    {
        CreatorAgent = creator,
        Environment = environment,
        Models = models,
        Tools = tools.All,
        Skills = skills?.GetAllSkills() ?? [],
        AgentTimeout = stepTimeout,
        AgentMaxToolIterations = ToolIterations.Configured(configuration),
    };

    /// <summary>
    /// Creation in the simulated mode: the creator is the scripted model, and the only model a new agent may have is the
    /// scripted model too (<c>simulated</c> / <c>script</c>, playing <see cref="SimulatedPersona.Created"/>), so nothing a
    /// simulated flow creates ever calls a real one. An agent created in this mode is not available in the real mode, nor
    /// the other way round: each mode only lets its own models.
    /// </summary>
    private AgentCreationOptions SimulatedCreation(TimeSpan delay, TimeSpan stepTimeout, UiLanguage language)
    {
        LlmProvider provider = new() { Name = SimulatedAgentsLlm.ServiceName, Service = new SimulatedAgentsLlm(SimulatedPersona.Created, delay, language) };
        LlmEnvironment environment = new()
        {
            Providers = { [SimulatedAgentsLlm.ServiceName] = provider },
            Profiles = { [SimulatedAgentsLlm.ModelName] = new LlmProfile { Name = SimulatedAgentsLlm.ModelName, Provider = provider, Model = SimulatedAgentsLlm.ModelName } },
            DefaultProfile = SimulatedAgentsLlm.ModelName,
        };
        return CreationOptions(CreatorAgent(SimulatedProfile(SimulatedPersona.Creator, delay, language)), environment,
            [new AgentModelChoice(SimulatedAgentsLlm.ServiceName, SimulatedAgentsLlm.ModelName)], stepTimeout);
    }

    /// <summary>
    /// The agent files and the prompt files of the demo (see <see cref="_prompts"/>). The coordinator's texts are per
    /// language: <c>coordinator/en</c> and <c>coordinator/es</c>, each one only when it exists.
    /// </summary>
    private sealed record DemoPrompts(AgentCatalog Catalog, string PrincipalCreation, string ToolLimit, string? CoordinatorEn, string? CoordinatorEs, string? WorkflowsDirectory)
    {
        /// <summary>The folder of the coordinator's texts in <paramref name="language"/>, or null (the package's own texts).</summary>
        public string? CoordinatorDirectory(UiLanguage language) => language == UiLanguage.Es ? CoordinatorEs : CoordinatorEn;

        public static DemoPrompts Load(string directory)
        {
            // The framework's provider of .md templates (no placeholders in these: they go as they are).
            FileTemplateProvider files = new(directory, enableCache: false);
            string Read(string name) => files.GetTemplate(name)?.ReplaceLineEndings("\n").Trim()
                ?? throw new FileNotFoundException($"The prompt file '{Path.Combine(directory, name + ".md")}' of the Agents tab does not exist.");
            string? Existing(string path) => Directory.Exists(path) ? path : null;
            string coordinator = Path.Combine(directory, "coordinator");
            AgentCatalog catalog = new AgentCatalog(AgentCatalog.LoadDirectory(Path.Combine(directory, "catalog"))).WithCommon(tools: SharedToolNames);
            return new DemoPrompts(catalog, Read("principal-creation"), Read("agent-tool-limit"),
                Existing(Path.Combine(coordinator, "en")), Existing(Path.Combine(coordinator, "es")), Existing(Path.Combine(directory, "workflows")));
        }
    }

    /// <summary>A text of the demo in its two languages.</summary>
    private sealed record Text(string En, string Es)
    {
        public string In(UiLanguage language) => language.Pick(En, Es);
    }
}
