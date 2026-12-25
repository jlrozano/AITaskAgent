using AITaskAgent.Configuration;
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
using AITaskAgent.LLM.Tools.Implementation;
using Microsoft.Extensions.DependencyInjection;

namespace AITaskAgent.Tests;

/// <summary>
/// The <c>/</c> space: the parser of <c>/name arguments</c>, the command registry, commands that run code or a step
/// (an LLM step included) on the caller's context, and the catalog that joins commands and skills under one name each.
/// </summary>
public sealed class CommandsTests
{
    [Theory]
    [InlineData("/help", "help", "")]
    [InlineData("  /deploy prod --force  ", "deploy", "prod --force")]
    [InlineData("/review-pr 42\nwith care", "review-pr", "42\nwith care")]
    [InlineData("/a1\tx", "a1", "x")]
    public void A_slash_input_is_a_name_and_free_arguments(string text, string name, string arguments)
    {
        Assert.True(SlashInput.TryParse(text, out var input));
        Assert.Equal(name, input.Name);
        Assert.Equal(arguments, input.Arguments);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hello /help")]
    [InlineData("/")]
    [InlineData("/ help")]
    [InlineData("/Help")]
    [InlineData("/usr/bin")]
    [InlineData("/a.b")]
    [InlineData("/-a")]
    [InlineData("/a-")]
    [InlineData("/a--b")]
    public void Anything_else_is_plain_text(string? text)
    {
        Assert.False(SlashInput.TryParse(text, out _));
        if (text != null)
        {
            Assert.Throws<FormatException>(() => SlashInput.Parse(text));
        }
    }

    [Fact]
    public void A_name_has_at_most_64_characters()
    {
        Assert.True(SlashInput.IsValidName(new string('a', 64)));
        Assert.False(SlashInput.IsValidName(new string('a', 65)));
        Assert.Equal("/x y", new SlashInput("x", "y").ToString());
    }

    private static CommandContext Call(string text, PipelineContext? pipeline = null) =>
        new() { Input = SlashInput.Parse(text), Pipeline = pipeline, Caller = "user" };

    [Fact]
    public async Task The_registry_runs_a_command_and_reports_unknown_names_and_failures_without_throwing()
    {
        var registry = new CommandRegistry(
        [
            new DelegateCommand("echo", "Repeats the arguments", c => CommandResult.Success($"{c.Caller}: {c.Arguments}"), "/echo <text>"),
            new DelegateCommand("boom", "Fails", _ => throw new InvalidOperationException("broken"))
        ]);

        var echoed = await registry.ExecuteAsync(Call("/echo hi there"));
        Assert.True(echoed.Succeeded);
        Assert.Equal("user: hi there", echoed.Message);

        var unknown = await registry.ExecuteAsync(Call("/nope"));
        Assert.Equal(CommandStatus.NotFound, unknown.Status);
        Assert.Contains("/nope", unknown.Message);

        var failed = await registry.ExecuteAsync(Call("/boom"));
        Assert.Equal(CommandStatus.Failed, failed.Status);
        Assert.IsType<InvalidOperationException>(failed.Exception);
        Assert.Contains("broken", failed.Message);

        var entries = registry.GetSlashEntries();
        Assert.Equal(["boom", "echo"], entries.Select(e => e.Name));
        Assert.All(entries, e => Assert.Equal(SlashEntryKind.Command, e.Kind));
        Assert.Equal("/echo <text>", entries[1].Usage);
    }

    [Fact]
    public void The_registry_refuses_invalid_names_and_empty_descriptions_and_replaces_by_name()
    {
        var registry = new CommandRegistry();

        Assert.Throws<ArgumentException>(() => registry.Register(new DelegateCommand("Bad_Name", "x", _ => CommandResult.Success())));
        Assert.Throws<ArgumentException>(() => registry.Register(new DelegateCommand("ok", " ", _ => CommandResult.Success())));

        registry.Register(new DelegateCommand("ok", "first", _ => CommandResult.Success()));
        registry.Register(new DelegateCommand("ok", "second", _ => CommandResult.Success()));
        Assert.Equal("second", Assert.Single(registry.GetAllCommands()).Description);

        Assert.True(registry.Remove("ok"));
        Assert.Null(registry.GetCommand("ok"));
    }

    [Fact]
    public async Task The_caller_cancellation_propagates()
    {
        var registry = new CommandRegistry([new DelegateCommand("wait", "Waits", async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return CommandResult.Success();
        })]);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.ExecuteAsync(Call("/wait"), cts.Token));
    }

    /// <summary>Returns its input in upper case, or fails when the input is "fail"; counts its runs.</summary>
    private sealed class UpperStep() : StepBase("Upper", typeof(IStepResult), typeof(StepResult<string>))
    {
        public int Runs;

        protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        {
            Runs++;
            var text = input.Value?.ToString() ?? "";
            return Task.FromResult<IStepResult>(text == "fail"
                ? ErrorStepResult.FromMessage(this, "asked to fail")
                : new StepResult<string>(this, text.ToUpperInvariant()));
        }
    }

    [Fact]
    public async Task A_step_command_runs_its_step_on_the_callers_context_every_time_it_is_called()
    {
        var step = new UpperStep();
        var command = new StepCommand("shout", "Shouts", step);
        var context = new PipelineContext { Runtime = new Pipeline() };

        var first = await command.ExecuteAsync(Call("/shout hello", context));
        var second = await command.ExecuteAsync(Call("/shout again", context));

        Assert.True(first.Succeeded, first.Message);
        Assert.Equal("HELLO", first.Message);
        Assert.Equal("AGAIN", second.Message);
        Assert.Equal("AGAIN", second.StepResult?.Value);
        Assert.Equal(2, step.Runs);
        Assert.Equal("", context.CurrentStepPath);

        var failed = await command.ExecuteAsync(Call("/shout fail", context));
        Assert.Equal(CommandStatus.Failed, failed.Status);
        Assert.Contains("asked to fail", failed.Message);
        Assert.NotNull(failed.StepResult);
    }

    [Fact]
    public async Task A_step_command_without_a_pipeline_context_fails_with_a_message()
    {
        var result = await new StepCommand("shout", "Shouts", new UpperStep()).ExecuteAsync(Call("/shout x"));

        Assert.Equal(CommandStatus.Failed, result.Status);
        Assert.Contains("pipeline context", result.Message);
    }

    [Fact]
    public async Task A_step_command_can_build_its_own_input()
    {
        var command = new StepCommand("shout", "Shouts", new UpperStep())
        {
            InputFactory = c => new StepResult<string>(new EmptyStep("Seed"), $"[{c.Arguments}]")
        };

        var result = await command.ExecuteAsync(Call("/shout x", new PipelineContext { Runtime = new Pipeline() }));

        Assert.Equal("[X]", result.Message);
    }

    /// <summary>Answers "summary of: {last user message}".</summary>
    private sealed class SummaryService : ILlmService
    {
        public string Name => "summary";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(LlmResult.Success([new LlmResponse
            {
                Content = "summary of: " + request.Conversation.History.Messages.Last(m => m.Role == "user").Content,
                FinishReason = FinishReason.Stop
            }]));

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    [Fact]
    public async Task A_step_command_can_run_an_llm_step()
    {
        LlmAgent role = LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = new SummaryService() }, Model = "m" });
        var step = new StatelessTemplateLlmStep<StepResult<string>, LlmStringStepResult>(
            "Summarize", role, promptTemplateString: "Summarize: {{Input}}", systemTemplateString: "You summarize");
        var command = new StepCommand("summarize", "Summarizes the arguments", step, "/summarize <text>");
        var context = new LlmPipelineContext(null, new ServiceCollection().BuildServiceProvider()) { Runtime = new Pipeline() };

        var result = await command.ExecuteAsync(Call("/summarize the report", context));

        Assert.True(result.Succeeded, result.Message);
        Assert.StartsWith("summary of: Summarize:", result.Message);
        Assert.Contains("the report", result.Message);
        Assert.IsType<LlmStringStepResult>(result.StepResult);
    }

    /// <summary>Asks the user for input with the native tool on its first call; answers "done" after.</summary>
    private sealed class AskingService : ILlmService
    {
        private int _calls;
        public string Name => "asking";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(LlmResult.Success([Interlocked.Increment(ref _calls) == 1
                ? new LlmResponse
                {
                    Content = "",
                    FinishReason = FinishReason.ToolCalls,
                    ToolCalls = [new ToolCall { Id = "c1", Name = UserInputRequest.Name, Arguments = """{"question": "Which env?"}""" }]
                }
                : new LlmResponse { Content = "done", FinishReason = FinishReason.Stop }]));

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    private static TemplateLlmStep<StepResult<string>, LlmStringStepResult> AskingStep(string name = "Ask") =>
        new(name, LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = new AskingService() }, Model = "m" }),
            promptTemplateString: "{{ input }}", systemTemplateString: "You ask")
        {
            Tools = [new RequestUserInputTool()]
        };

    [Fact]
    public async Task A_step_command_whose_step_waits_for_input_fails_and_leaves_no_suspension_behind()
    {
        var command = new StepCommand("ask", "Asks", AskingStep());
        var context = new LlmPipelineContext(null, new ServiceCollection().BuildServiceProvider()) { Runtime = new Pipeline() };

        var result = await command.ExecuteAsync(Call("/ask deploy it", context));

        Assert.Equal(CommandStatus.Failed, result.Status);
        Assert.Contains("wait for input", result.Message);
        Assert.NotNull(result.StepResult?.SuspendInfo);
        Assert.False(PipelineResume.IsSuspended(context));
        Assert.Null(PipelineResume.GetSuspendedStepPath(context));
        Assert.DoesNotContain(context.Metadata.Keys, k => k.Contains("command/"));
        Assert.Empty(context.StepResults);
        PipelineContextSerializer.Serialize(context);
    }

    [Fact]
    public async Task A_step_command_that_suspends_leaves_the_suspension_of_the_hosts_run_as_it_was()
    {
        var context = new LlmPipelineContext(null, new ServiceCollection().BuildServiceProvider()) { Runtime = new Pipeline() };
        var chat = AskingStep("Chat");
        var hostRun = await new Pipeline().ExecuteAsync("chat", [chat], new StepResult<string>(new EmptyStep(), "hi"), context);
        Assert.IsType<AwaitingInputResult>(hostRun);
        string? suspendedPath = PipelineResume.GetSuspendedStepPath(context);
        Assert.NotNull(suspendedPath);

        var result = await new StepCommand("ask", "Asks", AskingStep()).ExecuteAsync(Call("/ask x", context));

        Assert.Equal(CommandStatus.Failed, result.Status);
        Assert.True(PipelineResume.IsSuspended(context));
        Assert.Equal(suspendedPath, PipelineResume.GetSuspendedStepPath(context));

        var resumed = await new Pipeline().ExecuteAsync("chat", [chat], new StepResult<object>(new EmptyStep("Human"), "prod"), context);
        Assert.False(resumed.HasError, resumed.Error?.Message);
        Assert.Null(resumed.SuspendInfo);
    }

    [Fact]
    public async Task A_step_command_leaves_no_cached_result_on_the_context()
    {
        var command = new StepCommand("shout", "Shouts", new UpperStep());
        var context = new PipelineContext { Runtime = new Pipeline() };

        await command.ExecuteAsync(Call("/shout a", context));
        await command.ExecuteAsync(Call("/shout fail", context));

        Assert.Empty(context.StepResults);
        PipelineContextSerializer.Serialize(context);
    }

    [Fact]
    public async Task A_delegate_command_can_be_an_async_delegate_without_a_token()
    {
        var command = DelegateCommand.FromAsync("later", "Answers later", async c =>
        {
            await Task.Yield();
            return CommandResult.Success("later: " + c.Arguments);
        });

        Assert.Equal("later: x", (await command.ExecuteAsync(Call("/later x"))).Message);
    }

    [Fact]
    public void The_catalog_joins_commands_and_skills_and_a_command_wins_a_shared_name()
    {
        var commands = new CommandRegistry([
            new DelegateCommand("clear", "Clears the conversation", _ => CommandResult.Success()),
            new DelegateCommand("review", "Command review", _ => CommandResult.Success())
        ]);
        var skills = new SkillRegistry();
        skills.Register(new SkillDefinition { Name = "review", Description = "Skill review", Instructions = "Review it." });
        skills.Register(new SkillDefinition { Name = "explain", Description = "Explains code", Instructions = "Explain it.", Invocation = SkillInvocation.Auto });

        var catalog = new SlashCatalog(skills, commands);

        Assert.Equal(["clear", "explain", "review"], catalog.GetEntries().Select(e => e.Name));
        Assert.Equal(SlashEntryKind.Command, catalog.Find("review")!.Kind);
        Assert.Equal(SlashEntryKind.Skill, catalog.Find("explain")!.Kind);
        var shadowed = Assert.Single(catalog.GetShadowedEntries());
        Assert.Equal((SlashEntryKind.Skill, "review"), (shadowed.Kind, shadowed.Name));

        Assert.True(catalog.TryResolve("/explain Program.cs", out var input, out var entry));
        Assert.Equal(SlashEntryKind.Skill, entry.Kind);
        Assert.Equal("Program.cs", input!.Arguments);

        Assert.False(catalog.TryResolve("/missing x", out var unknown, out _));
        Assert.Equal("missing", unknown!.Name);
        Assert.False(catalog.TryResolve("just text", out var none, out _));
        Assert.Null(none);
    }

    /// <summary>A provider of fixed entries (the agents a coordinator publishes).</summary>
    private sealed class FixedEntries(params SlashEntry[] entries) : ISlashEntryProvider
    {
        public IReadOnlyList<SlashEntry> GetSlashEntries() => entries;
    }

    [Fact]
    public void An_agent_entry_loses_its_name_to_a_skill_and_to_a_command_whatever_the_order_of_the_providers()
    {
        var agents = new FixedEntries(
            new SlashEntry(SlashEntryKind.Agent, "review", "Agent review", "/review <task>"),
            new SlashEntry(SlashEntryKind.Agent, "explain", "Agent explain"),
            new SlashEntry(SlashEntryKind.Agent, "relato-editor", "Edits stories", "/relato-editor <task>"));
        var commands = new CommandRegistry([new DelegateCommand("review", "Command review", _ => CommandResult.Success())]);
        var skills = new SkillRegistry();
        skills.Register(new SkillDefinition { Name = "explain", Description = "Skill explain", Instructions = "Explain it." });

        var catalog = new SlashCatalog(agents, skills, commands);

        Assert.Equal(SlashEntryKind.Command, catalog.Find("review")!.Kind);
        Assert.Equal(SlashEntryKind.Skill, catalog.Find("explain")!.Kind);
        Assert.Equal(SlashEntryKind.Agent, catalog.Find("relato-editor")!.Kind);
        Assert.Equal([(SlashEntryKind.Agent, "explain"), (SlashEntryKind.Agent, "review")], catalog.GetShadowedEntries().Select(e => (e.Kind, e.Name)));
    }

    [Theory]
    [InlineData("relato-edtor", "relato-editor")]
    [InlineData("relato", "relato-editor")]
    [InlineData("/HELP", "help")]
    [InlineData("hlep", "help")]
    [InlineData("qqqqqqqqq", null)]
    [InlineData("", null)]
    public void Suggest_gives_the_entry_an_unknown_name_most_likely_meant(string name, string? expected)
    {
        var catalog = new SlashCatalog(
            new CommandRegistry([new DelegateCommand("help", "Lists", _ => CommandResult.Success())]),
            new FixedEntries(new SlashEntry(SlashEntryKind.Agent, "relato-editor", "Edits stories")));

        Assert.Equal(expected, catalog.Suggest(name)?.Name);
        Assert.Equal(expected, NameSuggestion.Closest(name, ["help", "relato-editor"]));
    }

    [Fact]
    public void Dependency_injection_registers_one_catalog_over_commands_and_skills()
    {
        var services = new ServiceCollection();
        services.AddCommand(new DelegateCommand("clear", "Clears", _ => CommandResult.Success()));
        services.AddCommands();
        services.AddSkill(new SkillDefinition { Name = "explain", Description = "Explains code", Instructions = "Explain it." });
        services.AddSkills();
        using var provider = services.BuildServiceProvider();

        Assert.Equal(2, provider.GetServices<ISlashEntryProvider>().Count());
        var catalog = provider.GetRequiredService<ISlashCatalog>();
        Assert.Equal([(SlashEntryKind.Command, "clear"), (SlashEntryKind.Skill, "explain")],
            catalog.GetEntries().Select(e => (e.Kind, e.Name)));

        // What is registered after the catalog is built shows up at once.
        provider.GetRequiredService<ICommandRegistry>().Register(new DelegateCommand("status", "Status", _ => CommandResult.Success()));
        Assert.NotNull(catalog.Find("status"));
    }
}
