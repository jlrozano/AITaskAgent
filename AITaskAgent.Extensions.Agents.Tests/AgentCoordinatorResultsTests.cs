using AITaskAgent.Agents.Events;
using AITaskAgent.Agents.Tools;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Steps;
using AITaskAgent.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// Shared tools and skills, <c>inputs</c>, <c>present_result</c>, the result store across the flows of a conversation,
/// its purge, and the prompt templates.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    /// <summary>
    /// A principal that plays <paramref name="turns"/> in order, one per LLM call, each given the last message; after
    /// the last one it answers "END". Every last message is recorded in <paramref name="seen"/>.
    /// </summary>
    private static ScriptedLlmService Turns(ConcurrentQueue<string> seen, params Func<string, LlmResult>[] turns)
    {
        int call = -1;
        return new((request, _) =>
        {
            string last = request.Conversation.History.Messages[^1].Content ?? "";
            seen.Enqueue(last);
            int n = Interlocked.Increment(ref call);
            return Task.FromResult(n < turns.Length ? turns[n](last) : ScriptedLlmService.Text("END"));
        });
    }

    private static LlmResult Call(string tool, JObject args) => ScriptedLlmService.ToolCalls((tool, args.ToString()));

    private static LlmResult Say(string text) => ScriptedLlmService.Text(text);

    private static LlmPipelineContext Conversation(IServiceProvider services, string key, IEventChannel? channel = null)
    {
        var context = new LlmPipelineContext(channel, services);
        AgentConversation.SetKey(context, key);
        return context;
    }

    /// <summary>A clock a test moves by hand.</summary>
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Shared tools and skills ------------------------------------------------------------------------------------

    [Fact]
    public void Shared_tools_and_skills_go_to_every_agent_once_never_to_the_principal_and_descriptions_name_each_agents_own()
    {
        var alpha = LlmStep("AlphaStep", Immediate("a"));
        alpha.Tools.Add(new EchoTool("shared_clock"));
        alpha.Tools.Add(new EchoTool("own_search"));
        alpha.Skills = [Tone];
        var beta = LlmStep("BetaStep", Immediate("b"));

        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("x")),
            [new AgentCatalogEntry("alpha", "Does alpha.", alpha), new AgentCatalogEntry("beta", "Does beta.", beta)],
            new AgentCoordinatorOptions
            {
                SharedTools = [new EchoTool("shared_clock"), new EchoTool("SHARED_CLOCK")],
                SharedSkills = [new SkillDefinition { Name = "house", Description = "House rules.", Instructions = "Be brief.", Invocation = SkillInvocation.Explicit }]
            });

        Assert.Equal(["shared_clock"], coordinator.SharedTools.Select(t => t.Name));
        Assert.Single(alpha.Tools, t => t.Name == "shared_clock");
        Assert.Single(beta.Tools, t => t.Name == "shared_clock");
        Assert.DoesNotContain(coordinator.Principal.Tools, t => t.Name == "shared_clock");
        Assert.All([alpha, beta], s => Assert.Contains(s.Skills!, k => k.Name == "house" && k.Invocation == SkillInvocation.Auto));
        Assert.DoesNotContain(coordinator.Principal.Skills ?? [], k => k.Name == "house");

        var launchAlpha = coordinator.Principal.Tools.OfType<LaunchAgentTool>().Single(t => t.Agent.Name == "alpha");
        Assert.Contains("Its tools: own_search; its skills: tone, besides those every agent has", launchAlpha.Description, StringComparison.Ordinal);
        var launchBeta = coordinator.Principal.Tools.OfType<LaunchAgentTool>().Single(t => t.Agent.Name == "beta");
        Assert.Contains("It has no tools or skills of its own, besides those every agent has", launchBeta.Description, StringComparison.Ordinal);
    }

    // inputs and present_result ----------------------------------------------------------------------------------

    [Fact]
    public async Task Inputs_hand_a_finished_result_verbatim_and_present_result_ends_the_turn_with_it_and_its_intro()
    {
        var seen = new ConcurrentQueue<string>();
        var principal = Turns(seen,
            _ => Launches(("agent_alpha", "draft the note")),
            _ => Say("launched"),
            _ => Call("agent_beta", new JObject { ["task"] = "turn it into a report", ["inputs"] = new JArray("p-1") }),
            _ => Say("launched"),
            _ => Call(AgentToolNames.PresentResult, new JObject { ["processId"] = "p-2", ["intro"] = "Here is the report." }));
        var beta = new ScriptedLlmService((request, _) =>
            Task.FromResult(Say("REPORT from: " + request.Conversation.History.Messages[^1].Content)));
        var coordinator = Coordinator(principal, null, ("alpha", Immediate("ALPHA-NOTE\nline 2")), ("beta", beta));

        var presented = new ConcurrentQueue<AgentResultPresentedEvent>();
        await using var channel = new EventChannel();
        using var subscription = channel.Subscribe((e, _) =>
        {
            if (e is AgentResultPresentedEvent p) presented.Enqueue(p);
            return Task.CompletedTask;
        });

        var result = await Run(coordinator, new LlmPipelineContext(channel, Services())).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        string task = beta.Conversations.Single()[0];
        Assert.StartsWith("user:turn it into a report\n\n[Inputs: the results of earlier agent processes", task.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("=== Input 1 of 1: process p-1, agent 'alpha'. Its task was: draft the note ===\nALPHA-NOTE\nline 2\n=== End of input 1 ===", task.ReplaceLineEndings("\n"), StringComparison.Ordinal);

        // The answer of the step is the agent's result, untouched, after the intro; nothing was asked of the model after it.
        string report = "REPORT from: " + task["user:".Length..];
        Assert.Equal("Here is the report.\n\n" + report, Assert.IsType<string>(result.Value));
        Assert.Equal(5, principal.Calls);
        var e = Assert.Single(presented);
        Assert.Equal(("p-2", "beta", "Here is the report.", false), (e.ProcessId, e.AgentName, e.Intro, e.FromEarlierFlow));
        Assert.Equal(report, e.Result);
    }

    [Fact]
    public async Task Inputs_that_do_not_exist_have_not_finished_or_pass_the_limit_launch_nothing_and_say_why()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var seen = new ConcurrentQueue<string>();
        var principal = Turns(seen,
            _ => Launches(("agent_alpha", "slow work")),
            _ => Call("agent_beta", new JObject { ["task"] = "use it", ["inputs"] = new JArray("p-1") }),
            _ => Call("agent_beta", new JObject { ["task"] = "use it", ["inputs"] = new JArray("p-9") }),
            _ => Call(AgentToolNames.PresentResult, new JObject { ["processId"] = "p-7" }),
            _ =>
            {
                release.TrySetResult();
                return Say("waiting");
            },
            _ => Call("agent_beta", new JObject { ["task"] = "use it", ["inputs"] = new JArray("p-1") }),
            _ => Say("done"));
        var beta = Immediate("never");
        var coordinator = Coordinator(principal, new AgentCoordinatorOptions { MaxInputCharacters = 5 },
            ("alpha", Gated("0123456789", entered, release)), ("beta", beta));

        var result = await Run(coordinator, new LlmPipelineContext(null, Services())).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        string[] calls = [.. seen];
        Assert.Contains("Error: input p-1 (agent 'alpha') has not finished", calls[2], StringComparison.Ordinal);
        Assert.Contains("Error: input 'p-9' is not a process of this conversation", calls[3], StringComparison.Ordinal);
        Assert.Contains("Error: unknown process id 'p-7'", calls[4], StringComparison.Ordinal);
        Assert.Contains("Error: the inputs add up to 10 characters and a launch may hand at most 5 (p-1: 10). Nothing was launched", calls[6], StringComparison.Ordinal);
        Assert.Equal(0, beta.Calls);
    }

    // Across the flows of a conversation ---------------------------------------------------------------------------

    [Fact]
    public async Task A_later_flow_sees_the_finished_processes_of_earlier_ones_read_only_with_new_ids_and_presents_one()
    {
        var services = Services();
        var store = services.GetRequiredService<IAgentResultStore>();
        var options = new AgentCoordinatorOptions { SharedTools = [new EchoTool("shared_clock")] };

        // Flow 1: one note.
        var first = Turns(new(), _ => Launches(("agent_alpha", "write the note")), _ => Say("launched"), _ => Say("flow 1 done"));
        var r1 = await Run(Coordinator(first, options, ("alpha", Immediate("THE NOTE")), ("beta", Immediate("unused"))), Conversation(services, "conv-1"))
            .WaitAsync(Limit);
        Assert.False(r1.HasError, Error(r1));

        // Flow 2: lists, reads p-1, cannot message or cancel it, builds on it and finally presents it as it was.
        var seen = new ConcurrentQueue<string>();
        var second = Turns(seen,
            _ => Call(AgentToolNames.ListAgents, new JObject()),
            _ => Call(AgentToolNames.ReadResults, new JObject { ["processIds"] = new JArray("p-1") }),
            _ => Call(AgentToolNames.SendMessage, new JObject { ["processId"] = "p-1", ["message"] = "more" }),
            _ => Call(AgentToolNames.Cancel, new JObject { ["processId"] = "p-1" }),
            _ => Call("agent_beta", new JObject { ["task"] = "redo it", ["inputs"] = new JArray("p-1") }),
            _ => Say("launched"),
            _ => Call(AgentToolNames.PresentResult, new JObject { ["processId"] = "p-1" }));
        var beta = Immediate("THE REPORT");
        var principal2 = new TemplateLlmStep<StepResult<string>, LLM.Results.LlmStringStepResult>("Principal",
            LLM.Configuration.LlmAgent.FromProfile(new LLM.Configuration.LlmProfile { Provider = new LLM.Configuration.LlmProvider { Service = second }, Model = "test-model" }),
            promptTemplateString: "{{ input }}", systemTemplateString: "Principal") { MaxToolIterations = 10 };
        var coordinator2 = new AgentCoordinatorStep("Coordinator", principal2,
            [new AgentCatalogEntry("alpha", "Does alpha.", LlmStep("alphaStep", Immediate("unused"))), new AgentCatalogEntry("beta", "Does beta.", LlmStep("betaStep", beta))],
            options);
        var r2 = await Run(coordinator2, Conversation(services, "conv-1"), "rehaz").WaitAsync(Limit);

        Assert.False(r2.HasError, Error(r2));
        string[] calls = [.. seen];
        var listed = JObject.Parse(calls[1]);
        Assert.Equal("p-1", (string?)listed["earlierProcesses"]![0]!["processId"]);
        Assert.Contains("shared_clock", listed["everyAgentHas"]!.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"flow\":\"earlier\"", calls[2].Replace(" ", ""), StringComparison.Ordinal);
        Assert.Contains("THE NOTE", calls[2], StringComparison.Ordinal);
        Assert.Contains("belongs to an earlier flow of this conversation and is read-only", calls[3], StringComparison.Ordinal);
        Assert.Contains("belongs to an earlier flow of this conversation and is read-only", calls[4], StringComparison.Ordinal);
        Assert.Contains("\"processId\":\"p-2\"", calls[5].Replace(" ", ""), StringComparison.Ordinal);
        Assert.Contains("process p-1, agent 'alpha', from an earlier flow of this conversation", beta.Conversations.Single()[0], StringComparison.Ordinal);
        Assert.Equal("THE NOTE", r2.Value);

        // Both flows' processes are in the store of the conversation, each under its own id.
        var records = await store.ListAsync("conv-1");
        Assert.Equal(["p-1", "p-2"], records.Select(r => r.ProcessId).Order());
        Assert.Equal(["p-1"], records.Where(r => r.ProcessId == "p-2").Single().Inputs);
        Assert.Equal(3, await store.NextProcessNumberAsync("conv-1"));
    }

    [Fact]
    public async Task Flows_without_a_conversation_key_number_their_processes_on_their_own_and_store_nothing()
    {
        var services = Services();
        for (int i = 0; i < 2; i++)
        {
            var seen = new ConcurrentQueue<string>();
            var principal = Turns(seen, _ => Launches(("agent_alpha", "x")), _ => Say("launched"), _ => Say("done"));
            var r = await Run(Coordinator(principal, null, ("alpha", Immediate("a"))), new LlmPipelineContext(null, services)).WaitAsync(Limit);
            Assert.False(r.HasError, Error(r));
            Assert.Contains("\"processId\":\"p-1\"", seen.ElementAt(1).Replace(" ", ""), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_flow_resumed_after_rest_keeps_numbering_its_processes_after_those_of_the_conversation()
    {
        await using var log = new PrincipalQuestionLog();
        var (services, storage) = ServicesWithStorage(log.Channel);
        using var _ = storage;
        var store = services.GetRequiredService<IAgentResultStore>();

        var seen = new ConcurrentQueue<string>();
        var principal = new ScriptedLlmService((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1];
            var content = last.Content ?? "";
            seen.Enqueue(content);
            if (last.Role == LlmConstants.MessageRoles.Tool)
            {
                return Task.FromResult(content.Contains("\"status\":\"running\"", StringComparison.Ordinal) ? Say("launched") : Say("FINAL " + content));
            }

            if (content.StartsWith("[User message]", StringComparison.Ordinal))
            {
                return Task.FromResult(Launches(("agent_worker", "second")));
            }

            if (content.Contains("process p-2", StringComparison.Ordinal) || content.Contains("Process p-2", StringComparison.Ordinal))
            {
                return Task.FromResult(Call(AgentToolNames.ReadResults, new JObject { ["processIds"] = new JArray("p-1", "p-2") }));
            }

            return Task.FromResult(content.Contains("[Agent processes finished]", StringComparison.Ordinal)
                ? Say("noted")
                : ScriptedLlmService.ToolCalls(("agent_worker", """{"task": "first"}"""), (AgentToolNames.AskUser, AskFormat)));
        });

        var coordinator = Coordinator(principal, new AgentCoordinatorOptions { IdleTimeout = Idle }, ("worker", Immediate("worker-result")));
        var context = Conversation(services, "conv-rest", log.Channel);
        var rest = await Run(coordinator, context).WaitAsync(Limit);
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, rest.SuspendInfo);
        Assert.Equal(["p-1"], (await store.ListAsync("conv-rest")).Select(r => r.ProcessId));

        var loaded = await Load(storage, context);
        Assert.True(AgentConversation.TryGetKey(loaded, out var key));
        Assert.Equal("conv-rest", key);
        var resumed = await Resume(coordinator, loaded, "Summary");

        Assert.False(resumed.HasError, Error(resumed));
        var final = Assert.IsType<string>(resumed.Value);
        Assert.Contains("\"processId\":\"p-1\"", final, StringComparison.Ordinal);
        Assert.Contains("\"processId\":\"p-2\"", final, StringComparison.Ordinal);
        Assert.Equal(["p-1", "p-2"], (await store.ListAsync("conv-rest")).Select(r => r.ProcessId).Order());
        Assert.Equal(3, await store.NextProcessNumberAsync("conv-rest"));
    }

    // The stores ------------------------------------------------------------------------------------------------

    private static AgentResultRecord Record(string processId, AgentProcessState state = AgentProcessState.Completed, string? result = "r") =>
        new("flow-1", processId, "alpha", "task", state, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch) { Result = result };

    [Fact]
    public async Task The_purge_removes_conversations_inactive_for_the_retention_and_keeps_the_rest()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero));
        var memory = new InMemoryAgentResultStore(clock);
        string folder = Path.Combine(Path.GetTempPath(), "agent-results-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            foreach (IAgentResultStore store in new IAgentResultStore[] { memory, new FileAgentResultStore(folder, null, clock) })
            {
                clock.Now = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
                await store.SaveAsync("old", Record("p-1"));
                await store.SaveAsync("busy", Record("p-1"));
                clock.Now = clock.Now.AddHours(20);
                await store.TouchAsync("busy");
                clock.Now = clock.Now.AddHours(5);

                var purge = new AgentResultPurgeService(store, Options.Create(new AgentResultStoreOptions { ResultRetention = TimeSpan.FromHours(24) }), null, clock);
                Assert.Equal(1, await purge.SweepAsync());
                Assert.Empty(await store.ListAsync("old"));
                Assert.Single(await store.ListAsync("busy"));
                Assert.Equal(1, await store.NextProcessNumberAsync("old"));
            }
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_save_of_the_file_store_during_a_read_of_the_same_record_waits_for_the_read_and_is_not_lost()
    {
        // The intermittent «the writer got only p-2 of [p-1, p-2]»: list_agents of the principal read the records of the
        // conversation while the end of p-1 was being saved; on Windows the move of the new file fails while a handle has
        // the old one open, the write gave up after its retries, and p-1 stayed "running" for the next flow. Here the read
        // holds p-1.json open for longer than those retries while the save runs.
        string folder = Path.Combine(Path.GetTempPath(), "agent-results-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new FileAgentResultStore(folder);
            await store.SaveAsync("conv", Record("p-1", AgentProcessState.Running, null));
            await store.SaveAsync("conv", Record("p-2"));

            Task? save = null;
            store.FileOpenedForRead = async file =>
            {
                if (save == null && Path.GetFileName(file) == "p-1.json")
                {
                    save = Task.Run(() => store.SaveAsync("conv", Record("p-1")));
                    await Task.WhenAny(save, Task.Delay(TimeSpan.FromSeconds(1.5)));
                }
            };

            IReadOnlyList<AgentResultRecord> listed = await store.ListAsync("conv");
            store.FileOpenedForRead = null;
            Assert.Equal(["p-1", "p-2"], listed.Select(r => r.ProcessId));
            Assert.NotNull(save);
            await save;

            // A second instance on the same folder (another registration, another component) shares the gate.
            var other = new FileAgentResultStore(folder + Path.DirectorySeparatorChar);
            Assert.Equal([AgentProcessState.Completed, AgentProcessState.Completed], (await other.ListAsync("conv")).Select(r => r.State));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task The_file_store_skips_a_corrupt_file_and_keeps_numbering_after_the_records_it_can_read()
    {
        string folder = Path.Combine(Path.GetTempPath(), "agent-results-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new FileAgentResultStore(folder);
            await store.SaveAsync("conv", Record("p-1"));
            await store.SaveAsync("conv", Record("p-4"));
            string conversationFolder = Directory.GetDirectories(folder).Single();
            await File.WriteAllTextAsync(Path.Combine(conversationFolder, "p-2.json"), "{ not json");
            File.Delete(Path.Combine(conversationFolder, "_conversation.json"));

            var reopened = new FileAgentResultStore(folder);
            Assert.Equal(["p-1", "p-4"], (await reopened.ListAsync("conv")).Select(r => r.ProcessId).Order());
            Assert.Null(await reopened.GetAsync("conv", "p-2"));
            Assert.Equal("r", (await reopened.GetAsync("conv", "p-4"))?.Result);
            Assert.Equal(5, await reopened.NextProcessNumberAsync("conv"));
            Assert.Equal(6, await reopened.NextProcessNumberAsync("conv"));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    // Prompt templates --------------------------------------------------------------------------------------------

    [Fact]
    public void The_built_in_templates_are_embedded_one_per_name()
    {
        string[] names = [.. typeof(AgentPromptNames).GetFields().Select(f => (string)f.GetValue(null)!)];
        Assert.Equal(names.Order(), AgentPromptProvider.Names.Order());
        Assert.StartsWith("You design new agents", AgentCreatorPrompt.Default, StringComparison.Ordinal);
        Assert.Equal("[Agent processes finished]\n{{ items }}", AgentPromptProvider.Embedded.GetTemplate(AgentPromptNames.WakeFinished));
        Assert.Null(AgentPromptProvider.Embedded.GetTemplate("nope"));
        Assert.Empty(AgentPromptProvider.Embedded.Overridden);
        Assert.Equal("- Process p-1 (agent 'alpha') finished with status 'completed'. Its task was: t",
            AgentPromptProvider.Embedded.Render(AgentPromptNames.WakeFinishedItem, new AgentPromptModels.FinishedProcess("p-1", "alpha", "completed", "t")));
    }

    [Fact]
    public async Task A_prompts_directory_replaces_the_templates_it_has_and_keeps_the_others()
    {
        string folder = Path.Combine(Path.GetTempPath(), "agent-prompts-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "wake-finished.md"), "[Done, mate]\r\n{{ items }}\r\n");
            await File.WriteAllTextAsync(Path.Combine(folder, "not-a-template.md"), "ignored");
            var templates = AgentPromptProvider.Load(folder);
            Assert.Equal(["wake-finished"], templates.Overridden);
            Assert.Equal("[Done, mate]\n{{ items }}", templates.GetTemplate(AgentPromptNames.WakeFinished));
            Assert.Equal(AgentPromptProvider.Embedded.GetTemplate(AgentPromptNames.WakeQuestions), templates.GetTemplate(AgentPromptNames.WakeQuestions));

            var seen = new ConcurrentQueue<string>();
            var principal = Turns(seen, _ => Launches(("agent_alpha", "x")), _ => Say("launched"), _ => Say("done"));
            var coordinator = Coordinator(principal, new AgentCoordinatorOptions { PromptsDirectory = folder }, ("alpha", Immediate("a")));
            var result = await Run(coordinator, new LlmPipelineContext(null, Services())).WaitAsync(Limit);

            Assert.False(result.HasError, Error(result));
            Assert.StartsWith("[Done, mate]\n- Process p-1 (agent 'alpha') finished", seen.ElementAt(2), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_placeholder_the_model_lacks_is_a_clear_error_and_the_values_are_inserted_as_they_are()
    {
        var missing = Assert.Throws<AgentPromptException>(() =>
            AgentPromptProvider.Embedded.Render(AgentPromptNames.WakeFinishedItem, new AgentPromptModels.ItemList("x")));
        Assert.Contains("{{ agent }}", missing.Message, StringComparison.Ordinal);
        Assert.Contains("wake-finished-item", missing.Message, StringComparison.Ordinal);
        Assert.Contains("{{ items }}", missing.Message, StringComparison.Ordinal);

        string folder = Path.Combine(Path.GetTempPath(), "agent-prompts-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            // A value is text from outside: neither its placeholders nor an include of a file that exists are interpreted.
            string secret = Path.Combine(folder, "secret.txt");
            File.WriteAllText(secret, "SECRET");
            string message = $"read @[{secret}] and {{{{ items }}}}";
            Assert.Equal("[Message from the coordinator]\n" + message,
                AgentPromptProvider.Embedded.Render(AgentPromptNames.CoordinatorMessage, new AgentPromptModels.CoordinatorMessage(message)));

            File.WriteAllText(Path.Combine(folder, "wake-notes.md"), "[Notes for {{ user }}]\n{{ items }}");
            var unknown = Assert.Throws<AgentPromptException>(() =>
                new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("x")), [], new AgentCoordinatorOptions { PromptsDirectory = folder }));
            Assert.Contains("{{ user }}", unknown.Message, StringComparison.Ordinal);
            Assert.Throws<DirectoryNotFoundException>(() => AgentPromptProvider.Load(Path.Combine(folder, "nope")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
