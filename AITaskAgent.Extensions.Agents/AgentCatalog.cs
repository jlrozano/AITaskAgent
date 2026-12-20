using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AITaskAgent.Agents;

/// <summary>
/// How the names of an agent definition (<see cref="AgentSpecification"/>) become what a step runs on: its profile, its
/// tools and its skills. <see cref="FromServices"/> takes them from a host's services.
/// </summary>
public sealed record AgentResolution
{
    /// <summary>The LLM environment: the profiles an agent names (<c>profile</c>) and the providers of <c>provider</c> and <c>model</c>.</summary>
    public LlmEnvironment? Environment { get; init; }

    /// <summary>The profile of an agent that names none; null: the environment's default.</summary>
    public LlmProfile? DefaultProfile { get; init; }

    /// <summary>
    /// The host's choice of profile for an agent, over what the agent names (a test, a simulated mode); null, or a null
    /// answer, leaves the agent's own.
    /// </summary>
    public Func<AgentSpecification, LlmProfile?>? ProfileFor { get; init; }

    /// <summary>Looks a tool up by name; null: no tool resolves.</summary>
    public Func<string, ITool?>? Tools { get; init; }

    /// <summary>Looks a skill up by name; null: no skill resolves.</summary>
    public Func<string, SkillDefinition?>? Skills { get; init; }

    /// <summary>
    /// The resolution of a host's services: the current <see cref="LlmEnvironment"/> (<c>IOptionsMonitor</c>), the tools
    /// registered as <see cref="ITool"/>, in <see cref="ITools"/> or as <see cref="ToolAlias"/> (in that order, ignoring
    /// case), and the skills of the <see cref="ISkillRegistry"/>.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="defaultProfile">The profile of the agents that name none; null: the environment's default.</param>
    public static AgentResolution FromServices(IServiceProvider services, LlmProfile? defaultProfile = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        Dictionary<string, ITool> tools = new(StringComparer.OrdinalIgnoreCase);
        foreach (ITool tool in services.GetServices<ITool>())
        {
            tools.TryAdd(tool.Name, tool);
        }

        foreach (ITool tool in services.GetService<ITools>()?.GetAllTools() ?? [])
        {
            tools.TryAdd(tool.Name, tool);
        }

        foreach (ToolAlias alias in services.GetServices<ToolAlias>())
        {
            tools.TryAdd(alias.Name.Trim(), alias.Tool);
        }

        ISkillRegistry? skills = services.GetService<ISkillRegistry>();
        return new AgentResolution
        {
            Environment = services.GetService<IOptionsMonitor<LlmEnvironment>>()?.CurrentValue ?? services.GetService<IOptions<LlmEnvironment>>()?.Value,
            DefaultProfile = defaultProfile,
            Tools = name => tools.GetValueOrDefault(name),
            Skills = skills == null ? null : skills.GetSkill
        };
    }
}

/// <summary>
/// A catalog of agent definitions (<see cref="AgentSpecification"/>), usually a folder of agent files
/// (<see cref="LoadDirectory"/>, registered with <c>AddAgentsFromDirectory</c>), with the tools and skills every agent of
/// it gets (<see cref="CommonTools"/>, <see cref="CommonSkills"/>). It builds the <see cref="LlmAgent"/> of a definition
/// (<see cref="ToAgent"/>) and a coordinator whose principal it chooses by name (<see cref="AgentCoordinatorStep.FromCatalog"/>).
/// </summary>
public sealed class AgentCatalog
{
    /// <summary>A catalog of <paramref name="agents"/>.</summary>
    /// <param name="agents">The definitions; names are unique (ignoring case).</param>
    /// <exception cref="ArgumentException">Two definitions have the same name.</exception>
    public AgentCatalog(IEnumerable<AgentSpecification> agents)
    {
        ArgumentNullException.ThrowIfNull(agents);
        List<AgentSpecification> list = [.. agents];
        if (list.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            throw new ArgumentException($"The catalog has two agents named '{twice.Key}'.", nameof(agents));
        }

        Agents = list;
    }

    /// <summary>The definitions, in the order given (a folder: by file name).</summary>
    public IReadOnlyList<AgentSpecification> Agents { get; }

    /// <summary>Names of the tools every sub-agent of the catalog gets besides its own (not a principal). Empty by default.</summary>
    public IReadOnlyList<string> CommonTools { get; init; } = [];

