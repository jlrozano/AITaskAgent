using AITaskAgent.Agents.Events;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Commands;
using AITaskAgent.Configuration;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Skills;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// The invocation flags of agents (<c>user-invocable</c>, <c>disable-model-invocation</c>) in the agent file and in each
/// path that launches an agent (the principal's tools, <c>launch_agent</c>, <c>run_plan</c>, <c>/name task</c>), the
/// commands a host disables, and the skills no model may load, which agents do not get.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    private const string AgentFile = "---\nname: helper\ndescription: Helps.\n{0}---\n\nYou help.\n";

    // ---------------------------------------------------------------- the agent file

    [Fact]
    public void An_agent_file_without_flags_is_user_invocable_and_open_to_the_model_and_writes_no_flag()
    {
        AgentSpecification agent = AgentSpecification.ParseMarkdown(string.Format(AgentFile, ""));

        Assert.True(agent.UserInvocable);
        Assert.False(agent.DisableModelInvocation);
        Assert.DoesNotContain(AgentSpecification.UserInvocableField, agent.ToMarkdown());
        Assert.DoesNotContain(AgentSpecification.DisableModelInvocationField, agent.ToMarkdown());
    }

    [Fact]
    public void The_flags_round_trip_through_the_agent_file_and_the_json_of_the_saved_state()
    {
        AgentSpecification agent = AgentSpecification.ParseMarkdown(string.Format(AgentFile, "user-invocable: false\ndisable-model-invocation: TRUE\n"), AgentOrigin.Library);

        Assert.False(agent.UserInvocable);
        Assert.True(agent.DisableModelInvocation);
        Assert.Equal(agent, AgentSpecification.ParseMarkdown(agent.ToMarkdown(), AgentOrigin.Library));
        Assert.True(AgentSpecification.TryFromJson(agent.ToJson(), out AgentSpecification? read, out string? problem), problem);
        Assert.Equal(agent, read);
        Assert.Equal(AgentSpecification.FormatVersion, (int)agent.ToJson()["version"]!);
        Assert.NotEqual(agent, agent with { UserInvocable = true });
    }

    [Fact]
    public void A_saved_state_of_version_2_reads_with_the_default_flags_and_a_flag_of_another_type_is_refused()
    {
        JObject json = AgentSpecification.ParseMarkdown(string.Format(AgentFile, "")).ToJson();
        json["version"] = 2;
        json.Remove("userInvocable");
        json.Remove("disableModelInvocation");
        Assert.True(AgentSpecification.TryFromJson(json, out AgentSpecification? old, out _));
        Assert.True(old!.UserInvocable);
        Assert.False(old.DisableModelInvocation);

        json["userInvocable"] = "no";
        Assert.False(AgentSpecification.TryFromJson(json, out _, out string? problem));
        Assert.Contains("booleans", problem);
    }

    [Theory]
    [InlineData("user-invocable: maybe\n")]
    [InlineData("disable-model-invocation: [true]\n")]
    public void A_flag_that_is_not_true_or_false_is_a_format_error_of_the_agent_file(string extra) =>
        Assert.Throws<AgentFormatException>(() => AgentSpecification.ParseMarkdown(string.Format(AgentFile, extra)));

    [Fact]
    public async Task A_library_keeps_the_flags_in_the_agent_file()
    {
        string folder = TempFolder();
        try
        {
            FileAgentLibrary library = new(folder);
            AgentSpecification agent = AgentSpecification.ParseMarkdown(string.Format(AgentFile, "disable-model-invocation: true\n"), AgentOrigin.Library);
            Assert.True(await library.TryAddAsync(agent));

            string text = File.ReadAllText(Path.Combine(folder, "helper.md"));
            Assert.Contains("disable-model-invocation: true", text);
            Assert.True((await library.GetAsync("helper"))!.DisableModelInvocation);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    // ---------------------------------------------------------------- the principal (the model)

    [Fact]
    public void The_principal_gets_no_tool_for_an_agent_it_may_not_launch_and_the_catalog_passes_the_flags_of_the_files()
    {
        AgentCoordinatorStep coordinator = new("Coordinator", LlmStep("Principal", Immediate("x")),
        [
            new AgentCatalogEntry("alpha", "Does alpha.", LlmStep("AlphaStep", Immediate("a"))) { DisableModelInvocation = true },
            new AgentCatalogEntry("beta", "Does beta.", LlmStep("BetaStep", Immediate("b")))
        ]);

        List<string> tools = [.. coordinator.Principal.Tools.Select(t => t.Name)];
        Assert.DoesNotContain("agent_alpha", tools);
        Assert.Contains("agent_beta", tools);

        AgentCatalog catalog = new([
            AgentSpecification.ParseMarkdown("---\nname: boss\ndescription: Leads.\nmode: primary\n---\n\nLead.\n"),
            AgentSpecification.ParseMarkdown("---\nname: quiet\ndescription: Quiet.\nuser-invocable: false\ndisable-model-invocation: true\n---\n\nQuiet.\n"),
            AgentSpecification.ParseMarkdown("---\nname: open\ndescription: Open.\n---\n\nOpen.\n")
        ]);
        AgentResolution resolution = new() { DefaultProfile = new LlmProfile { Provider = new LlmProvider { Service = Immediate("x") }, Model = "m" } };
        AgentCoordinatorStep fromFiles = AgentCoordinatorStep.FromCatalog("Coordinator", catalog, "boss", resolution);

        AgentCatalogEntry quiet = fromFiles.Agents.Single(a => a.Name == "quiet");
        Assert.False(quiet.UserInvocable);
        Assert.True(quiet.DisableModelInvocation);
        Assert.DoesNotContain("agent_quiet", fromFiles.Principal.Tools.Select(t => t.Name));
        Assert.Equal(["open"], fromFiles.GetSlashEntries(Services()).Where(e => e.Kind == SlashEntryKind.Agent).Select(e => e.Name));
        Assert.Equal("catalog", fromFiles.GetSlashEntries(Services()).Single(e => e.Name == "open").Group);
    }

    [Fact]
    public async Task Launch_agent_refuses_an_agent_of_the_library_the_model_may_not_launch_and_list_agents_leaves_it_out()
    {
        await using var recorder = new Recorder();
        string folder = TempFolder();
        try
        {
            FileAgentLibrary library = new(folder);
            AgentSpecification locked = new("locked-one", "Locked.", "You are locked.", "fake", "small", [], [], AgentOrigin.Library, DateTimeOffset.UtcNow)
            {
                DisableModelInvocation = true
            };
            Assert.True(await library.TryAddAsync(locked));
            ConcurrentQueue<string> toolResults = new();
            var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [],
                onInput: _ => ScriptedLlmService.ToolCalls(
                    (AgentToolNames.LaunchAgent, """{"agent": "locked-one", "task": "t"}"""), (AgentToolNames.ListAgents, "{}")),
                onTool: (request, _) =>
                {
                    foreach (var m in request.Conversation.History.Messages.Where(m => m.Role == AITaskAgent.LLM.Constants.LlmConstants.MessageRoles.Tool))
                    {
                        toolResults.Enqueue(m.Content ?? "");
                    }

                    return ScriptedLlmService.Text("done");
                });
            var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm), [Alpha()],
                new AgentCoordinatorOptions { Creation = Creation(CreatorLlm(Spec("x")), Immediate("agent ran"), library) });

            var result = await Run(coordinator, new LlmPipelineContext(recorder.Channel, ServicesWith(recorder)), "go").WaitAsync(Limit);

            Assert.False(result.HasError, Error(result));
            Assert.Contains(toolResults, r => r.Contains("cannot be launched by you", StringComparison.Ordinal) && r.Contains("/locked-one", StringComparison.Ordinal));
            Assert.Contains(toolResults, r => r.Contains("\"catalog\"", StringComparison.Ordinal) && !r.Contains("locked-one", StringComparison.Ordinal));
            Assert.Empty(recorder.Of<AgentStartedEvent>());
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Run_plan_refuses_a_plan_that_names_an_agent_the_model_may_not_launch()
    {
        var principalLlm = Planner(PlanOf(Agent("alpha", "research"), Agent("beta", "write")), new ConcurrentQueue<string>());
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm),
        [
            new AgentCatalogEntry("alpha", "Does alpha.", LlmStep("AlphaStep", Immediate("a"))) { DisableModelInvocation = true },
            new AgentCatalogEntry("beta", "Does beta.", LlmStep("BetaStep", Immediate("b")))
        ], NoConfirmation);

        var result = await Run(coordinator, new LlmPipelineContext(null, Services()), "plan it").WaitAsync(Limit);

        string answer = Assert.IsType<string>(result.Value);
        Assert.Contains("Nothing was started", answer, StringComparison.Ordinal);
        Assert.Contains("'alpha' (the agent 'alpha' cannot be launched by you", answer, StringComparison.Ordinal);
        Assert.Contains("The agents are: beta", answer, StringComparison.Ordinal);
    }

    /// <summary>
    /// «Internal use»: a library agent hidden from the user (<c>user-invocable: false</c>) but open to the model
    /// (<c>disable-model-invocation: false</c>, written explicitly as the demo's library files do) is a valid plan step;
    /// one with both closed is refused, since nobody may launch it.
    /// </summary>
    [Fact]
    public async Task Run_plan_accepts_a_library_agent_hidden_from_the_user_but_open_to_the_model_and_refuses_one_closed_to_both()
    {
        const string File = "---\nname: \"{0}\"\ndescription: \"The {0} agent.\"\nmode: subagent\nprofile: \"default\"\ntools: []\nskills: []\n"
            + "user-invocable: false\ndisable-model-invocation: {1}\ncreated-at: \"2026-12-20T11:50:14.9890068+00:00\"\n---\n\nYou are {0}.\n";
        string folder = TempFolder();
        try
        {
            Directory.CreateDirectory(folder);
            System.IO.File.WriteAllText(Path.Combine(folder, "internal-one.md"), string.Format(File, "internal-one", "false"));
            System.IO.File.WriteAllText(Path.Combine(folder, "closed-one.md"), string.Format(File, "closed-one", "true"));
            FileAgentLibrary library = new(folder);
            AgentSpecification internalOne = (await library.GetAsync("internal-one"))!;
            Assert.Equal((false, false), (internalOne.UserInvocable, internalOne.DisableModelInvocation));

            await using var recorder = new Recorder();
            var agentLlm = Immediate("internal ran");
            var accepted = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Planner(PlanOf(Agent("internal-one", "write")), new ConcurrentQueue<string>())), [Alpha()],
                new AgentCoordinatorOptions { PlanConfirmation = PlanConfirmation.Never, Creation = Creation(CreatorLlm(Spec("x")), agentLlm, library) });

            var result = await Run(accepted, new LlmPipelineContext(recorder.Channel, ServicesWith(recorder)), "plan it").WaitAsync(Limit);

            Assert.False(result.HasError, Error(result));
            string answer = Assert.IsType<string>(result.Value);
            Assert.StartsWith("FINAL ", answer, StringComparison.Ordinal);
            Assert.Contains("internal ran", answer, StringComparison.Ordinal);
            Assert.Equal(1, agentLlm.Calls);
            await recorder.SettleAsync();
            Assert.Contains(recorder.Of<AgentStartedEvent>(), s => s.AgentName == "internal-one" && s.PlanId == "p-1");

            var closedLlm = Immediate("never");
            var refused = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Planner(PlanOf(Agent("closed-one", "write")), new ConcurrentQueue<string>())), [Alpha()],
                new AgentCoordinatorOptions { PlanConfirmation = PlanConfirmation.Never, Creation = Creation(CreatorLlm(Spec("x")), closedLlm, library) });

            string refusal = Assert.IsType<string>((await Run(refused, new LlmPipelineContext(null, Services()), "plan it").WaitAsync(Limit)).Value);

            Assert.Contains("Nothing was started", refusal, StringComparison.Ordinal);
            Assert.Contains("the agent 'closed-one' cannot be launched by you", refusal, StringComparison.Ordinal);
            Assert.Equal(0, closedLlm.Calls);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    // ---------------------------------------------------------------- the user (/name)

    [Fact]
    public async Task Slash_name_of_a_catalog_agent_the_user_may_not_launch_is_refused_with_its_code_and_nothing_runs()
    {
        await using var recorder = new Recorder();
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("principal ran")),
        [
            new AgentCatalogEntry("alpha", "Does alpha.", LlmStep("AlphaStep", Immediate("a"))) { UserInvocable = false },
            new AgentCatalogEntry("beta", "Does beta.", LlmStep("BetaStep", Immediate("b")))
        ]);

        var result = await Run(coordinator, new LlmPipelineContext(recorder.Channel, ServicesWith(recorder)), "/alpha do it").WaitAsync(Limit);

        var refused = await recorder.WaitFor<CommandCompletedEvent>();
        Assert.Equal((AgentCommandCodes.NotUserInvocable, CommandStatus.Failed), (refused.Code, refused.Status));
        Assert.Equal(("alpha", "agent"), (refused.Args["name"], refused.Args["kind"]));
        Assert.Equal(refused.Message, result.Value);
        Assert.Empty(recorder.Of<SlashInputUnknownEvent>());
        Assert.Empty(recorder.Of<AgentStartedEvent>());
        Assert.DoesNotContain("alpha", coordinator.GetSlashEntries(Services()).Select(e => e.Name));
        Assert.Contains("agent_alpha", coordinator.Principal.Tools.Select(t => t.Name));
    }

    [Fact]
    public async Task Slash_name_of_a_library_agent_the_user_may_not_launch_is_refused_and_it_is_not_in_the_slash_space()
    {
        await using var recorder = new Recorder();
        string folder = TempFolder();
        try
        {
            FileAgentLibrary library = new(folder);
            Assert.True(await library.TryAddAsync(new AgentSpecification("hidden-one", "Hidden.", "You hide.", "fake", "small", [], [], AgentOrigin.Library, DateTimeOffset.UtcNow)
            {
                UserInvocable = false
            }));
            Assert.True(await library.TryAddAsync(new AgentSpecification("shown-one", "Shown.", "You show.", "fake", "small", [], [], AgentOrigin.Library, DateTimeOffset.UtcNow)));
            var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("principal ran")), [Alpha()],
                new AgentCoordinatorOptions { Creation = Creation(CreatorLlm(Spec("x")), Immediate("agent ran"), library) });

            var result = await Run(coordinator, new LlmPipelineContext(recorder.Channel, ServicesWith(recorder)), "/hidden-one do it").WaitAsync(Limit);

            var refused = await recorder.WaitFor<CommandCompletedEvent>();
            Assert.Equal(AgentCommandCodes.NotUserInvocable, refused.Code);
            Assert.Equal("agent", refused.Args["kind"]);
            Assert.Empty(recorder.Of<AgentStartedEvent>());

            var help = await Run(coordinator, new LlmPipelineContext(recorder.Channel, ServicesWith(recorder)), "/help").WaitAsync(Limit);
            var entries = Assert.IsAssignableFrom<IReadOnlyList<SlashEntry>>((await recorder.WaitFor<CommandCompletedEvent>(c => c.Code == AgentCommandCodes.Help)).Data);
            Assert.Contains(entries, e => e.Name == "shown-one" && e.Group == "library");
            Assert.DoesNotContain(entries, e => e.Name == "hidden-one");
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Slash_name_of_a_hidden_library_agent_that_no_longer_fits_the_creation_options_is_still_refused_as_not_user_invocable()
    {
        await using var recorder = new Recorder();
        string folder = TempFolder();
        try
        {
            FileAgentLibrary library = new(folder);
            Assert.True(await library.TryAddAsync(new AgentSpecification("hidden-stale", "Hidden.", "You hide.", "gone", "model", [], [], AgentOrigin.Library, DateTimeOffset.UtcNow)
            {
                UserInvocable = false
            }));
            var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("principal ran")), [Alpha()],
                new AgentCoordinatorOptions { Creation = Creation(CreatorLlm(Spec("x")), Immediate("agent ran"), library) });

            var result = await Run(coordinator, new LlmPipelineContext(recorder.Channel, ServicesWith(recorder)), "/hidden-stale do it").WaitAsync(Limit);

            var refused = await recorder.WaitFor<CommandCompletedEvent>();
            Assert.Equal(AgentCommandCodes.NotUserInvocable, refused.Code);
            Assert.Equal("agent", refused.Args["kind"]);
            Assert.Empty(recorder.Of<AgentStartedEvent>());
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public async Task A_disabled_command_leaves_the_slash_space_and_help_and_its_name_is_refused()
    {
        await using var recorder = new Recorder();
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("principal ran")), [Alpha()],
            new AgentCoordinatorOptions { DisabledCommands = new HashSet<string> { AgentCommandNames.Cancel } });

        Assert.DoesNotContain(AgentCommandNames.Cancel, coordinator.GetSlashEntries(Services()).Select(e => e.Name));
        await Run(coordinator, new LlmPipelineContext(recorder.Channel, ServicesWith(recorder)), "/cancel p-1").WaitAsync(Limit);
        var refused = await recorder.WaitFor<CommandCompletedEvent>();
        Assert.Equal((AgentCommandCodes.NotUserInvocable, "command"), (refused.Code, refused.Args["kind"]));

        await Run(coordinator, new LlmPipelineContext(recorder.Channel, ServicesWith(recorder)), "/help").WaitAsync(Limit);
        var help = await recorder.WaitFor<CommandCompletedEvent>(c => c.Code == AgentCommandCodes.Help);
        Assert.DoesNotContain("/cancel", help.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_skill_the_user_may_not_call_is_refused_and_does_not_reach_the_principal()
    {
        await using var recorder = new Recorder();
        ConcurrentQueue<string> inputs = new();
        var principalLlm = PrincipalWith(inputs, [], onInput: _ => ScriptedLlmService.Text("principal ran"));
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm), [Alpha()]);
        IServiceProvider services = ServicesWith(recorder, s => s.AddSkill(
            new SkillDefinition { Name = "background", Description = "Only for models.", Instructions = "BG", UserInvocable = false, DisableModelInvocation = false }));

        var result = await Run(coordinator, new LlmPipelineContext(recorder.Channel, services), "/background now").WaitAsync(Limit);

        var refused = await recorder.WaitFor<CommandCompletedEvent>();
        Assert.Equal((AgentCommandCodes.NotUserInvocable, "skill"), (refused.Code, refused.Args["kind"]));
        Assert.Empty(inputs);
        Assert.Empty(recorder.Of<SkillActivatedEvent>());
        Assert.DoesNotContain("background", coordinator.GetSlashEntries(services).Select(e => e.Name));
    }

    // ---------------------------------------------------------------- skills of agents

    [Fact]
    public void An_agent_does_not_get_a_skill_no_model_may_load_and_gets_an_explicit_one_as_auto()
    {
        SkillDefinition locked = new() { Name = "locked", Description = "Never for models.", Instructions = "L", DisableModelInvocation = true };
        SkillDefinition unset = new() { Name = "unset", Description = "Explicit.", Instructions = "U", Invocation = SkillInvocation.Explicit };
        var step = new AITaskAgent.LLM.Steps.TemplateLlmStep<AITaskAgent.Core.StepResults.StepResult<string>, AITaskAgent.LLM.Results.LlmStringStepResult>("AlphaStep",
            LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = Immediate("a") }, Model = "m" }) with { Skills = [locked, unset] },
            promptTemplateString: "{{ input }}", systemTemplateString: "alpha");

        _ = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("x")), [new AgentCatalogEntry("alpha", "Does alpha.", step)],
            new AgentCoordinatorOptions { SharedSkills = [locked with { Name = "shared-locked" }] });

        SkillDefinition only = Assert.Single(step.EffectiveSkills);
        Assert.Equal("unset", only.Name);
        Assert.True(only.ListedToModel);
    }

    [Fact]
    public async Task The_creator_cannot_grant_a_skill_no_model_may_load()
    {
        await using var recorder = new Recorder();
        JObject spec = Spec("granted");
        spec["skills"] = new JArray("locked");
        AgentCreationOptions creation = Creation(CreatorLlm(spec), Immediate("x")) with
        {
            Skills = [Tone, new SkillDefinition { Name = "locked", Description = "Never for models.", Instructions = "L", DisableModelInvocation = true }]
        };
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("never")), [Alpha()],
            new AgentCoordinatorOptions { Creation = creation });

        var result = await Run(coordinator, new LlmPipelineContext(recorder.Channel, ServicesWith(recorder)), "/create-agent one with the locked skill").WaitAsync(Limit);

        Assert.StartsWith("REFUSED", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
        Assert.Contains("the skill 'locked' is not one of the skills allowed", (string)result.Value!, StringComparison.Ordinal);
    }
}
