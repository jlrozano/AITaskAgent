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
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Tests;

/// <summary>
/// The profile/agent split: the three composition rules of <see cref="LlmAgent"/> (system prompt, tools and skills,
/// inference), the resolver of <see cref="LlmEnvironment"/> and the <see cref="LlmRole"/> facade.
/// </summary>
public sealed class LlmAgentCompositionTests
{
    // ── System prompt: agent + "\n\n" + step ─────────────────────────────────

    [Theory]
    [InlineData("Agent.", "Step.", "Agent.\n\nStep.")]
    [InlineData("Agent.\n\n", "\nStep.", "Agent.\n\nStep.")]
    [InlineData("Agent.", null, "Agent.")]
    [InlineData(null, "Step.", "Step.")]
    [InlineData("  ", "Step.", "Step.")]
    [InlineData(null, null, null)]
    public void The_system_prompt_is_the_agents_then_the_steps(string? agent, string? step, string? expected)
    {
        Assert.Equal(expected, LlmAgent.ComposeSystemPrompt(agent, step));
    }

    // ── Tools and skills: common < agent < step, one per name ────────────────

    [Fact]
    public void Tools_are_common_then_agent_then_step_and_a_later_one_of_the_same_name_wins_keeping_the_first_place()
    {
        NamedTool commonTime = new("time"), commonFetch = new("fetch");
        NamedTool agentFetch = new("FETCH"), agentSearch = new("search");
        NamedTool stepSearch = new("search"), stepWrite = new("write");
        LlmAgent agent = new LlmAgent { Profile = Profile(new CapturingLlm()), Tools = [agentFetch, agentSearch] }
            .WithCommon([commonTime, commonFetch], null);

        IReadOnlyList<ITool> tools = agent.ComposeTools([stepSearch, stepWrite]);

        Assert.Equal(["time", "FETCH", "search", "write"], tools.Select(t => t.Name));
        Assert.Same(agentFetch, tools[1]);
        Assert.Same(stepSearch, tools[2]);
    }

    [Fact]
    public void Common_tools_added_twice_keep_the_first_of_each_name()
    {
        NamedTool first = new("time"), second = new("Time");
        LlmAgent agent = LlmAgent.FromProfile(Profile(new CapturingLlm())).WithCommon([first], null).WithCommon([second], null);

        Assert.Same(first, Assert.Single(agent.CommonTools));
    }

    [Fact]
    public void Skills_follow_the_same_rule_as_tools()
    {
        SkillDefinition common = Skill("tone"), agentTone = Skill("tone"), stepDiagram = Skill("diagrams");
        LlmAgent agent = new LlmAgent { Profile = Profile(new CapturingLlm()), Skills = [agentTone] }.WithCommon(null, [common]);

        IReadOnlyList<SkillDefinition> skills = agent.ComposeSkills([stepDiagram]);

        Assert.Equal(["tone", "diagrams"], skills.Select(s => s.Name));
        Assert.Same(agentTone, skills[0]);
    }

    // ── Inference: configured < agent overrides, keys the provider does not declare left out ─

    [Fact]
    public void The_agent_overrides_go_over_the_configured_settings_key_by_key_ignoring_case()
    {
        LlmAgent agent = new() { Profile = Profile(new CapturingLlm()), InferenceOverrides = Settings(new JObject { ["temperature"] = 0.1 }) };
        LlmInferenceSettings configured = Settings(new JObject { ["Temperature"] = 0.9, ["MaxTokens"] = 100 });

        LlmInferenceSettings applied = agent.InferenceFor(new LlmProvider { Service = new CapturingLlm() }, configured)!;

        Assert.Equal(0.1f, applied.Temperature);
        Assert.Equal(100, applied.MaxTokens);
        Assert.Equal(0.9f, configured.Temperature);
        Assert.Equal(2, applied.Options.Count);
    }

    [Fact]
    public void An_override_the_provider_does_not_declare_is_left_out_so_a_fallback_gets_only_its_keys()
    {
        LlmAgent agent = new()
        {
            Profile = Profile(new CapturingLlm()),
            InferenceOverrides = Settings(new JObject { ["Temperature"] = 0.2, ["ReasoningEffort"] = "high" })
        };
        LlmProvider fallback = new() { Service = new CapturingLlm(), InferenceKeys = new HashSet<string>(["Temperature"], StringComparer.OrdinalIgnoreCase) };
        LlmProvider noKeyMatches = new() { Service = new CapturingLlm(), InferenceKeys = new HashSet<string>(["TopP"], StringComparer.OrdinalIgnoreCase) };
        LlmInferenceSettings configured = Settings(new JObject { ["MaxTokens"] = 50 });

        LlmInferenceSettings applied = agent.InferenceFor(fallback, configured)!;

        Assert.Equal(0.2f, applied.Temperature);
        Assert.Null(applied.Options.Property("ReasoningEffort", StringComparison.OrdinalIgnoreCase));
        Assert.Same(configured, agent.InferenceFor(noKeyMatches, configured));
    }

    [Fact]
    public void Without_overrides_the_configured_settings_are_returned_as_they_are()
    {
        LlmInferenceSettings configured = Settings(new JObject { ["Temperature"] = 0.5 });

        Assert.Same(configured, LlmAgent.FromProfile(Profile(new CapturingLlm())).InferenceFor(new LlmProvider { Service = new CapturingLlm() }, configured));
    }

    // ── The three rules on a real step ───────────────────────────────────────

