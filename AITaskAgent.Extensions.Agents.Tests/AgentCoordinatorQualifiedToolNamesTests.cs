using AITaskAgent.LLM.Conversation.Context;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// The tool names a provider qualified (<c>mcp__server__tool</c>) in what the principal sends an agent - its task, its
/// messages and its answers - reach the agent as the plain tools it has; an unknown qualified name is left alone.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    [Fact]
    public async Task The_task_and_the_answer_the_principal_sends_an_agent_name_its_tools_without_the_provider_prefix()
    {
        LlmPipelineContext? context = null;
        AgentSession? session = null;
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(),
            [("agent_asker", "Use mcp__aitask__echo; ask with mcp__aitask__ask_coordinator. Keep mcp__aitask__nope.")],
            onInput: content =>
            {
                if (content.Contains("[Questions from agents]", StringComparison.Ordinal))
                {
                    AgentSession.TryGet(context!, out session);
                    return CallTool(AgentToolNames.AnswerQuestion,
                        ("processId", ProcessId().Match(content).Groups[1].Value),
                        ("questionId", QuestionId().Match(content).Groups[1].Value),
                        ("answer", "call mcp__aitask__echo first"));
                }

                return content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null;
            });
        var askerLlm = new ScriptedLlmService((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1].Content ?? "";
            return Task.FromResult(last.StartsWith("Use ", StringComparison.Ordinal)
                ? ScriptedLlmService.ToolCalls((AgentToolNames.AskCoordinator, """{"question": "Which tool?"}"""))
                : ScriptedLlmService.Text("done"));
        });
        var askerStep = LlmStep("AskerStep", askerLlm);
        askerStep.Tools = [new EchoTool("echo")];
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm),
            [new AgentCatalogEntry("asker", "Does asking.", askerStep)]);

        context = new LlmPipelineContext(null, Services());
        var result = await Run(coordinator, context).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("user:Use echo; ask with ask_coordinator. Keep mcp__aitask__nope.", askerLlm.Conversations.First()[^1]);
        Assert.Equal("user:call echo first", askerLlm.Conversations.Last()[^1]);
        Assert.NotNull(session);
        Assert.Equal("Use echo; ask with ask_coordinator. Keep mcp__aitask__nope.", Process(session, "p-1").Task);
    }

    [Fact]
    public async Task A_message_the_principal_sends_an_agent_names_its_tools_without_the_provider_prefix()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var sent = NewSignal();
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_worker", "write the post")],
            onInput: content =>
                content.Contains("[User message", StringComparison.Ordinal)
                    ? CallTool(AgentToolNames.SendMessage, ("processId", "p-1"), ("message", "ask with mcp__aitask__ask_user if unsure"))
                    : content.Contains("[Agent processes finished]", StringComparison.Ordinal)
                        ? ScriptedLlmService.ToolCalls((AgentToolNames.ReadResults, """{"processIds":["p-1"]}"""))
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
        Assert.True(session.PostUserMessage("ask me if unsure"));
        await sent.Task.WaitAsync(Limit);
        release.SetResult();
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        var read = JArray.Parse(Assert.IsType<string>(result.Value)["READ ".Length..]);
        var item = Assert.IsType<JObject>(Assert.Single(read));
        Assert.Equal(["ask with ask_user if unsure"], item["messagesSent"]!.Values<string>());
    }
}
