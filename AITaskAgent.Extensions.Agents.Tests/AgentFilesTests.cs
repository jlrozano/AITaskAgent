using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// Agent files (<c>.md</c>: frontmatter + system prompt), the library on them (reading the JSON of the first format),
/// the catalog of a folder and the coordinator it builds.
/// </summary>
public sealed class AgentFilesTests
{
    private static readonly DateTimeOffset Created = new(2026, 12, 19, 10, 30, 0, TimeSpan.Zero);

    // ── format ───────────────────────────────────────────────────────────────

    [Fact]
    public void An_agent_file_reads_back_as_the_same_specification()
    {
        AgentSpecification agent = new("writer", "Writes: texts, \"quoted\".", "You write.\n\nIn Markdown.", null, null, ["web_fetch"], ["tone", "diagrams"], AgentOrigin.Library, Created)
        {
            Profile = "fast",
            Mode = AgentMode.All,
            Inference = new LlmInferenceSettings { Options = new JObject { ["Temperature"] = 0.2, ["UseStreaming"] = true, ["Stop"] = new JArray("END") } },
            PromptTemplate = "Task: {{ input }}"
        };

        string markdown = agent.ToMarkdown();
        AgentSpecification read = AgentSpecification.ParseMarkdown(markdown, AgentOrigin.Library);

        Assert.StartsWith("---\nname: \"writer\"\n", markdown);
        Assert.EndsWith("---\n\nYou write.\n\nIn Markdown.\n", markdown);
        Assert.Equal(agent, read);
    }

    [Fact]
    public void A_hand_written_file_takes_plain_yaml_and_the_defaults()
    {
        AgentSpecification read = AgentSpecification.ParseMarkdown("""
            ---
            name: researcher
            description: Researches a topic.
            provider: openai
            model: gpt-5
            tools:
              - web_fetch
              - web_search
            skills: tone
            inference:
              temperature: 0.5
              usestreaming: true
            colour: blue
            ---
            You research.
            """);

        Assert.Equal(AgentMode.Subagent, read.Mode);
        Assert.Equal(("openai", "gpt-5"), (read.Provider, read.Model));
        Assert.Null(read.Profile);
        Assert.Equal(["web_fetch", "web_search"], read.Tools);
        Assert.Equal(["tone"], read.Skills);
        Assert.Equal(0.5, (double)read.Inference!.Options["temperature"]!);
        Assert.Equal(JTokenType.Boolean, read.Inference.Options["usestreaming"]!.Type);
        Assert.Equal(AgentOrigin.Catalog, read.Origin);
        Assert.Equal(DateTimeOffset.MinValue, read.CreatedAt);
        Assert.Equal("You research.", read.SystemPrompt.Trim());
    }

    [Theory]
    [InlineData("name: Bad Name\ndescription: d", "body", "not a valid agent name")]
    [InlineData("name: a", "body", "no description")]
    [InlineData("name: a\ndescription: d", "", "no instructions")]
    [InlineData("name: a\ndescription: d\nmode: boss", "body", "'mode: boss' is not valid")]
    [InlineData("name: a\ndescription: d\nprofile: fast\nmodel: m", "body", "names a profile and a provider or a model")]
    [InlineData("name: a\ndescription: d\nprovider: p", "body", "'provider' and 'model' go together")]
    public void A_file_that_does_not_follow_the_format_is_refused_saying_why(string frontmatter, string body, string expected)
    {
        AgentFormatException e = Assert.Throws<AgentFormatException>(() =>
            AgentSpecification.ParseMarkdown($"---\n{frontmatter}\n---\n{body}\n", source: "agents/a.md"));

        Assert.Contains(expected, e.Message);
        Assert.Equal("agents/a.md", e.AgentSource);
        Assert.False(AgentSpecification.TryParseMarkdown($"---\n{frontmatter}\n---\n{body}\n", AgentOrigin.Catalog, null, out _, out string? problem));
        Assert.Contains(expected, problem);
    }

    [Fact]
    public void A_file_without_frontmatter_is_refused()
    {
        Assert.Throws<AgentFormatException>(() => AgentSpecification.ParseMarkdown("You write."));
    }