    [Fact]
    public async Task A_step_sends_the_composed_prompt_tools_and_inference()
    {
        CapturingLlm llm = new();
        LlmAgent agent = new LlmAgent
        {
            Profile = Profile(llm, Settings(new JObject { ["Temperature"] = 0.9 })),
            SystemPrompt = "You are the agent.",
            Tools = [new NamedTool("search")],
            InferenceOverrides = Settings(new JObject { ["Temperature"] = 0.3 })
        }.WithCommon([new NamedTool("time")], null);
        BaseLlmStep<IStepResult, LlmStringStepResult> step = new("Ask", agent, "go", "Answer briefly.") { Tools = [new NamedTool("write")] };

        IStepResult result = await new Pipeline().ExecuteAsync("run", [step], new StepResult<string>(new EmptyStep(), "x"), new LlmPipelineContext());

        Assert.False(result.HasError, result.Error?.Message);
        LlmRequest request = Assert.Single(llm.Requests);
        // The step adds its tool guide after the composed prompt.
        Assert.StartsWith("You are the agent.\n\nAnswer briefly.", request.SystemPrompt);
        Assert.Equal(["time", "search", "write"], request.Tools!.Select(t => t.Name));
        Assert.Equal(0.3f, request.Temperature);
        Assert.Equal(["write"], step.Tools.Select(t => t.Name));
    }

    // ── FromProfile, resolver and the LlmRole facade ─────────────────────────

    [Fact]
    public void FromProfile_is_the_profile_alone()
    {
        LlmProfile profile = Profile(new CapturingLlm());

        LlmAgent agent = LlmAgent.FromProfile(profile);

        Assert.Same(profile, agent.Profile);
        Assert.Null(agent.SystemPrompt);
        Assert.Null(agent.Name);
        Assert.Empty(agent.Tools);
        Assert.Empty(agent.Skills);
        Assert.Throws<ArgumentNullException>(() => LlmAgent.FromProfile(null!));
    }

    [Fact]
    public void The_resolver_finds_agents_profiles_and_roles_and_a_null_name_is_the_default()
    {
        LlmProfile fast = Profile(new CapturingLlm()) with { Name = "fast" };
        LlmAgent writer = new() { Name = "writer", Profile = fast, SystemPrompt = "Write." };
#pragma warning disable AITASK001 // An environment built in code may still fill Roles.
        LlmEnvironment env = new()
        {
            Profiles = { ["fast"] = fast },
            Agents = { ["writer"] = writer },
            Roles = { ["legacy"] = new LlmRole { Provider = fast.Provider, Model = "old", SystemPrompt = "Legacy." } },
            DefaultRole = "fast"
        };
#pragma warning restore AITASK001
        ILlmAgentResolver resolver = env;

        Assert.Same(writer, resolver.GetAgent("WRITER"));
        Assert.Same(fast, resolver.GetProfile("writer"));
        Assert.Same(fast, resolver.GetAgent().Profile);
        Assert.Null(resolver.GetAgent(" ").SystemPrompt);
        Assert.Equal("Legacy.", resolver.GetAgent("legacy").SystemPrompt);
        Assert.Equal("old", resolver.GetProfile("legacy").Model);
        Assert.Equal(["writer", "fast", "legacy"], resolver.Names);
        Assert.False(resolver.TryGetAgent("missing", out _));
        InvalidOperationException e = Assert.Throws<InvalidOperationException>(() => resolver.GetProfile("missing"));
        Assert.Contains("missing", e.Message);
        Assert.Contains("fast", e.Message);
    }

#pragma warning disable AITASK001 // The facade is what is under test.
    [Fact]
    public void A_role_converts_to_an_agent_on_its_profile()
    {
        NamedTool tool = new("t");
        LlmProvider provider = new() { Service = new CapturingLlm() };
        LlmFallback fallback = new("backup", provider);
        LlmRole role = new()
        {
            Provider = provider,
            Model = "m",
            Inference = Settings(new JObject { ["Temperature"] = 0.4 }),
            Fallbacks = [fallback],
            SystemPrompt = "Be brief.",
            Tools = [tool]
        };

        LlmAgent agent = role;

        Assert.Same(provider, agent.Profile.Provider);
        Assert.Equal("m", agent.Profile.Model);
        Assert.Equal(0.4f, agent.Profile.Inference!.Temperature);
        Assert.Same(fallback, Assert.Single(agent.Profile.Fallbacks));
        Assert.Equal("Be brief.", agent.SystemPrompt);
        Assert.Same(tool, Assert.Single(agent.Tools));
        Assert.Equal("r", role.ToProfile("r").Name);
    }
#pragma warning restore AITASK001

    // ── doubles ──────────────────────────────────────────────────────────────

    private static LlmProfile Profile(ILlmService service, LlmInferenceSettings? inference = null) =>
        new() { Provider = new LlmProvider { Service = service }, Model = "m", Inference = inference };

    private static LlmInferenceSettings Settings(JObject options) => new() { Options = options };

    private static SkillDefinition Skill(string name) => new() { Name = name, Description = name + " skill" };

    private sealed class NamedTool(string name) : ITool
    {
        public string Name => name;

        public string Description => "test tool " + name;

        public bool IsReadOnly => true;

        public ToolDefinition GetDefinition() => new() { Name = Name, Description = Description, ParametersJsonSchema = "{}" };

        public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken)
            => Task.FromResult("ok");
    }

    private sealed class CapturingLlm : ILlmService
    {
        public string Name => "capturing";

        public ConcurrentQueue<LlmRequest> Requests { get; } = new();

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            return Task.FromResult(LlmResult.Success([new LlmResponse { Content = "done", FinishReason = FinishReason.Stop }]));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;

        public int GetMaxContextTokens(string? model = null) => 8192;
    }
}