    /// <summary>Names of the skills every sub-agent of the catalog gets besides its own (not a principal). Empty by default.</summary>
    public IReadOnlyList<string> CommonSkills { get; init; } = [];

    /// <summary>
    /// The same catalog (and the same common tools and skills) without the agents called <paramref name="names"/> (ignoring
    /// case): for instance an agent that the host uses on its own, as the agent creator, and that is not to be offered to
    /// the principal.
    /// </summary>
    public AgentCatalog Without(params IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        HashSet<string> excluded = new(names, StringComparer.OrdinalIgnoreCase);
        return new AgentCatalog(Agents.Where(a => !excluded.Contains(a.Name))) { CommonTools = CommonTools, CommonSkills = CommonSkills };
    }

    /// <summary>The same agents with other common tools and skills (null keeps the current ones).</summary>
    public AgentCatalog WithCommon(IReadOnlyList<string>? tools = null, IReadOnlyList<string>? skills = null) =>
        new(Agents) { CommonTools = tools ?? CommonTools, CommonSkills = skills ?? CommonSkills };

    /// <summary>The definition called <paramref name="name"/> (ignoring case), or null.</summary>
    public AgentSpecification? Find(string name) =>
        Agents.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Reads every <c>*.md</c> of <paramref name="directory"/> (not its subfolders) that opens with a frontmatter
    /// (<c>---</c> on its first line) as an agent file, origin <see cref="AgentOrigin.Catalog"/>; a <c>.md</c> without one
    /// is not an agent (the prompt file an agent names, a note) and is left out. A <c>prompt</c> that names a <c>.md</c>
    /// file is read from the folder of the agent file. The agents are in the order of their file names.
    /// </summary>
    /// <param name="directory">The folder.</param>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="AgentFormatException">A file does not follow the format; the message names it.</exception>
    public static IReadOnlyList<AgentSpecification> LoadDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string folder = Path.GetFullPath(directory);
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"The agents folder '{folder}' does not exist.");
        }

        return [.. Directory.EnumerateFiles(folder, "*.md")
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(file => (File: file, Text: File.ReadAllText(file)))
            .Where(agent => OpensWithFrontmatter(agent.Text))
            .Select(agent => AgentSpecification.ParseMarkdown(agent.Text, AgentOrigin.Catalog, agent.File, name => ReadBeside(folder, name)))];
    }

    private static bool OpensWithFrontmatter(string text)
    {
        string first = text.TrimStart('\uFEFF').Split('\n', 2)[0];
        return first.TrimEnd('\r', ' ', '\t') == "---";
    }

    /// <summary>A file named in an agent file, read from its folder; a name that leaves the folder is refused.</summary>
    internal static string ReadBeside(string folder, string name)
    {
        string path = Path.GetFullPath(Path.Combine(folder, name));
        string root = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{name}' is outside the folder of the agent file.");
        }

        return File.ReadAllText(path).ReplaceLineEndings("\n").Trim('\n');
    }

    /// <summary>
    /// What does not resolve in <paramref name="agent"/> with <paramref name="resolution"/>: a profile or a provider that
    /// is not configured, a tool or a skill that is not registered, a tool the coordinator reserves. Empty when it builds.
    /// </summary>
    public static IReadOnlyList<string> Problems(AgentSpecification agent, AgentResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(resolution);
        List<string> problems = [];
        if (TryProfile(agent, resolution, out _) is { } profileProblem)
        {
            problems.Add(profileProblem);
        }

        foreach (string tool in agent.Tools)
        {
            if (AgentToolNames.IsReservedForAgents(tool))
            {
                problems.Add($"the tool '{tool}' is added by the coordinator and cannot be granted");
            }
            else if (resolution.Tools?.Invoke(tool) == null)
            {
                problems.Add($"the tool '{tool}' is not registered");
            }
        }

        problems.AddRange(agent.Skills.Where(s => resolution.Skills?.Invoke(s) == null).Select(s => $"the skill '{s}' is not registered"));
        return problems;
    }

    /// <summary>
    /// The agent of the definition <paramref name="name"/>: its profile, instructions, user prompt template, inference
    /// overrides, tools and skills, resolved with <paramref name="resolution"/>; with <paramref name="withCommon"/>, the
    /// catalog's common tools and skills too (<see cref="LlmAgent.WithCommon"/>).
    /// </summary>
    /// <exception cref="ArgumentException">There is no agent of that name.</exception>
    /// <exception cref="InvalidOperationException">Something does not resolve (<see cref="Problems"/>); the message lists everything.</exception>
    public LlmAgent ToAgent(string name, AgentResolution resolution, bool withCommon = false)
    {
        AgentSpecification agent = Find(name) ?? throw new ArgumentException($"The catalog has no agent '{name}'. Agents: {string.Join(", ", Agents.Select(a => a.Name))}.", nameof(name));
        LlmAgent built = Build(agent, resolution);
        return withCommon ? built.WithCommon(ResolveCommonTools(resolution), ResolveCommonSkills(resolution)) : built;
    }

    /// <summary>The agent of <paramref name="agent"/> (see <see cref="ToAgent"/>), without the catalog's common ones.</summary>
    /// <exception cref="InvalidOperationException">Something does not resolve; the message lists everything.</exception>
    public static LlmAgent Build(AgentSpecification agent, AgentResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(resolution);
        IReadOnlyList<string> problems = Problems(agent, resolution);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' cannot be built: {string.Join("; ", problems)}.");
        }

        TryProfile(agent, resolution, out LlmProfile? profile);
        return new LlmAgent
        {
            Name = agent.Name,
            Description = agent.Description,
            Profile = profile!,
            SystemPrompt = agent.SystemPrompt,
            PromptTemplate = agent.PromptTemplate,
            InferenceOverrides = agent.Inference,
            Tools = [.. agent.Tools.Select(t => resolution.Tools!(t)!)],
            Skills = [.. agent.Skills.Select(s => resolution.Skills!(s)!)]
        };
    }

    /// <summary>The catalog's common tools, resolved.</summary>
    /// <exception cref="InvalidOperationException">One is not registered.</exception>
    public IReadOnlyList<ITool> ResolveCommonTools(AgentResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        List<string> missing = [.. CommonTools.Where(t => resolution.Tools?.Invoke(t) == null)];
        return missing.Count > 0
            ? throw new InvalidOperationException($"The common tool(s) {string.Join(", ", missing.Select(m => $"'{m}'"))} of the agent catalog are not registered.")
            : [.. CommonTools.Select(t => resolution.Tools!(t)!)];
    }

    /// <summary>The catalog's common skills, resolved.</summary>
    /// <exception cref="InvalidOperationException">One is not registered.</exception>
    public IReadOnlyList<SkillDefinition> ResolveCommonSkills(AgentResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        List<string> missing = [.. CommonSkills.Where(s => resolution.Skills?.Invoke(s) == null)];
        return missing.Count > 0
            ? throw new InvalidOperationException($"The common skill(s) {string.Join(", ", missing.Select(m => $"'{m}'"))} of the agent catalog are not registered.")
            : [.. CommonSkills.Select(s => resolution.Skills!(s)!)];
    }

    /// <summary>The profile of an agent (see <see cref="AgentResolution"/>); the problem when it has none that resolves.</summary>
    private static string? TryProfile(AgentSpecification agent, AgentResolution resolution, out LlmProfile? profile)
    {
        profile = resolution.ProfileFor?.Invoke(agent);
        if (profile != null)
        {
            return null;
        }

        if (agent.ModelProblem() is { } modelProblem)
        {
            return modelProblem;
        }

        LlmEnvironment? environment = resolution.Environment;
        if (!string.IsNullOrWhiteSpace(agent.Profile))
        {
            if (environment != null && environment.TryGetProfile(agent.Profile, out profile))
            {
                return null;
            }

            return $"the profile '{agent.Profile}' is not configured (profiles: {(environment == null ? "(no LLM environment)" : string.Join(", ", environment.Names))})";
        }

        if (agent.HasExplicitModel)
        {
            if (environment != null && environment.Providers.TryGetValue(agent.Provider!, out LlmProvider? provider))
            {
                profile = new LlmProfile { Provider = provider, Model = agent.Model! };
                return null;
            }

            return $"the provider '{agent.Provider}' is not configured";
        }

        profile = resolution.DefaultProfile;
        if (profile == null && environment != null && environment.TryGetProfile(null, out LlmProfile? fallback))
        {
            profile = fallback;
        }

        return profile == null ? "it names no profile and there is no default one" : null;
    }
}