    // ── library ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_library_writes_agent_files_reads_the_first_format_and_migrates_it_on_update()
    {
        string folder = TempFolder();
        try
        {
            File.WriteAllText(Path.Combine(folder, "legacy.json"), """
                { "version": 1, "name": "legacy", "description": "Old one.", "systemPrompt": "Be old.", "provider": "fake", "model": "small",
                  "tools": ["echo"], "skills": [], "origin": "Library", "createdAt": "2026-12-01T00:00:00.0000000+00:00" }
                """);
            FileAgentLibrary library = new(folder);
            AgentSpecification fresh = new("fresh", "New one.", "Be new.", null, null, [], [], AgentOrigin.Conversation, Created) { Profile = "fast" };

            Assert.True(await library.TryAddAsync(fresh));
            Assert.False(await library.TryAddAsync(fresh with { Description = "again" }));
            Assert.True(File.Exists(Path.Combine(folder, "fresh.md")));
            IReadOnlyList<AgentSpecification> listed = await library.ListAsync();
            Assert.Equal(["fresh", "legacy"], listed.Select(a => a.Name).Order());
            AgentSpecification legacy = listed.Single(a => a.Name == "legacy");
            Assert.Equal(("fake", "small", AgentMode.Subagent), (legacy.Provider, legacy.Model, legacy.Mode));
            Assert.Equal(AgentOrigin.Library, (await library.GetAsync("fresh"))!.Origin);

            Assert.True(await library.TryUpdateAsync(legacy with { Description = "Migrated." }));

            Assert.False(File.Exists(Path.Combine(folder, "legacy.json")));
            Assert.Equal("Migrated.", (await library.GetAsync("legacy"))!.Description);
            Assert.True(await library.DeleteAsync("legacy"));
            Assert.Null(await library.GetAsync("legacy"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task The_library_can_pin_the_model_of_a_profile_when_it_writes()
    {
        string folder = TempFolder();
        try
        {
            FileAgentLibrary library = new(folder) { PinModel = profile => profile == "fast" ? new AgentModelChoice("fake", "small") : null };

            await library.TryAddAsync(new AgentSpecification("pinned", "d", "p", null, null, [], [], AgentOrigin.Conversation, Created) { Profile = "fast" });
            await library.TryAddAsync(new AgentSpecification("kept", "d", "p", null, null, [], [], AgentOrigin.Conversation, Created) { Profile = "other" });

            AgentSpecification pinned = (await library.GetAsync("pinned"))!;
            Assert.Equal((null, "fake", "small"), (pinned.Profile, pinned.Provider, pinned.Model));
            Assert.Equal("other", (await library.GetAsync("kept"))!.Profile);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ── catalog ──────────────────────────────────────────────────────────────

    [Fact]
    public void A_catalog_folder_builds_agents_on_their_profile_with_the_common_tools_and_skills()
    {
        string folder = TempFolder();
        try
        {
            WriteAgents(folder);
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "not an agent");
            (AgentResolution resolution, LlmProfile fast, _) = Resolution();
            AgentCatalog catalog = new AgentCatalog(AgentCatalog.LoadDirectory(folder)).WithCommon(tools: ["time"], skills: ["tone"]);

            LlmAgent writer = catalog.ToAgent("WRITER", resolution, withCommon: true);

            Assert.Equal(["boss", "helper", "writer"], catalog.Agents.Select(a => a.Name));
            Assert.Same(fast, writer.Profile);
            Assert.Equal("Write about {{ input }}.", writer.PromptTemplate);
            Assert.Equal(["echo"], writer.Tools.Select(t => t.Name));
            Assert.Equal(["time"], writer.CommonTools.Select(t => t.Name));
            Assert.Equal(["tone"], writer.CommonSkills.Select(s => s.Name));
            Assert.Equal(0.1f, writer.InferenceOverrides!.Temperature);
            Assert.Equal(["boss", "writer"], catalog.Without("helper").Agents.Select(a => a.Name));
            Assert.Equal(["time"], catalog.Without("helper").CommonTools);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void An_agent_that_does_not_resolve_lists_every_problem()
    {
        (AgentResolution resolution, _, _) = Resolution();
        AgentSpecification agent = new("broken", "d", "p", null, null, ["missing_tool", "ask_user"], ["missing-skill"], AgentOrigin.Catalog, Created) { Profile = "nope" };

        InvalidOperationException e = Assert.Throws<InvalidOperationException>(() => AgentCatalog.Build(agent, resolution));

        Assert.Contains("profile 'nope' is not configured", e.Message);
        Assert.Contains("'missing_tool' is not registered", e.Message);
        Assert.Contains("'ask_user' is added by the coordinator", e.Message);
        Assert.Contains("'missing-skill' is not registered", e.Message);
    }

    [Fact]
    public void An_agent_naming_no_model_runs_on_the_default_profile_of_the_resolution_or_of_the_environment()
    {
        (AgentResolution resolution, LlmProfile fast, LlmProfile slow) = Resolution();
        AgentSpecification agent = new("plain", "d", "p", null, null, [], [], AgentOrigin.Catalog, Created);
        AgentSpecification explicitModel = agent with { Provider = "fake", Model = "big" };

        Assert.Same(fast, AgentCatalog.Build(agent, resolution).Profile);
        Assert.Same(slow, AgentCatalog.Build(agent, resolution with { DefaultProfile = slow }).Profile);
        Assert.Equal("big", AgentCatalog.Build(explicitModel, resolution).Profile.Model);
        Assert.Same(slow, AgentCatalog.Build(explicitModel, resolution with { ProfileFor = _ => slow }).Profile);
    }

    [Fact]
    public void A_coordinator_from_a_catalog_takes_its_principal_by_name_and_checks_the_modes()
    {
        string folder = TempFolder();
        try
        {
            WriteAgents(folder);
            (AgentResolution resolution, _, _) = Resolution();
            AgentCatalog catalog = new AgentCatalog(AgentCatalog.LoadDirectory(folder)).WithCommon(tools: ["time"]);
            List<string> configured = [];

            AgentCoordinatorStep coordinator = AgentCoordinatorStep.FromCatalog("Coordinator", catalog, "boss", resolution,
                configure: (agent, step) => configured.Add(agent.Name + ":" + step.Name));

            Assert.Equal("boss", coordinator.Principal.Name);
            Assert.Equal("Lead.", coordinator.Principal.Agent.SystemPrompt);
            Assert.Equal(["writer"], coordinator.Agents.Select(a => a.Name));
            Assert.Equal(["boss:boss", "writer:writer"], configured);
            Assert.Contains(coordinator.SharedTools, t => t.Name == "time");
            ArgumentException subagent = Assert.Throws<ArgumentException>(() => AgentCoordinatorStep.FromCatalog("C", catalog, "writer", resolution));
            Assert.Contains("mode subagent", subagent.Message);
            Assert.Throws<ArgumentException>(() => AgentCoordinatorStep.FromCatalog("C", catalog, "nobody", resolution));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AddAgentsFromDirectory_registers_the_catalog_of_the_folder()
    {
        string folder = TempFolder();
        try
        {
            WriteAgents(folder);
            ServiceCollection services = new();
            services.AddAgentsFromDirectory(folder, c => c.WithCommon(tools: ["time"]));

            AgentCatalog catalog = services.BuildServiceProvider().GetRequiredService<AgentCatalog>();

            Assert.Equal(3, catalog.Agents.Count);
            Assert.Equal(["time"], catalog.CommonTools);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static void WriteAgents(string folder)
    {
        File.WriteAllText(Path.Combine(folder, "boss.md"), "---\nname: boss\ndescription: Leads.\nmode: primary\n---\nLead.\n");
        File.WriteAllText(Path.Combine(folder, "helper.md"), "---\nname: helper\ndescription: Helps the boss only.\nmode: primary\n---\nHelp.\n");
        File.WriteAllText(Path.Combine(folder, "writer.md"),
            "---\nname: writer\ndescription: Writes.\nprofile: fast\ntools: [echo]\ninference: { Temperature: 0.1 }\nprompt: writer-prompt.md\n---\nWrite.\n");
        // Its prompt file: a .md without frontmatter, so not an agent of the folder.
        File.WriteAllText(Path.Combine(folder, "writer-prompt.md"), "Write about {{ input }}.\n");
    }

    /// <summary>Profiles <c>fast</c> (the default) and <c>slow</c> on provider <c>fake</c>; tools <c>echo</c> and <c>time</c>; skill <c>tone</c>.</summary>
    private static (AgentResolution Resolution, LlmProfile Fast, LlmProfile Slow) Resolution()
    {
        LlmProvider provider = new() { Name = "fake", Service = new ScriptedLlmService((_, _) => Task.FromResult(ScriptedLlmService.Text("ok"))) };
        LlmProfile fast = new() { Name = "fast", Provider = provider, Model = "small" };
        LlmProfile slow = new() { Name = "slow", Provider = provider, Model = "large" };
        LlmEnvironment environment = new()
        {
            Providers = { ["fake"] = provider },
            Profiles = { ["fast"] = fast, ["slow"] = slow },
            DefaultProfile = "fast"
        };
        Dictionary<string, NamedTool> tools = new(StringComparer.OrdinalIgnoreCase) { ["echo"] = new("echo"), ["time"] = new("time") };
        SkillDefinition tone = new() { Name = "tone", Description = "House style.", Instructions = "Short sentences." };
        return (new AgentResolution
        {
            Environment = environment,
            Tools = name => tools.GetValueOrDefault(name),
            Skills = name => name == "tone" ? tone : null
        }, fast, slow);
    }

    private static string TempFolder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "agent-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private sealed class NamedTool(string name) : LlmTool
    {
        public override string Name => name;

        public override string Description => $"Tool {name}.";

        protected override BinaryData ParametersSchema => BinaryData.FromString("""{ "type": "object", "properties": {} }""");

        protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken) =>
            Task.FromResult(name);
    }
}
