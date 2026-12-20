using AITaskAgent.Agents.Events;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// What a run with a real model showed: tool names a provider qualified in a created agent, the principal that forgot
/// what it sent an agent, the notice of a result it had already read, and the traffic of two processes of one agent.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    [Fact]
    public async Task Define_agent_writes_the_tool_names_a_provider_qualified_as_the_plain_tools_it_knows()
    {
        await using var recorder = new Recorder();
        var spec = Spec("summarizer", "small", "mcp__aitask__echo");
        spec["systemPrompt"] = "Use mcp__aitask__echo, then ask with mcp__aitask__ask_user or `mcp__aitask__ask_coordinator`; "
            + "load with mcp__srv_x__load_skill. Leave mcp__aitask__unknown_tool alone.";
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_creator", "an agent that summarizes")],
            onInput: input => input.Contains("agent 'creator'", StringComparison.Ordinal) ? ScriptedLlmService.Text("done") : null);
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm),
            [new AgentCatalogEntry("alpha", "Does alpha.", LlmStep("AlphaStep", Immediate("a")))],
            new AgentCoordinatorOptions { Creation = Creation(CreatorLlm(spec), Immediate("x")) });
        var registry = new InMemoryConversationAgentRegistry();
        var context = new LlmPipelineContext(recorder.Channel, ServicesWith(recorder, s => s.AddSingleton<IConversationAgentRegistry>(registry)));
        AgentConversation.SetKey(context, "conv-1");

        var result = await Run(coordinator, context).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal(["echo"], (await recorder.WaitFor<AgentCreatedEvent>()).Tools);
        var agent = Assert.Single(registry.GetAgents("conv-1"));
        Assert.Equal(["echo"], agent.Tools);
        Assert.Equal(
            "Use echo, then ask with ask_user or `ask_coordinator`; load with load_skill. Leave mcp__aitask__unknown_tool alone.",
            agent.SystemPrompt);
    }

    [Fact]
    public async Task Read_agent_results_lists_the_messages_the_principal_sent_after_the_task()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var sent = NewSignal();
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_worker", "write the post")],
            onInput: content =>
                content.Contains("[User message", StringComparison.Ordinal) ? CallTool(AgentToolNames.SendMessage, ("processId", "p-1"), ("message", "make it shorter"))
                : content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.ToolCalls((AgentToolNames.ReadResults, """{"processIds":["p-1"]}"""))
                : null,
            onTool: (_, content) =>
            {
                if (content.Contains("Message queued", StringComparison.Ordinal))
                {
                    sent.TrySetResult();
                    return ScriptedLlmService.Text("sent");
                }

                return content.Contains("\"result\"", StringComparison.Ordinal) ? ScriptedLlmService.Text("READ " + content) : null;
            });
        var coordinator = Coordinator(principalLlm, null, ("worker", Gated("the post", entered, release)));
        var context = new LlmPipelineContext(null, Services());

        var run = Run(coordinator, context);
        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.True(session.PostUserMessage("shorter, please"));
        await sent.Task.WaitAsync(Limit);
        release.SetResult();
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        var read = JArray.Parse(Assert.IsType<string>(result.Value)["READ ".Length..]);
        var item = Assert.IsType<JObject>(Assert.Single(read));
        Assert.Equal("write the post", item.Value<string>("task"));
        Assert.Equal(["make it shorter"], item["messagesSent"]!.Values<string>());
    }

    [Fact]
    public async Task The_notice_of_a_completion_whose_result_the_principal_already_read_still_wakes_it_and_says_so()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        AgentSession? session = null;
        var principalLlm = new ScriptedLlmService(async (request, ct) =>
        {
            var last = request.Conversation.History.Messages[^1];
            var content = last.Content ?? "";
            if (last.Role == LlmConstants.MessageRoles.Tool)
            {
                return ScriptedLlmService.Text(content.Contains("\"status\":\"running\"", StringComparison.Ordinal) ? "launched" : "read it");
            }

            inputs.Enqueue(content);
            if (content.Contains("[User message", StringComparison.Ordinal))
            {
                // The worker finishes while this activation runs, which reads its result before the notice reaches it.
                release.TrySetResult();
                while (Process(session!, "p-1").State != AgentProcessState.Completed)
                {
                    await Task.Delay(10, ct);
                }

                return ScriptedLlmService.ToolCalls((AgentToolNames.ReadResults, """{"processIds":["p-1"]}"""));
            }

            return content.Contains("[Agent processes finished]", StringComparison.Ordinal)
                ? ScriptedLlmService.Text("FINAL")
                : Launches(("agent_worker", "work"));
        });
        var coordinator = Coordinator(principalLlm, null, ("worker", Gated("done", entered, release)));
        var context = new LlmPipelineContext(null, Services());

        var run = Run(coordinator, context);
        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out session));
        Assert.True(session.PostUserMessage("how is it going?"));
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("FINAL", result.Value);
        var notice = Assert.Single(inputs, i => i.Contains("[Agent processes finished]", StringComparison.Ordinal));
        Assert.Contains("You already read this result with read_agent_results", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_llm_and_tool_events_of_two_processes_of_one_agent_carry_the_step_path_of_their_own_process()
    {
        await using var recorder = new Recorder();
        var workerLlm = new ScriptedLlmService((request, _) => Task.FromResult(
            request.Conversation.History.Messages[^1].Role == LlmConstants.MessageRoles.Tool
                ? ScriptedLlmService.Text("worked")
                : ScriptedLlmService.ToolCalls(("echo", "{}"))));
        var workerStep = LlmStep("WorkerStep", workerLlm);
        workerStep.Tools = [new EchoTool("echo")];
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_worker", "one"), ("agent_worker", "two")],
            onInput: input => input.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null);
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm),
            [new AgentCatalogEntry("worker", "Does work.", workerStep)]);
        var context = new LlmPipelineContext(recorder.Channel, ServicesWith(recorder));

        var result = await Run(coordinator, context).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        DateTime deadline = DateTime.UtcNow + Limit;
        while (recorder.Of<ToolCompletedEvent>().Count(e => e.StepName == "WorkerStep") < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        // Each process's activation path, minus the activation: what its own events start with.
        var processes = recorder.Of<AgentStartedEvent>().ToDictionary(s => s.ProcessId, s => s.StepPath![..(s.StepPath!.LastIndexOf('/') + 1)]);
        Assert.Equal(["p-1", "p-2"], processes.Keys.Order());
        string Owner(string? path) => Assert.Single(processes, p => path != null && path.StartsWith(p.Value, StringComparison.Ordinal)).Key;

        Assert.Equal(["p-1", "p-2"], recorder.Of<ToolStartedEvent>().Where(e => e.StepName == "WorkerStep").Select(e => Owner(e.StepPath)).Order());
        Assert.Equal(["p-1", "p-2"], recorder.Of<ToolCompletedEvent>().Where(e => e.StepName == "WorkerStep").Select(e => Owner(e.StepPath)).Order());
        var answers = recorder.Of<LlmResponseEvent>().Where(e => e.StepName == "WorkerStep").ToList();
        Assert.NotEmpty(answers);
        Assert.All(answers, e => Owner(e.StepPath));
    }
}
