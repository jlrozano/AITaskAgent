using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Commands;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;

namespace AITaskAgent.Tests;

/// <summary>
/// The two invocation flags of skills and commands (<c>user-invocable</c>, <c>disable-model-invocation</c>, named as in
/// Claude Code): reading them, the alias of the first format with its warnings, the <c>/</c> catalog that leaves out what
/// the user may not call, and the steps and <c>load_skill</c> that keep a skill from the model.
/// </summary>
public sealed class InvocationFlagsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aitaskagent-flags-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string Md(string extra) => $"---\nname: x\ndescription: d\n{extra}---\n\nBody.\n";

    // ── Parsing ──────────────────────────────────────────────────────────────

    [Fact]
    public void Without_flags_a_skill_is_user_invocable_and_listed_to_the_model()
    {
        SkillDefinition skill = SkillDefinition.Parse(Md(""));

        Assert.True(skill.UserInvocable);
        Assert.False(skill.DisableModelInvocation);
        Assert.True(skill.ListedToModel);
        Assert.Equal(SkillInvocation.Auto, skill.Invocation);
        Assert.Empty(skill.Warnings);
    }

    [Fact]
    public void A_skill_built_in_code_without_flags_is_listed_to_the_model()
    {
        SkillDefinition skill = new() { Name = "x", Description = "d" };

        Assert.False(skill.DisableModelInvocation);
        Assert.True(skill.ListedToModel);
    }

    [Fact]
    public void The_first_format_explicit_combines_with_user_invocable()
    {
        SkillDefinition skill = SkillDefinition.Parse(Md("invocation: explicit\nuser-invocable: false\n"));

        Assert.False(skill.UserInvocable);
        Assert.Null(skill.DisableModelInvocation);
        Assert.False(skill.ListedToModel);
        Assert.DoesNotContain("is ignored", Assert.Single(skill.Warnings));
    }

    [Theory]
    [InlineData("user-invocable: false\n", false, false)]
    [InlineData("user-invocable: TRUE\ndisable-model-invocation: true\n", true, true)]
    [InlineData("disable-model-invocation: false\n", true, false)]
    [InlineData("user-invocable: \"false\"\ndisable-model-invocation: False\n", false, false)]
    public void The_claude_code_fields_are_read_as_booleans(string extra, bool user, bool? disable)
    {
        SkillDefinition skill = SkillDefinition.Parse(Md(extra));

        Assert.Equal(user, skill.UserInvocable);
        Assert.Equal(disable, skill.DisableModelInvocation);
        Assert.Empty(skill.Warnings);
        Assert.DoesNotContain(SkillDefinition.UserInvocableField, skill.Metadata.Keys);
        Assert.DoesNotContain(SkillDefinition.DisableModelInvocationField, skill.Metadata.Keys);
    }

    [Theory]
    [InlineData("user-invocable: yes\n")]
    [InlineData("disable-model-invocation: 1\n")]
    [InlineData("user-invocable: [true]\n")]
    public void A_flag_that_is_not_true_or_false_is_a_format_error(string extra) =>
        Assert.Throws<SkillFormatException>(() => SkillDefinition.Parse(Md(extra)));

    [Theory]
    [InlineData("auto", false, "disable-model-invocation: false")]
    [InlineData("explicit", null, "remove it")]
    public void The_first_format_is_an_alias_with_a_warning(string value, bool? disable, string advice)
    {
        SkillDefinition skill = SkillDefinition.Parse(Md($"invocation: {value}\n"));

        Assert.True(skill.UserInvocable);
        Assert.Equal(disable, skill.DisableModelInvocation);
        string warning = Assert.Single(skill.Warnings);
        Assert.Contains(advice, warning);
        Assert.DoesNotContain(SkillDefinition.InvocationField, skill.Metadata.Keys);
    }

    [Fact]
    public void With_the_new_fields_present_the_first_format_is_ignored_with_a_warning()
    {
        SkillDefinition skill = SkillDefinition.Parse(Md("invocation: auto\ndisable-model-invocation: true\nuser-invocable: false\n"));

        Assert.False(skill.UserInvocable);
        Assert.True(skill.DisableModelInvocation);
        Assert.Contains("is ignored", Assert.Single(skill.Warnings));
    }

    [Fact]
    public void The_compatibility_property_maps_to_the_model_flag()
    {
        SkillDefinition auto = new() { Name = "a", Description = "d", Invocation = SkillInvocation.Auto };
        SkillDefinition locked = new() { Name = "b", Description = "d", DisableModelInvocation = true };

        Assert.False(auto.DisableModelInvocation);
        Assert.True(auto.ListedToModel);
        Assert.Equal(SkillInvocation.Explicit, locked.Invocation);
        Assert.Null((locked with { Invocation = SkillInvocation.Explicit }).DisableModelInvocation);
    }

    [Fact]
    public void A_folder_source_reports_the_alias_warning_as_a_problem_and_keeps_the_skill()
    {
        string dir = Path.Combine(_root, "x");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), Md("invocation: auto\n"));

        DirectorySkillSource source = new(_root);
        SkillDefinition skill = Assert.Single(source.LoadSkills());

        Assert.False(skill.DisableModelInvocation);
        Assert.Contains(source.Problems, p => p.Contains("invocation: auto") && p.Contains("SKILL.md"));
    }

    // ── The / catalog ────────────────────────────────────────────────────────

    private sealed class FixedEntries(params SlashEntry[] entries) : ISlashEntryProvider
    {
        public IReadOnlyList<SlashEntry> GetSlashEntries() => entries;
    }

    [Fact]
    public void The_catalog_leaves_out_what_the_user_may_not_call_and_says_why_it_cannot_be_found()
    {
        SkillRegistry skills = new();
        skills.Register(new SkillDefinition { Name = "hidden-skill", Description = "Only for the model", UserInvocable = false, DisableModelInvocation = false });
        skills.Register(new SkillDefinition { Name = "relato", Description = "Writes a story", DisableModelInvocation = true });
        CommandRegistry commands = new([
            new DelegateCommand("help", "Lists", _ => CommandResult.Success()),
            new DelegateCommand("secret", "Internal", _ => CommandResult.Success()) { UserInvocable = false }
        ]);
        FixedEntries agents = new(new SlashEntry(SlashEntryKind.Agent, "ghost", "Hidden agent") { UserInvocable = false, Group = "library" });

        SlashCatalog catalog = new(commands, skills, agents);

        Assert.Equal(["help", "relato"], catalog.GetEntries().Select(e => e.Name));
        Assert.Null(catalog.Find("secret"));
        Assert.Equal(SlashEntryKind.Command, catalog.FindNotUserInvocable("secret")!.Kind);
        Assert.Equal(SlashEntryKind.Skill, catalog.FindNotUserInvocable("hidden-skill")!.Kind);
        Assert.Equal("library", catalog.FindNotUserInvocable("ghost")!.Group);
        Assert.Null(catalog.FindNotUserInvocable("help"));
        Assert.Null(catalog.FindNotUserInvocable("missing"));
        Assert.False(catalog.TryResolve("/ghost do it", out SlashInput? input, out _));
        Assert.Equal("ghost", input!.Name);
        Assert.NotEqual("secret", catalog.Suggest("secre")?.Name);
    }

    [Fact]
    public void A_hidden_winner_keeps_its_name_from_a_lower_entry_the_user_could_call()
    {
        CommandRegistry commands = new([new DelegateCommand("review", "Command", _ => CommandResult.Success()) { UserInvocable = false }]);
        SkillRegistry skills = new();
        skills.Register(new SkillDefinition { Name = "review", Description = "Skill" });

        SlashCatalog catalog = new(skills, commands);

        Assert.Null(catalog.Find("review"));
        Assert.Equal(SlashEntryKind.Command, catalog.FindNotUserInvocable("review")!.Kind);
    }

    [Fact]
    public void An_isl_catalog_of_a_host_knows_of_no_hidden_entry_by_default()
    {
        ISlashCatalog catalog = new MinimalCatalog();

        Assert.Null(catalog.FindNotUserInvocable("x"));
    }

    private sealed class MinimalCatalog : ISlashCatalog
    {
        public IReadOnlyList<SlashEntry> GetEntries() => [];

        public SlashEntry? Find(string name) => null;

        public bool TryResolve(string? text, out SlashInput? input, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SlashEntry? entry)
        {
            input = null;
            entry = null;
            return false;
        }
    }

    // ── The model ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Load_skill_refuses_a_skill_no_model_may_load_naming_the_user_command()
    {
        SkillDefinition open = new() { Name = "open", Description = "d", Instructions = "OPEN", DisableModelInvocation = false };
        SkillDefinition locked = new() { Name = "relato", Description = "d", Instructions = "LOCKED", DisableModelInvocation = true };
        LoadSkillTool tool = new([open], [locked]);
        PipelineContext context = new(null, new ServiceCollection().BuildServiceProvider());

        string refused = await tool.ExecuteAsync("""{"name":"relato"}""", context, "Agent", NullLogger.Instance);

        Assert.StartsWith("Error:", refused);
        Assert.Contains("disable-model-invocation", refused);
        Assert.Contains("/relato", refused);
        Assert.DoesNotContain("LOCKED", refused);
        Assert.Contains("OPEN", await tool.ExecuteAsync("""{"name":"open"}""", context, "Agent", NullLogger.Instance));
    }

    [Fact]
    public async Task A_step_lists_the_skills_without_flags_or_false_and_load_skill_refuses_the_locked_ones()
    {
        RecordingService service = new(_ => new LlmResponse
        {
            Content = "",
            FinishReason = FinishReason.ToolCalls,
            ToolCalls = [new ToolCall { Id = "c1", Name = LoadSkillTool.ToolName, Arguments = """{"name":"relato"}""" }]
        });
        SkillDefinition open = new() { Name = "open", Description = "Open skill", Instructions = "OPEN", DisableModelInvocation = false };
        SkillDefinition plain = new() { Name = "plain", Description = "Plain skill", Instructions = "PLAIN" };
        SkillDefinition explicitOnly = new() { Name = "explicit-only", Description = "Explicit skill", Instructions = "EXPLICIT", Invocation = SkillInvocation.Explicit };
        SkillDefinition locked = new() { Name = "relato", Description = "Locked skill", Instructions = "LOCKED", DisableModelInvocation = true };
        StatelessTemplateLlmStep<StepResult<string>, LlmStringStepResult> step = new("Agent",
            new LlmAgent { Profile = new LlmProfile { Provider = new LlmProvider { Service = service }, Model = "m" }, Skills = [open, plain, explicitOnly, locked] },
            promptTemplateString: "Do the task", systemTemplateString: "You help");

        IStepResult result = await new Pipeline().ExecuteAsync("run", [step], new StepResult<string>(new EmptyStep(), "go"),
            new LlmPipelineContext(null, new ServiceCollection().BuildServiceProvider()));

        Assert.False(result.HasError, result.Error?.Message);
        (string system, List<string> tools, _) = service.Requests.First();
        Assert.Contains("**open**", system);
        Assert.Contains("**plain**", system);
        Assert.DoesNotContain("explicit-only", system);
        Assert.DoesNotContain("relato", system);
        Assert.Equal([LoadSkillTool.ToolName], tools);
        Assert.Contains("cannot be loaded by a model", service.Requests.Last().LastMessage);
    }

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
            LlmResponse response = call < script.Length ? script[call](request) : new LlmResponse { Content = "done", FinishReason = FinishReason.Stop };
            return Task.FromResult(LlmResult.Success([response]));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;

        public int GetMaxContextTokens(string? model = null) => 8192;
    }
}
