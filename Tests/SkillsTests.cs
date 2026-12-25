using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Base;
using AITaskAgent.LLM.Tools.Implementation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Tests;

/// <summary>
/// Skills in the Agent Skills format: reading <c>SKILL.md</c>, the folder and in-memory sources, the guarded reading of a
/// skill's files, the <c>load_skill</c> tool, and how an LLM step uses them: the index of auto skills in its system
/// prompt, the explicit activation for one turn (kept across a suspension), the role's skills and their binding from
/// configuration.
/// </summary>
public sealed class SkillsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aitaskagent-skills-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string WriteSkill(string folder, string skillMarkdown, Dictionary<string, string>? files = null)
    {
        string dir = Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), skillMarkdown);
        foreach (var (path, text) in files ?? [])
        {
            string full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        return dir;
    }

    private static string Md(string name, string description, string body = "Do it well.", string extra = "") =>
        $"---\nname: {name}\ndescription: {description}\n{extra}---\n\n{body}\n";

    // ── Format ───────────────────────────────────────────────────────────────

    [Fact]
    public void A_skill_md_gives_name_description_instructions_and_is_auto_by_default()
    {
        var skill = SkillDefinition.Parse("\uFEFF---\r\nname: code-review\r\ndescription: >\r\n  Reviews code\r\n  for bugs.\r\nlicense: MIT\r\n---\r\n\r\n# Review\r\nLook for bugs.\r\n");

        Assert.Equal("code-review", skill.Name);
        Assert.Equal("Reviews code for bugs.", skill.Description);
        Assert.Equal("# Review\nLook for bugs.", skill.Instructions);
        Assert.Equal(SkillInvocation.Auto, skill.Invocation);
        Assert.Equal("MIT", (string?)skill.Metadata["license"]);
        Assert.False(skill.Metadata.ContainsKey("name"));
    }

    [Theory]
    [InlineData("auto", SkillInvocation.Auto)]
    [InlineData("Explicit", SkillInvocation.Explicit)]
    public void Invocation_is_read_from_the_frontmatter(string value, SkillInvocation expected)
    {
        Assert.Equal(expected, SkillDefinition.Parse(Md("x", "d", extra: $"invocation: {value}\n")).Invocation);
    }

    [Theory]
    [InlineData("no frontmatter here")]
    [InlineData("---\nname: x\ndescription: d\n")]
    [InlineData("---\nname: Bad Name\ndescription: d\n---\nbody")]
    [InlineData("---\nname: x\n---\nbody")]
    [InlineData("---\nname: x\ndescription: d\ninvocation: sometimes\n---\nbody")]
    [InlineData("---\nname: x\ndescription: d\ninvocation: 1\n---\nbody")]
    [InlineData("---\nname: [x\n---\nbody")]
    public void A_malformed_skill_md_is_a_format_error(string text)
    {
        Assert.Throws<SkillFormatException>(() => SkillDefinition.Parse(text));
    }

    // ── Sources and files ────────────────────────────────────────────────────

    [Fact]
    public void A_folder_source_reads_each_skill_folder_and_skips_the_bad_ones_with_a_problem()
    {
        WriteSkill("code-review", Md("code-review", "Reviews code", extra: "disable-model-invocation: false\n"), new() { ["references/checklist.md"] = "- nulls" });
        WriteSkill("broken", "no frontmatter");
        WriteSkill("renamed", Md("other-name", "Named unlike its folder"));
        Directory.CreateDirectory(Path.Combine(_root, "not-a-skill"));

        var source = new DirectorySkillSource(_root);
        var skills = source.LoadSkills().ToList();

        Assert.Equal(["code-review", "other-name"], skills.Select(s => s.Name));
        Assert.Equal(SkillInvocation.Auto, skills[0].Invocation);
        Assert.Equal(["references/checklist.md"], skills[0].Resources!.List());
        Assert.Equal(2, source.Problems.Count);
        Assert.Contains(source.Problems, p => p.Contains("broken"));
        Assert.Contains(source.Problems, p => p.Contains("other-name") && p.Contains("renamed"));
    }

    [Fact]
    public void A_folder_with_its_own_skill_md_is_one_skill_and_a_missing_folder_gives_none()
    {
        string dir = WriteSkill("single", Md("single", "One skill"));

        Assert.Equal("single", Assert.Single(new DirectorySkillSource(dir).LoadSkills()).Name);

        var missing = new DirectorySkillSource(Path.Combine(_root, "nowhere"));
        Assert.Empty(missing.LoadSkills());
        Assert.Single(missing.Problems);
    }

    [Fact]
    public void A_skill_md_larger_than_the_limit_is_skipped()
    {
        WriteSkill("big", Md("big", "Big", body: new string('x', 2000)));

        var source = new DirectorySkillSource(_root, new SkillLoadOptions { MaxSkillFileBytes = 1000 });

        Assert.Empty(source.LoadSkills());
        Assert.Contains("1000", Assert.Single(source.Problems));
    }

    [Fact]
    public async Task The_files_of_a_skill_are_read_only_inside_its_folder_and_within_the_size_limit()
    {
        string dir = WriteSkill("guarded", Md("guarded", "Guarded"), new()
        {
            ["references/guide.md"] = "the guide",
            ["big.txt"] = new string('x', 500)
        });
        File.WriteAllText(Path.Combine(_root, "outside.txt"), "secret");
        var resources = new DirectorySkillResources(dir, new SkillLoadOptions { MaxResourceBytes = 100 });

        Assert.Equal(["big.txt", "references/guide.md"], resources.List());
        Assert.Equal("the guide", await resources.ReadAsync("references/guide.md"));
        Assert.Equal("the guide", await resources.ReadAsync("references\\..\\references/guide.md"));

        foreach (string bad in new[] { "../outside.txt", "references/../../outside.txt", Path.Combine(_root, "outside.txt"), "C:outside.txt", "..\\outside.txt", "references\\..\\..\\outside.txt", "", "missing.md", "big.txt" })
        {
            await Assert.ThrowsAsync<SkillResourceException>(() => resources.ReadAsync(bad));
        }
    }

    [Fact]
    public async Task In_memory_skills_carry_their_files()
    {
        var source = new InMemorySkillSource().Add(Md("mem", "In memory"), new Dictionary<string, string> { ["a/b.md"] = "B" });
        var skill = Assert.Single(source.LoadSkills());

        Assert.Equal(["a/b.md"], skill.Resources!.List());
        Assert.Equal("B", await skill.Resources.ReadAsync("a\\b.md"));
        await Assert.ThrowsAsync<SkillResourceException>(() => skill.Resources.ReadAsync("../a/b.md"));
    }

    [Fact]
    public void The_registry_publishes_every_skill_in_the_slash_space_with_its_argument_hint()
    {
        var registry = new SkillRegistry([new InMemorySkillSource(
            new SkillDefinition { Name = "b-skill", Description = "B", Instructions = "b", Invocation = SkillInvocation.Auto },
            SkillDefinition.Parse(Md("a-skill", "A", extra: "argument-hint: <file>\n")))]);

        Assert.Equal(["a-skill", "b-skill"], registry.GetAllSkills().Select(s => s.Name));
        Assert.Equal(["b-skill"], registry.GetSkills("b-skill", "missing").Select(s => s.Name));
        Assert.Equal("/a-skill <file>", registry.GetSlashEntries()[0].Usage);
    }

    // ── load_skill ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Load_skill_returns_the_instructions_with_the_files_and_reads_a_file_and_reports_errors_as_text()
    {
        var skill = new SkillDefinition
        {
            Name = "review", Description = "Reviews", Instructions = "Check nulls.", Invocation = SkillInvocation.Auto,
            Resources = new InMemorySkillResources(new Dictionary<string, string> { ["checklist.md"] = "- nulls" })
        };
        var tool = new LoadSkillTool([skill]);
        var context = new PipelineContext(null, new ServiceCollection().BuildServiceProvider());

        string loaded = await tool.ExecuteAsync("""{"name":"review"}""", context, "Agent", NullLogger.Instance);
        Assert.Contains("Check nulls.", loaded);
        Assert.Contains("checklist.md", loaded);

        Assert.Equal("- nulls", await tool.ExecuteAsync("""{"name":"review","file":"checklist.md"}""", context, "Agent", NullLogger.Instance));
        Assert.StartsWith("Error:", await tool.ExecuteAsync("""{"name":"review","file":"../x"}""", context, "Agent", NullLogger.Instance));
        Assert.Contains("review", await tool.ExecuteAsync("""{"name":"nope"}""", context, "Agent", NullLogger.Instance));
        Assert.StartsWith("Error:", await tool.ExecuteAsync("not json", context, "Agent", NullLogger.Instance));
        Assert.True(tool.IsReadOnly);
        Assert.StartsWith("[skill loaded] review", tool.SummarizeResult("""{"name":"review"}""", loaded));
    }

    [Fact]
    public async Task Load_skill_takes_an_empty_file_as_no_file_and_suggests_the_closest_name()
    {
        SkillDefinition Skill(string name) => new() { Name = name, Description = name, Instructions = name + "-BODY", Invocation = SkillInvocation.Auto };
        var tool = new LoadSkillTool([Skill("excalidraw-diagrams"), Skill("redaccion-concisa")]);
        var context = new PipelineContext(null, new ServiceCollection().BuildServiceProvider());

        Assert.Contains("excalidraw-diagrams-BODY", await tool.ExecuteAsync("""{"name":"excalidraw-diagrams","file":""}""", context, "Agent", NullLogger.Instance));
        Assert.Contains("Did you mean 'excalidraw-diagrams'?",
            await tool.ExecuteAsync("""{"name":"excalidraw-diagrams at no","file":""}""", context, "Agent", NullLogger.Instance));
        Assert.Contains("Did you mean 'redaccion-concisa'?", await tool.ExecuteAsync("""{"name":"redaccion-consisa"}""", context, "Agent", NullLogger.Instance));
        Assert.DoesNotContain("Did you mean", await tool.ExecuteAsync("""{"name":"zzz"}""", context, "Agent", NullLogger.Instance));
    }

    // ── In an LLM step ───────────────────────────────────────────────────────

    /// <summary>Records every request; answers with the scripted responses in order, then with "done".</summary>
    private sealed class RecordingService(params Func<LlmRequest, LlmResponse>[] script) : ILlmService
    {
        private int _calls;

        public ConcurrentQueue<(string SystemPrompt, List<string> Tools, string LastMessage)> Requests { get; } = new();

        public string Name => "recording";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue((request.SystemPrompt ?? "", [.. (request.Tools ?? []).Select(t => t.Name)],
                request.Conversation.History.Messages[^1].Content ?? ""));
            int call = Interlocked.Increment(ref _calls) - 1;
            var response = call < script.Length ? script[call](request) : new LlmResponse { Content = "done", FinishReason = FinishReason.Stop };
            return Task.FromResult(LlmResult.Success([response]));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    private static readonly IServiceProvider NoServices = new ServiceCollection().BuildServiceProvider();

    private static readonly SkillDefinition AutoReview = new() { Name = "code-review", Description = "Reviews code for bugs", Instructions = "REVIEW-INSTRUCTIONS", Invocation = SkillInvocation.Auto };
    private static readonly SkillDefinition ExplicitDeploy = new() { Name = "deploy", Description = "Deploys the app", Instructions = "DEPLOY-INSTRUCTIONS", Invocation = SkillInvocation.Explicit };

    private static StatelessTemplateLlmStep<StepResult<string>, LlmStringStepResult> NewStep(ILlmService service, IReadOnlyList<SkillDefinition>? agentSkills = null, string name = "Agent") =>
        new(name, new LlmAgent { Profile = new LlmProfile { Provider = new LlmProvider { Service = service }, Model = "m" }, Skills = agentSkills ?? [] },
            promptTemplateString: "Do the task", systemTemplateString: "You help");

    private static Task<IStepResult> Run(BaseLlmStep step, PipelineContext context) =>
        new Pipeline().ExecuteAsync("run", [step], new StepResult<string>(new EmptyStep(), "go"), context);

    [Fact]
    public async Task Auto_skills_are_indexed_and_loadable_while_explicit_ones_cost_nothing()
    {
        var service = new RecordingService();
        var step = NewStep(service, [AutoReview, ExplicitDeploy]);

        Assert.Equal(2, step.EffectiveSkills.Count);
        var result = await Run(step, new LlmPipelineContext(null, NoServices));

        Assert.False(result.HasError, result.Error?.Message);
        var (system, tools, _) = Assert.Single(service.Requests);
        Assert.Contains("## SKILLS", system);
        Assert.Contains("**code-review**: Reviews code for bugs", system);
        Assert.DoesNotContain("REVIEW-INSTRUCTIONS", system);
        Assert.DoesNotContain("deploy", system);
        Assert.Equal([LoadSkillTool.ToolName], tools);
    }

    [Fact]
    public async Task A_step_with_only_explicit_skills_sends_no_index_and_no_tool()
    {
        var service = new RecordingService();

        await Run(NewStep(service, [ExplicitDeploy]), new LlmPipelineContext(null, NoServices));

        var (system, tools, _) = Assert.Single(service.Requests);
        Assert.DoesNotContain("SKILLS", system);
        Assert.Empty(tools);
    }

    [Fact]
    public async Task The_model_loads_an_auto_skill_with_load_skill_in_the_tool_loop()
    {
        var service = new RecordingService(
            _ => new LlmResponse
            {
                Content = "",
                FinishReason = FinishReason.ToolCalls,
                ToolCalls = [new ToolCall { Id = "c1", Name = LoadSkillTool.ToolName, Arguments = """{"name":"code-review"}""" }]
            });

        var result = await Run(NewStep(service, [AutoReview]), new LlmPipelineContext(null, NoServices));

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal(2, service.Requests.Count);
        Assert.Contains("REVIEW-INSTRUCTIONS", service.Requests.Last().LastMessage);
    }

    [Fact]
    public async Task The_index_respects_its_size_limit()
    {
        List<SkillDefinition> many = [.. Enumerable.Range(0, 50).Select(i => new SkillDefinition { Name = $"skill-{i:00}", Description = new string('d', 200), Instructions = "x", Invocation = SkillInvocation.Auto })];
        var service = new RecordingService();
        var step = NewStep(service, many);
        step.SkillIndexMaxCharacters = 1000;

        await Run(step, new LlmPipelineContext(null, NoServices));

        string system = Assert.Single(service.Requests).SystemPrompt;
        Assert.Contains("skill-00", system);
        Assert.DoesNotContain("skill-49", system);
        Assert.Contains("more skill(s) not listed", system);
    }

    [Fact]
    public async Task An_activated_skill_enters_the_next_turn_only()
    {
        var service = new RecordingService();
        var step = NewStep(service);
        var context = new LlmPipelineContext(null, NoServices);

        context.ActivateSkill(ExplicitDeploy, "Agent");
        Assert.Equal(["deploy"], context.GetPendingSkillActivations());

        await Run(step, context);
        Assert.Empty(context.GetPendingSkillActivations());

        // A new run on the same conversation: the activation was spent by the previous turn.
        var again = new LlmPipelineContext(null, NoServices) { Conversation = context.Conversation };
        await Run(step, again);

        var requests = service.Requests.ToList();
        Assert.Contains("## ACTIVE SKILL: deploy", requests[0].SystemPrompt);
        Assert.Contains("DEPLOY-INSTRUCTIONS", requests[0].SystemPrompt);
        Assert.DoesNotContain("DEPLOY-INSTRUCTIONS", requests[1].SystemPrompt);
    }

    [Fact]
    public async Task An_activation_for_another_step_waits_for_it()
    {
        var service = new RecordingService();
        var context = new LlmPipelineContext(null, NoServices);
        context.ActivateSkill(ExplicitDeploy, stepName: "Other");

        await Run(NewStep(service), context);

        Assert.DoesNotContain("DEPLOY-INSTRUCTIONS", Assert.Single(service.Requests).SystemPrompt);
        Assert.Equal(["deploy"], context.GetPendingSkillActivations());
        Assert.Equal(1, context.ClearSkillActivations());
    }

    [Fact]
    public async Task An_active_skill_with_files_gets_load_skill_for_them()
    {
        var withFiles = new SkillDefinition
        {
            Name = "release", Description = "Releases", Instructions = "RELEASE",
            Resources = new InMemorySkillResources(new Dictionary<string, string> { ["steps.md"] = "1. tag" })
        };
        var service = new RecordingService();
        var context = new LlmPipelineContext(null, NoServices);
        context.ActivateSkills(new SkillRegistry([new InMemorySkillSource(withFiles)]), ["/release"], "Agent");

        await Run(NewStep(service), context);

        var (system, tools, _) = Assert.Single(service.Requests);
        Assert.Contains("steps.md", system);
        Assert.Equal([LoadSkillTool.ToolName], tools);
    }

    [Fact]
    public void Activating_an_unknown_name_activates_nothing()
    {
        var context = new PipelineContext(null, NoServices);
        var registry = new SkillRegistry([new InMemorySkillSource(ExplicitDeploy)]);

        Assert.Throws<ArgumentException>(() => context.ActivateSkills(registry, ["deploy", "missing"], "Agent"));
        Assert.Empty(context.GetPendingSkillActivations());
    }

    [Fact]
    public async Task A_suspended_turn_keeps_its_active_skill_when_it_resumes_from_storage()
    {
        var service = new RecordingService(
            _ => new LlmResponse
            {
                Content = "",
                FinishReason = FinishReason.ToolCalls,
                ToolCalls = [new ToolCall { Id = "c1", Name = UserInputRequest.Name, Arguments = """{"question": "Which env?"}""" }]
            });
        StatelessTemplateLlmStep<StepResult<string>, LlmStringStepResult> Step()
        {
            var step = NewStep(service);
            step.Tools = [new RequestUserInputTool()];
            return step;
        }

        var context = new LlmPipelineContext(null, NoServices);
        context.ActivateSkill(ExplicitDeploy, "Agent");
        var first = await Run(Step(), context);
        Assert.IsType<AwaitingInputResult>(first);

        var restored = PipelineContextSerializer.Deserialize(PipelineContextSerializer.Serialize(context), new LlmPipelineContext(null, NoServices));
        var resumed = await new Pipeline().ExecuteAsync("run", [Step()], new StepResult<object>(new EmptyStep("Human"), "prod"), restored);

        Assert.False(resumed.HasError, resumed.Error?.Message);
        Assert.Equal(2, service.Requests.Count);
        Assert.All(service.Requests, r => Assert.Contains("DEPLOY-INSTRUCTIONS", r.SystemPrompt));
    }

    [Fact]
    public async Task A_step_composes_the_skills_of_an_agent_set_later_with_its_own()
    {
        var service = new RecordingService();
        LlmAgent role = new LlmAgent { Profile = new LlmProfile { Provider = new LlmProvider { Service = service }, Model = "m" }, Skills = [AutoReview] };
        var step = new StatelessTemplateLlmStep<StepResult<string>, LlmStringStepResult>("Agent",
            LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = service }, Model = "m" }),
            promptTemplateString: "Do the task", systemTemplateString: "You help");

        Assert.Empty(step.EffectiveSkills);
        step.SetAgent(role);
        Assert.Equal(["code-review"], step.EffectiveSkills.Select(s => s.Name));

        // The step's own skills add to the agent's (agent first, one per name), they do not replace them.
        step.Skills = [ExplicitDeploy];
        step.SetAgent(role);
        Assert.Equal(["code-review", "deploy"], step.EffectiveSkills.Select(s => s.Name));
        Assert.Equal(["deploy"], step.Skills.Select(s => s.Name));
        await Task.CompletedTask;
    }

    // ── Hardening (F4) ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(20000)]  // 40 KB of brackets: over the size limit
    [InlineData(100)]    // within the size limit, over the depth limit
    public void A_deeply_nested_frontmatter_is_a_format_error_and_does_not_take_the_process_down(int depth)
    {
        // YamlDotNet's object deserializer recursed once per level: this text overflowed the stack, which no catch stops.
        string md = "---\nname: x\ndescription: d\nmeta: " + new string('[', depth) + new string(']', depth) + "\n---\nbody";

        Assert.Throws<SkillFormatException>(() => SkillDefinition.Parse(md));
    }

    [Fact]
    public void A_deep_block_nesting_is_a_format_error_and_a_folder_source_skips_it()
    {
        System.Text.StringBuilder yaml = new("---\nname: deep\ndescription: d\n");
        for (int i = 0; i < 80; i++)
        {
            yaml.Append(new string(' ', i)).Append("k").Append(i).Append(":\n");
        }

        yaml.Append(new string(' ', 80)).Append("leaf\n---\nbody");
        Assert.Throws<SkillFormatException>(() => SkillDefinition.Parse(yaml.ToString()));

        WriteSkill("deep", "---\nname: deep\ndescription: d\nmeta: " + new string('[', 30000) + new string(']', 30000) + "\n---\nbody");
        WriteSkill("fine", Md("fine", "Fine"));
        var source = new DirectorySkillSource(_root);

        Assert.Equal(["fine"], source.LoadSkills().Select(s => s.Name));
        Assert.Contains(source.Problems, p => p.Contains("deep"));
    }

    [Theory]
    [InlineData("---\nname: x\ndescription:\n  a: b\n---\nbody")]
    [InlineData("---\nname: [x]\ndescription: d\n---\nbody")]
    [InlineData("---\nname: x\ndescription: d\ninvocation: [auto]\n---\nbody")]
    [InlineData("---\nname: x\ndescription: d\nargument-hint:\n  a: b\n---\nbody")]
    [InlineData("---\nname: x\nname: y\ndescription: d\n---\nbody")]
    [InlineData("---\nname: x\ndescription: d\nmeta:\n  a: 1\n  a: 2\n---\nbody")]
    [InlineData("---\nname: x\ndescription: d\nbase: &b 1\nother: *b\n---\nbody")]
    [InlineData("---\n- name\n- x\n---\nbody")]
    public void Required_fields_must_be_text_and_keys_are_unique(string text)
    {
        Assert.Throws<SkillFormatException>(() => SkillDefinition.Parse(text));
    }

    [Fact]
    public void Other_fields_become_json_metadata_and_argument_hint_is_its_own_property()
    {
        var skill = SkillDefinition.Parse("---\nname: x\ndescription: d\nargument-hint: <file>\nmetadata:\n  author: Ana\n  tags: [a, b]\nempty: ~\n---\nbody");

        Assert.Equal("<file>", skill.ArgumentHint);
        Assert.False(skill.Metadata.ContainsKey(SkillDefinition.ArgumentHintField));
        Assert.Equal("Ana", (string?)skill.Metadata["metadata"]["author"]);
        Assert.Equal(["a", "b"], skill.Metadata["metadata"]["tags"]!.Values<string>());
        Assert.Equal(JTokenType.Null, skill.Metadata["empty"].Type);
    }

    [Fact]
    public void A_skill_built_in_code_checks_its_name_and_description()
    {
        Assert.Throws<SkillFormatException>(() => new SkillDefinition { Name = "Bad Name", Description = "d" });
        Assert.Throws<SkillFormatException>(() => new SkillDefinition { Name = "ok", Description = " " });
        Assert.Equal("d", new SkillDefinition { Name = "ok", Description = " d " }.Description);
    }

    [Fact]
    public async Task Hidden_files_are_neither_listed_nor_read_and_the_listing_skips_dependency_folders()
    {
        string dir = WriteSkill("hidden", Md("hidden", "Hidden"), new()
        {
            [".secret"] = "S",
            [".git/config"] = "C",
            ["node_modules/pkg/index.js"] = "N",
            ["visible.md"] = "V",
            ["a/b/c/d/e/f/g/h/deep.md"] = "D"
        });
        var resources = new DirectorySkillResources(dir, new SkillLoadOptions { MaxListedDepth = 3 });

        Assert.Equal(["visible.md"], resources.List());
        await Assert.ThrowsAsync<SkillResourceException>(() => resources.ReadAsync(".secret"));
        await Assert.ThrowsAsync<SkillResourceException>(() => resources.ReadAsync(".git/config"));
        Assert.Equal("D", await resources.ReadAsync("a/b/c/d/e/f/g/h/deep.md"));
        Assert.Equal("N", await resources.ReadAsync("node_modules/pkg/index.js"));
    }

    [Fact]
    public void The_listing_stops_after_its_entry_budget()
    {
        Dictionary<string, string> files = [];
        for (int i = 0; i < 50; i++)
        {
            files[$"f{i:00}.md"] = "x";
        }

        string dir = WriteSkill("many", Md("many", "Many"), files);

        Assert.True(new DirectorySkillResources(dir, new SkillLoadOptions { MaxScannedEntries = 10 }).List().Count <= 10);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(400)]
    [InlineData(1000)]
    [InlineData(4000)]
    public void The_index_fits_its_limit_heading_and_count_included(int max)
    {
        List<SkillDefinition> many = [.. Enumerable.Range(0, 30).Select(i => new SkillDefinition
        {
            Name = $"skill-{i:00}", Description = new string('d', 150), Invocation = SkillInvocation.Auto
        })];

        string index = SkillPrompt.BuildIndex(many, max);

        Assert.True(index.Length <= max, $"{index.Length} > {max}");
        if (max < 300)
        {
            Assert.Equal("", index);
        }
    }

    [Fact]
    public void An_activation_must_name_its_step_and_a_step_of_another_kind_takes_it_with_the_public_api()
    {
        var context = new PipelineContext(null, NoServices);

        Assert.Throws<ArgumentException>(() => context.ActivateSkill(ExplicitDeploy, ""));
        Assert.Throws<ArgumentNullException>(() => context.ActivateSkill(ExplicitDeploy, null!));

        context.ActivateSkill(ExplicitDeploy, "Custom");
        context.ActivateSkill(AutoReview, "Other");

        Assert.Empty(context.TakeSkillActivations("Nobody"));
        Assert.Equal(["deploy"], context.TakeSkillActivations("Custom").Select(s => s.Name));
        Assert.Empty(context.TakeSkillActivations("Custom"));
        Assert.Equal(["code-review"], context.GetPendingSkillActivations());
    }

    [Fact]
    public async Task A_link_inside_a_skill_is_neither_listed_nor_followed_when_the_system_lets_the_test_create_one()
    {
        string dir = WriteSkill("linked", Md("linked", "Linked"), new() { ["own.md"] = "O" });
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.md"), "S");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(dir, "link"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Windows without Developer Mode or elevation does not let a test create links: nothing to check here.
            return;
        }

        var resources = new DirectorySkillResources(dir);

        Assert.Equal(["own.md"], resources.List());
        await Assert.ThrowsAsync<SkillResourceException>(() => resources.ReadAsync("link/secret.md"));
    }

    /// <summary>Records the system prompt and fails every call with a retriable provider error.</summary>
    private sealed class FailingService : ILlmService
    {
        public ConcurrentQueue<string> SystemPrompts { get; } = new();
        public string Name => "failing";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            SystemPrompts.Enqueue(request.SystemPrompt ?? "");
            return Task.FromResult(LlmResult.Failure(new HttpRequestException("503 Service Unavailable"), true));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    [Fact]
    public async Task A_fallback_of_the_turn_keeps_its_active_skill()
    {
        var primary = new FailingService();
        var fallback = new RecordingService();
        var step = new StatelessTemplateLlmStep<StepResult<string>, LlmStringStepResult>("Agent",
            LlmAgent.FromProfile(new LlmProfile
            {
                Provider = new LlmProvider { Service = primary },
                Model = "m",
                Fallbacks = [new LlmFallback("backup", new LlmProvider { Service = fallback })]
            }),
            promptTemplateString: "Do the task", systemTemplateString: "You help");
        var context = new LlmPipelineContext(null, NoServices);
        context.ActivateSkill(ExplicitDeploy, "Agent");

        var result = await Run(step, context);

        Assert.False(result.HasError, result.Error?.Message);
        Assert.NotEmpty(primary.SystemPrompts);
        Assert.All(primary.SystemPrompts, p => Assert.Contains("DEPLOY-INSTRUCTIONS", p));
        Assert.Contains("DEPLOY-INSTRUCTIONS", Assert.Single(fallback.Requests).SystemPrompt);
        Assert.Empty(context.GetPendingSkillActivations());
    }

    [Fact]
    public async Task Parallel_branches_take_only_the_skills_meant_for_their_step()
    {
        var service = new RecordingService();
        StatelessTemplateLlmStep<StepResult<string>, LlmStringStepResult> Branch(string name) =>
            new(name, LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = service }, Model = "m" }),
                promptTemplateString: "Do the task", systemTemplateString: $"You are {name}");
        var context = new LlmPipelineContext(null, NoServices);
        context.ActivateSkill(ExplicitDeploy, "Left");
        context.ActivateSkill(AutoReview, "Right");

        var result = await new Pipeline().ExecuteAsync("run", [new ParallelStep("Fan", Branch("Left"), Branch("Right"))],
            new StepResult<string>(new EmptyStep(), "go"), context);

        Assert.False(result.HasError, result.Error?.Message);
        var prompts = service.Requests.Select(r => r.SystemPrompt).ToList();
        Assert.Equal(2, prompts.Count);
        string left = Assert.Single(prompts, p => p.Contains("You are Left"));
        string right = Assert.Single(prompts, p => p.Contains("You are Right"));
        Assert.Contains("DEPLOY-INSTRUCTIONS", left);
        Assert.DoesNotContain("REVIEW-INSTRUCTIONS", left);
        Assert.Contains("REVIEW-INSTRUCTIONS", right);
        Assert.DoesNotContain("DEPLOY-INSTRUCTIONS", right);
        Assert.Empty(context.GetPendingSkillActivations());
    }

    /// <summary>A tool of the host's chat step.</summary>
    private sealed class ClockTool : ITool
    {
        public string Name => "clock";
        public string Description => "Tells the time";
        public bool IsReadOnly => true;
        public ToolDefinition GetDefinition() => new() { Name = Name, Description = Description, ParametersJsonSchema = "{}" };
        public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, Microsoft.Extensions.Logging.ILogger logger, CancellationToken cancellationToken) =>
            Task.FromResult("12:00");
    }

    [Fact]
    public async Task A_chat_step_with_tools_of_its_own_gets_load_skill_beside_them_and_uses_both()
    {
        var service = new RecordingService(
            _ => new LlmResponse
            {
                Content = "",
                FinishReason = FinishReason.ToolCalls,
                ToolCalls =
                [
                    new ToolCall { Id = "c1", Name = "clock", Arguments = "{}" },
                    new ToolCall { Id = "c2", Name = LoadSkillTool.ToolName, Arguments = """{"name":"code-review"}""" }
                ]
            });
        var step = new TemplateLlmStep<StepResult<string>, LlmStringStepResult>("Chat",
            new LlmAgent { Profile = new LlmProfile { Provider = new LlmProvider { Service = service }, Model = "m" }, Skills = [AutoReview] },
            promptTemplateString: "{{ input }}", systemTemplateString: "You chat")
        {
            Tools = [new ClockTool()]
        };
        var context = new LlmPipelineContext(null, NoServices);
        context.ActivateSkill(ExplicitDeploy, "Chat");

        var result = await Run(step, context);

        Assert.False(result.HasError, result.Error?.Message);
        var requests = service.Requests.ToList();
        Assert.Equal(2, requests.Count);
        Assert.Equal(["clock", LoadSkillTool.ToolName], requests[0].Tools);
        Assert.Contains("DEPLOY-INSTRUCTIONS", requests[1].SystemPrompt);
        Assert.Contains("REVIEW-INSTRUCTIONS", requests[1].LastMessage);
    }

    // ── Configuration ────────────────────────────────────────────────────────

    private sealed class StubService : ILlmService
    {
        public string Name => "stub";
        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default) => Task.FromResult(LlmResult.Success([]));
        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    // Skills named in configuration exist only under the former Roles key (an entry of Profiles has none): such an entry
    // is published as an agent of its name, with its skills looked up in the registry.
    [Fact]
    public void A_former_Roles_entry_names_its_skills_in_configuration_and_an_unknown_one_is_only_a_warning()
    {
        const string Llm = "AITaskAgent:LlmProviders";
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{Llm}:Providers:P1:BaseUrl"] = "https://example.test",
            [$"{Llm}:Providers:P1:ServiceType"] = "stub",
            [$"{Llm}:Roles:default:Provider"] = "P1",
            [$"{Llm}:Roles:default:Model"] = "m",
            [$"{Llm}:Roles:default:Skills:0"] = "code-review",
            [$"{Llm}:Roles:default:Skills:1"] = "missing",
            [$"{Llm}:Roles:plain:Provider"] = "P1",
            [$"{Llm}:Roles:plain:Model"] = "m"
        }).Build());
        services.AddSingleton<ILlmService, StubService>();
        services.AddAITaskAgent();
        services.AddSkill(AutoReview);
        using var provider = services.BuildServiceProvider();

        var environment = provider.GetRequiredService<IOptions<LlmEnvironment>>().Value;

        Assert.Equal(["code-review"], environment.Agents["default"].Skills.Select(s => s.Name));
        Assert.Empty(environment.Agents["plain"].Skills);
    }
}
