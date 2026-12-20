using AITaskAgent.Agents.Events;
using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Commands;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Skills;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// The agents in the <c>/</c> space: <c>/name task</c> launches an agent of the catalog, of the conversation or of the
/// library; a command or a skill of the same name wins; an unknown name comes with the nearest one; a creation of several
/// agents answers with all of them.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    /// <summary>A creator that lists the models, then defines each of <paramref name="definitions"/> in turn, and answers with what it created.</summary>
    private static ScriptedLlmService TeamCreatorLlm(params JObject[] definitions) => new((request, _) =>
    {
        var messages = request.Conversation.History.Messages;
        var last = messages[^1];
        if (last.Role != LlmConstants.MessageRoles.Tool)
        {
            return Task.FromResult(ScriptedLlmService.ToolCalls((AgentToolNames.ListModels, "{}")));
        }

        int defined = messages.Count(m => m.Role == LlmConstants.MessageRoles.Tool && (m.Content ?? "").Contains("\"created\"", StringComparison.Ordinal));
        return Task.FromResult(defined < definitions.Length
            ? ScriptedLlmService.ToolCalls((AgentToolNames.DefineAgent, definitions[defined].ToString()))
            : ScriptedLlmService.Text($"CREATED {defined}"));
    });

    [Fact]
    public async Task A_creation_of_several_agents_answers_the_user_with_all_of_them_in_order()
    {
        await using var recorder = new Recorder();
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("never")), [Alpha()],
            new AgentCoordinatorOptions { Creation = Creation(TeamCreatorLlm(Spec("writer-one"), Spec("editor-two")), Immediate("x")) });
        var context = new LlmPipelineContext(recorder.Channel, ServicesWith(recorder));

        var result = await Run(coordinator, context, "/create-agent a writer and an editor").WaitAsync(Limit);

        Assert.Equal("CREATED 2", result.Value);
        var completed = await recorder.WaitFor<CommandCompletedEvent>(c => c.Command == AgentCommandNames.CreateAgent);
        Assert.Equal(AgentCommandCodes.CreatorCreated, completed.Code);
        Assert.Equal(("writer-one", "writer-one, editor-two", "2", "p-1"),
            (completed.Args["name"], completed.Args["names"], completed.Args["count"], completed.Args["processId"]));
        Assert.Equal(["writer-one", "editor-two"], Assert.IsAssignableFrom<IReadOnlyList<CreatedAgentInfo>>(completed.Data).Select(a => a.Name));
        Assert.Equal(2, recorder.Of<AgentCreatedEvent>().Count());
    }

    [Fact]
    public async Task Slash_name_of_an_agent_of_the_catalog_launches_it_with_the_task_and_its_end_wakes_the_principal_with_a_note()
    {
        await using var recorder = new Recorder();
        var inputs = new ConcurrentQueue<string>();
        var agentLlm = AgentLlm(new ConcurrentQueue<LlmRequest>());
        var principalLlm = PrincipalWith(inputs, [],
            onInput: input => ScriptedLlmService.Text(input.Contains("[Agent processes finished]", StringComparison.Ordinal) ? "presented" : "unexpected"));
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm),
            [new AgentCatalogEntry("alpha", "Does alpha.", LlmStep("AlphaStep", agentLlm))]);
        var context = new LlmPipelineContext(recorder.Channel, ServicesWith(recorder));

        var result = await Run(coordinator, context, "/alpha write a story about flying cows").WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("presented", result.Value);
        Assert.Equal("user:write a story about flying cows", agentLlm.Conversations.Single()[^1]);
        var started = await recorder.WaitFor<CommandStartedEvent>();
        Assert.Equal(("alpha", "write a story about flying cows"), (started.Command, started.Arguments));
        var launched = await recorder.WaitFor<CommandCompletedEvent>();
        Assert.Equal((AgentCommandCodes.AgentLaunched, CommandStatus.Succeeded, "p-1"), (launched.Code, launched.Status, launched.ProcessId));
        Assert.Equal(("alpha", "p-1", "running"), (launched.Args["name"], launched.Args["processId"], launched.Args["status"]));
        var agentStarted = await recorder.WaitFor<AgentStartedEvent>();
        Assert.Equal(("alpha", "write a story about flying cows"), (agentStarted.AgentName, agentStarted.Task));

        // The principal ran once, woken by the end of the process, with the note that the user launched it.
        var wake = Assert.Single(inputs);
        Assert.Contains("[Agent processes finished]", wake, StringComparison.Ordinal);
        Assert.Contains("The user launched the agent 'alpha' directly with /alpha as process p-1", wake, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Slash_name_of_a_created_agent_launches_it_whether_it_lives_in_the_conversation_or_in_the_library(bool withLibrary)
    {
        await using var recorder = new Recorder();
        string folder = TempFolder();
        try
        {
            var agentLlm = AgentLlm(new ConcurrentQueue<LlmRequest>());
            var library = withLibrary ? new FileAgentLibrary(folder) : null;
            var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("integrated")), [Alpha()],
                new AgentCoordinatorOptions { Creation = Creation(CreatorLlm(Spec("relato-editor-final")), agentLlm, library) });
            var services = ServicesWith(recorder);

            async Task<IStepResult> Send(string text)
            {
                var context = new LlmPipelineContext(recorder.Channel, services);
                AgentConversation.SetKey(context, "conv-slash");
                return await Run(coordinator, context, text).WaitAsync(Limit);
            }

            Assert.Equal("CREATED relato-editor-final", (await Send("/create-agent an editor of stories")).Value);
            var created = await recorder.WaitFor<AgentCreatedEvent>();
            Assert.Equal(withLibrary ? AgentOrigin.Library : AgentOrigin.Conversation, created.Origin);

            Assert.Equal("integrated", (await Send("/relato-editor-final Crea un cuento de vacas voladoras")).Value);
            Assert.Empty(recorder.Of<SlashInputUnknownEvent>());
            var launched = await recorder.WaitFor<CommandCompletedEvent>(c => c.Code == AgentCommandCodes.AgentLaunched);
            Assert.Equal("relato-editor-final", launched.Args["name"]);
            Assert.Equal("user:Crea un cuento de vacas voladoras", agentLlm.Conversations.Single()[^1]);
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
    public async Task Slash_name_of_an_agent_without_a_task_is_a_usage_error_and_launches_nothing()
    {
        await using var recorder = new Recorder();
        var principalLlm = Immediate("never");
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm), [Alpha()]);
        var context = new LlmPipelineContext(recorder.Channel, ServicesWith(recorder));

        var result = await Run(coordinator, context, "/alpha").WaitAsync(Limit);

        Assert.Equal("Say what the agent 'alpha' should do: /alpha <task>.", result.Value);
        var usage = await recorder.WaitFor<CommandCompletedEvent>();
        Assert.Equal((AgentCommandCodes.Usage, CommandStatus.Failed, "/alpha <task>", "alpha"), (usage.Code, usage.Status, usage.Args["usage"], usage.Args["name"]));
        Assert.Null(usage.ProcessId);
        Assert.Empty(recorder.Of<AgentStartedEvent>());
        Assert.Equal(0, principalLlm.Calls);
    }

    [Fact]
    public async Task A_command_wins_over_a_skill_and_a_skill_over_an_agent_of_the_same_name()
    {
        await using var recorder = new Recorder();
        var requests = new ConcurrentQueue<LlmRequest>();
        var principalLlm = new ScriptedLlmService((request, _) =>
        {
            requests.Enqueue(request);
            return Task.FromResult(ScriptedLlmService.Text("principal"));
        });
        var alphaSkill = new SkillDefinition { Name = "alpha", Description = "A skill named as the agent.", Instructions = "Be alpha." };
        var beta = new AgentCatalogEntry("beta", "Does beta.", LlmStep("BetaStep", Immediate("b")));
        var betaCommand = new DelegateCommand("beta", "A command named as the agent.", _ => CommandResult.Success("command beta"));
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm), [Alpha(), beta]);
        var services = ServicesWith(recorder, s => s.AddSkill(alphaSkill).AddCommand(betaCommand));

        var entries = coordinator.GetSlashEntries(services);
        Assert.Equal(SlashEntryKind.Skill, Assert.Single(entries, e => e.Name == "alpha").Kind);
        Assert.Equal(SlashEntryKind.Command, Assert.Single(entries, e => e.Name == "beta").Kind);

        var skill = await Run(coordinator, new LlmPipelineContext(recorder.Channel, services), "/alpha hello").WaitAsync(Limit);
        Assert.Equal("principal", skill.Value);
        Assert.Equal(["alpha"], (await recorder.WaitFor<SkillActivatedEvent>()).Skills);

        var command = await Run(coordinator, new LlmPipelineContext(recorder.Channel, services), "/beta hello").WaitAsync(Limit);
        Assert.Equal("command beta", command.Value);
        Assert.Empty(recorder.Of<AgentStartedEvent>());
        Assert.Single(requests);
    }

    [Fact]
    public async Task An_unknown_slash_name_close_to_an_agent_suggests_it_and_a_far_one_suggests_nothing()
    {
        await using var recorder = new Recorder();
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("never")),
            [new AgentCatalogEntry("relato-editor", "Edits stories.", LlmStep("EditorStep", Immediate("e")))]);
        var services = ServicesWith(recorder);

        var near = await Run(coordinator, new LlmPipelineContext(recorder.Channel, services), "/relato-edtor fix it").WaitAsync(Limit);

        var unknown = await recorder.WaitFor<SlashInputUnknownEvent>();
        Assert.Equal(("relato-edtor", "relato-editor"), (unknown.Args["name"], unknown.Args["suggestion"]));
        Assert.StartsWith("/relato-edtor is not a command, a skill or an agent. Did you mean /relato-editor?", Assert.IsType<string>(near.Value), StringComparison.Ordinal);
        Assert.Contains(unknown.Entries, e => e.Name == "relato-editor" && e.Kind == SlashEntryKind.Agent);
        Assert.Empty(recorder.Of<CommandStartedEvent>());

        await Run(coordinator, new LlmPipelineContext(recorder.Channel, services), "/qqqqqqqqq").WaitAsync(Limit);
        var far = await recorder.WaitFor<SlashInputUnknownEvent>(u => u.Name == "qqqqqqqqq");
        Assert.False(far.Args.ContainsKey("suggestion"));
        Assert.DoesNotContain("Did you mean", far.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_slash_space_and_help_list_the_agents_of_the_catalog_but_the_creator_and_the_created_ones_of_the_flow()
    {
        await using var recorder = new Recorder();
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("never")), [Alpha()],
            new AgentCoordinatorOptions { Creation = Creation(CreatorLlm(Spec("summarizer")), Immediate("x")) });
        var services = ServicesWith(recorder);

        var entries = coordinator.GetSlashEntries(services);
        var alpha = Assert.Single(entries, e => e.Kind == SlashEntryKind.Agent);
        Assert.Equal(("alpha", "Does alpha.", "/alpha <task>"), (alpha.Name, alpha.Description, alpha.Usage));
        Assert.DoesNotContain(entries, e => e.Name == AgentCreationOptions.DefaultCreatorName);

        var context = new LlmPipelineContext(recorder.Channel, services);
        AgentConversation.SetKey(context, "conv-menu");
        await Run(coordinator, context, "/create-agent a summarizer").WaitAsync(Limit);

        var second = new LlmPipelineContext(recorder.Channel, services);
        AgentConversation.SetKey(second, "conv-menu");
        var help = await Run(coordinator, second, "/help").WaitAsync(Limit);
        var helped = await recorder.WaitFor<CommandCompletedEvent>(c => c.Command == AgentCommandNames.Help);
        Assert.Equal(["alpha", "summarizer"], Assert.IsAssignableFrom<IReadOnlyList<SlashEntry>>(helped.Data).Where(e => e.Kind == SlashEntryKind.Agent).Select(e => e.Name));
        Assert.Contains("- /summarizer <task> — The summarizer agent. (agent: /summarizer <task> launches it with that task)", Assert.IsType<string>(help.Value), StringComparison.Ordinal);
    }
}
