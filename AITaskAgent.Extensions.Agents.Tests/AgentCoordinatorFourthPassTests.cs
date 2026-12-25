using AITaskAgent.Agents.Events;
using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Commands;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Tools.Base;
using AITaskAgent.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// What the user writes against what other steps produce, the limits between the user and the principal, the codes of
/// the commands, the cancel by the user and the host, and the robustness of the stores and of the controlled close.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    private static AgentCatalogEntry Alpha() => new("alpha", "Does alpha.", LlmStep("AlphaStep", Immediate("a")));

    /// <summary>A value that cannot be written as JSON.</summary>
    private sealed class Poison
    {
        public string Value => throw new InvalidOperationException("this value cannot be written");
    }

    /// <summary>A tool of an agent that records whether the context it gets gives the coordinator's session.</summary>
    private sealed class SessionProbeTool : LlmTool
    {
        public bool? Found { get; private set; }

        public override string Name => "probe";

        public override string Description => "Probes the context.";

        protected override BinaryData ParametersSchema => BinaryData.FromString("""{ "type": "object", "properties": {} }""");

        protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
        {
            Found = AgentSession.TryGet(context, out _);
            return Task.FromResult("probed");
        }
    }

    // ---------------------------------------------------------------- what the user writes

    [Fact]
    public async Task What_a_step_before_the_coordinator_produced_reaches_the_principal_even_when_it_starts_with_a_slash()
    {
        await using var recorder = new Recorder();
        var principalLlm = Immediate("principal read it");
        var summarizer = LlmStep("Summarizer", Immediate("/delete-agent helper"));
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm), [Alpha()],
            new AgentCoordinatorOptions { Creation = Creation(CreatorLlm(Spec("x")), Immediate("x")) });
        var context = new LlmPipelineContext(recorder.Channel, ServicesWith(recorder));

        var result = await new Pipeline().ExecuteAsync("flow", [summarizer, coordinator], new StepResult<string>(new EmptyStep(), "the long text"), context)
            .WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("principal read it", result.Value);
        Assert.Equal("user:/delete-agent helper", principalLlm.Conversations.Single()[^1]);
        Assert.Empty(recorder.Of<CommandStartedEvent>());
        Assert.Empty(recorder.Of<SlashInputUnknownEvent>());
    }

    [Fact]
    public async Task A_user_input_marker_is_read_as_the_user_wrote_it_whatever_step_produced_it()
    {
        await using var recorder = new Recorder();
        var principalLlm = Immediate("principal answered");
        var coordinator = Coordinator(principalLlm, null, ("alpha", Immediate("a")));
        var producer = LlmStep("Producer", Immediate("unused"));
        var services = ServicesWith(recorder);

        Task<IStepResult> RunWith(IStepResult input) =>
            new Pipeline().ExecuteAsync("flow", [coordinator], input, new LlmPipelineContext(recorder.Channel, services)).WaitAsync(Limit);

        var help = await RunWith(new StepResult<UserInput>(producer, new UserInput("/help")));
        Assert.StartsWith("Commands, skills and agents:", Assert.IsType<string>(help.Value), StringComparison.Ordinal);
        Assert.Equal(0, principalLlm.Calls);

        var plain = await RunWith(new StepResult<UserInput>(producer, new UserInput("hello")));
        Assert.Equal("principal answered", plain.Value);
        Assert.Equal("user:hello", principalLlm.Conversations.Last()[^1]);

        var produced = await RunWith(new StepResult<string>(producer, "/help"));
        Assert.Equal("principal answered", produced.Value);
        Assert.Equal("user:/help", principalLlm.Conversations.Last()[^1]);
        await recorder.SettleAsync();
        Assert.Single(recorder.Of<CommandStartedEvent>());
    }

    // ---------------------------------------------------------------- the user and the principal

    [Fact]
    public async Task An_agent_the_principal_has_created_stays_in_the_conversation_even_with_a_library()
    {
        await using var recorder = new Recorder();
        string folder = TempFolder();
        try
        {
            var library = new FileAgentLibrary(folder);
            var registry = new InMemoryConversationAgentRegistry();
            var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_creator", "an agent that summarizes")],
                onInput: input => input.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("done") : null);
            var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm), [Alpha()],
                new AgentCoordinatorOptions { Creation = Creation(CreatorLlm(Spec("summarizer")), Immediate("x"), library) with { ConversationAgents = registry } });
            var context = new LlmPipelineContext(recorder.Channel, ServicesWith(recorder));
            AgentConversation.SetKey(context, "conv-s");

            Assert.Equal("done", (await Run(coordinator, context).WaitAsync(Limit)).Value);

            Assert.Empty(await library.ListAsync());
            Assert.Equal("summarizer", Assert.Single(registry.GetAgents("conv-s")).Name);
            Assert.Equal(AgentOrigin.Conversation, (await recorder.WaitFor<AgentCreatedEvent>()).Origin);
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
    public async Task The_principal_cannot_message_or_cancel_a_process_of_the_user_and_that_process_cannot_ask_the_coordinator()
    {
        await using var recorder = new Recorder();
        var entered = NewSignal();
        var release = NewSignal();
        var creatorTools = new ConcurrentQueue<string>();
        var creatorLlm = new ScriptedLlmService(async (request, ct) =>
        {
            var last = request.Conversation.History.Messages[^1];
            if (last.Role != LlmConstants.MessageRoles.Tool)
            {
                return ScriptedLlmService.ToolCalls((AgentToolNames.AskCoordinator, """{"question": "Which one?"}"""));
            }

            creatorTools.Enqueue(last.Content ?? "");
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return ScriptedLlmService.Text("NOT CREATED");
        });
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [],
            onInput: input => input.StartsWith("[User message]", StringComparison.Ordinal)
                ? ScriptedLlmService.Text("bye")
                : CallTool(AgentToolNames.AskUser, ("question", "Which topic?")));
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm), [Alpha()],
            new AgentCoordinatorOptions { Creation = Creation(creatorLlm, Immediate("x")) });
        var context = new LlmPipelineContext(recorder.Channel, ServicesWith(recorder));
        var run = Run(coordinator, context);

        await recorder.WaitFor<CoordinatorQuestionEvent>();
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.True(session.PostUserMessage("/create-agent something"));
        await entered.Task.WaitAsync(Limit);

        Assert.StartsWith("Error: this task comes from the user", creatorTools.Single(), StringComparison.Ordinal);
        Assert.StartsWith("Error: process p-1 was launched by the user", session.SendMessage("p-1", "stop"), StringComparison.Ordinal);
        var cancel = await session.CancelAsync("p-1");
        Assert.StartsWith("Error: process p-1 was launched by the user", cancel, StringComparison.Ordinal);
        Assert.Contains($"/{AgentCommandNames.Cancel} p-1", cancel, StringComparison.Ordinal);
        var byName = await session.CancelAsync(null, session.GetSnapshot().Processes.Single().AgentName);
        Assert.StartsWith("Error: the live processes of the agent", byName, StringComparison.Ordinal);
        Assert.Contains("only the user can stop them: p-1", byName, StringComparison.Ordinal);

        release.TrySetResult();
        var completed = await recorder.WaitFor<CommandCompletedEvent>(c => c.ProcessId != null);
        Assert.Equal((AgentCommandCodes.CreatorNotCreated, "NOT CREATED", "p-1"), (completed.Code, completed.Message, completed.Args["processId"]));

        Assert.True(session.PostUserMessage("thanks"));
        Assert.Equal("bye", (await run.WaitAsync(Limit)).Value);
    }

    [Fact]
    public async Task The_creations_of_the_user_have_a_limit_of_their_own_and_do_not_use_up_the_launches_of_the_principal()
    {
        await using var recorder = new Recorder();
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_alpha", "work")],
            onInput: input => input.StartsWith("[User message]", StringComparison.Ordinal)
                ? null
                : input.Contains("[Agent processes finished]", StringComparison.Ordinal)
                    ? ScriptedLlmService.Text("done")
                    : CallTool(AgentToolNames.AskUser, ("question", "Which topic?")));
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm), [Alpha()],
            new AgentCoordinatorOptions { MaxTotalAgents = 1, Creation = Creation(CreatorLlm(Spec("summarizer")), Immediate("x")) });
        var context = new LlmPipelineContext(recorder.Channel, ServicesWith(recorder));
        var run = Run(coordinator, context);

        await recorder.WaitFor<CoordinatorQuestionEvent>();
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.True(session.PostUserMessage("/create-agent a summarizer"));
        Assert.Equal(AgentCommandCodes.CreatorCreated, (await recorder.WaitFor<CommandCompletedEvent>(c => c.ProcessId != null)).Code);

        Assert.True(session.PostUserMessage("/create-agent another one"));
        var refused = await recorder.WaitFor<CommandCompletedEvent>(c => c.Code == AgentCommandCodes.CreatorLimit);
        Assert.Equal((CommandStatus.Failed, "1"), (refused.Status, refused.Args["limit"]));

        // The process of the user does not count toward the principal's MaxTotalAgents of 1.
        Assert.True(session.PostUserMessage("now launch alpha"));
        Assert.Equal("done", (await run.WaitAsync(Limit)).Value);
    }

    [Theory]
    [InlineData("principal")]
    [InlineData("alphastep")]
    [InlineData("coordinator")]
    [InlineData("agentcreator")]
    public async Task A_created_agent_cannot_take_the_name_of_a_step_of_the_coordinator_whatever_its_case(string name)
    {
        await using var recorder = new Recorder();
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", Immediate("never")), [Alpha()],
            new AgentCoordinatorOptions { Creation = Creation(CreatorLlm(Spec(name)), Immediate("x")) });
        var context = new LlmPipelineContext(recorder.Channel, ServicesWith(recorder));

        var result = await Run(coordinator, context, "/create-agent anything").WaitAsync(Limit);

        Assert.StartsWith($"REFUSED Error: '{name}' is the name of a step of this coordinator", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
        Assert.Empty(recorder.Of<AgentCreatedEvent>());
    }

    [Fact]
    public async Task The_context_of_an_agent_does_not_give_the_session_of_its_coordinator()
    {
        var probe = new SessionProbeTool();
        var workerLlm = new ScriptedLlmService((request, _) => Task.FromResult(
            request.Conversation.History.Messages[^1].Role == LlmConstants.MessageRoles.Tool
                ? ScriptedLlmService.Text("worked")
                : ScriptedLlmService.ToolCalls(("probe", "{}"))));
        var workerStep = LlmStep("WorkerStep", workerLlm);
        workerStep.Tools = [probe];
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_worker", "work")],
            onInput: input => input.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("done") : null);
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm), [new AgentCatalogEntry("worker", "Works.", workerStep)]);

        var result = await Run(coordinator, new LlmPipelineContext(null, Services())).WaitAsync(Limit);

        Assert.Equal("done", result.Value);
        Assert.False(probe.Found);
    }

    // ---------------------------------------------------------------- codes of the commands

    [Fact]
    public async Task Each_command_ends_with_a_stable_code_its_args_and_its_data()
    {
        await using var recorder = new Recorder();
        var value = new { Answer = 42 };
        var ping = new DelegateCommand("ping", "Answers pong.", _ => CommandResult.Success("pong", value));
        var services = ServicesWith(recorder, s => s.AddCommand(ping));
        var principalLlm = Immediate("never");
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm), [Alpha()],
            new AgentCoordinatorOptions { Creation = Creation(CreatorLlm(Spec("summarizer")), Immediate("x")) });

        async Task<IStepResult> Send(string text)
        {
            var context = new LlmPipelineContext(recorder.Channel, services);
            AgentConversation.SetKey(context, "conv-c");
            return await Run(coordinator, context, text).WaitAsync(Limit);
        }

        await Send("/help");
        var help = await recorder.WaitFor<CommandCompletedEvent>(c => c.Command == AgentCommandNames.Help);
        Assert.Equal(AgentCommandCodes.Help, help.Code);
        Assert.Contains(Assert.IsAssignableFrom<IReadOnlyList<SlashEntry>>(help.Data), e => e.Name == AgentCommandNames.Cancel);

        Assert.Equal("CREATED summarizer", (await Send("/create-agent a summarizer")).Value);
        var created = await recorder.WaitFor<CommandCompletedEvent>(c => c.Command == AgentCommandNames.CreateAgent);
        Assert.Equal((AgentCommandCodes.CreatorCreated, "summarizer", "p-1"), (created.Code, created.Args["name"], created.Args["processId"]));
        Assert.Equal("summarizer", Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<CreatedAgentInfo>>(created.Data)).Name);
        Assert.Equal(("summarizer", "1"), (created.Args["names"], created.Args["count"]));

        await Send("/agents");
        var agents = await recorder.WaitFor<CommandCompletedEvent>(c => c.Command == AgentCommandNames.Agents);
        var listing = Assert.IsType<AgentListing>(agents.Data);
        Assert.Equal(AgentCommandCodes.AgentsList, agents.Code);
        Assert.Equal(["alpha", "creator"], listing.Catalog.Select(a => a.Name).Order());
        Assert.Equal("summarizer", Assert.Single(listing.Conversation).Name);
        Assert.Null(listing.Library);

        await Send("/ping");
        var pong = await recorder.WaitFor<CommandCompletedEvent>(c => c.Command == "ping");
        Assert.Equal((AgentCommandCodes.Succeeded, "pong"), (pong.Code, pong.Message));
        Assert.Same(value, pong.Data);

        Assert.Equal("There is no process 'p-7'.", (await Send("/cancel p-7")).Value);
        var notFound = await recorder.WaitFor<CommandCompletedEvent>(c => c.Code == AgentCommandCodes.ProcessNotFound);
        Assert.Equal("p-7", notFound.Args["processId"]);

        await Send("/cancel");
        var usage = await recorder.WaitFor<CommandCompletedEvent>(c => c.Code == AgentCommandCodes.Usage);
        Assert.Equal($"/{AgentCommandNames.Cancel} <process id>", usage.Args["usage"]);

        await Send("/nope");
        var unknown = await recorder.WaitFor<SlashInputUnknownEvent>();
        Assert.Equal((AgentCommandCodes.Unknown, "nope"), (unknown.Code, unknown.Args["name"]));
        Assert.StartsWith("/nope is not a command, a skill or an agent.", unknown.Message, StringComparison.Ordinal);
        Assert.Equal(0, principalLlm.Calls);
    }

    // ---------------------------------------------------------------- cancel

    [Fact]
    public async Task The_host_cancels_a_process_for_the_user_and_the_principal_is_told()
    {
        var entered = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = PrincipalWith(inputs, [("agent_worker", "work")],
            onInput: input => input.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("told: " + input) : null);
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { ResultDelivery = AgentResultDelivery.Inline }, ("worker", Hanging(entered)));
        var services = Services();
        var registry = services.GetRequiredService<AgentFlowRegistry>();
        var context = new LlmPipelineContext(null, services);
        var run = Run(coordinator, context);

        await entered.Task.WaitAsync(Limit);
        Assert.False(registry.CancelProcess(context.CorrelationId, "p-9"));
        Assert.True(registry.CancelProcess(context.CorrelationId, "p-1"));

        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        Assert.Contains("status 'cancelled'", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
        Assert.Contains("cancelled by the user", (string)result.Value!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_command_that_does_not_end_is_cancelled_when_the_step_runs_out_of_time_and_the_flow_is_closed_keeping_its_state()
    {
        await using var recorder = new Recorder();
        var entered = NewSignal();
        var slow = new DelegateCommand("slow", "Never ends by itself.", async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return CommandResult.Success("never");
        });
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [],
            onInput: _ => CallTool(AgentToolNames.AskUser, ("question", "Which topic?")));
        var coordinator = Coordinator(principalLlm, null, ("alpha", Immediate("a")));
        var draining = Draining(coordinator);
        coordinator.Timeout = TimeSpan.FromSeconds(1);
        var context = new LlmPipelineContext(recorder.Channel, ServicesWith(recorder, s => s.AddCommand(slow)));
        var run = Run(coordinator, context);

        await recorder.WaitFor<CoordinatorQuestionEvent>();
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.True(session.PostUserMessage("/slow"));
        await entered.Task.WaitAsync(Limit);
        await draining;

        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, result.SuspendInfo);
        Assert.Equal(AgentCloseReason.StepTimeout, AgentCoordinatorStep.GetRestSnapshot(result)!.CloseReason);
        var cancelled = await recorder.WaitFor<CommandCompletedEvent>(c => c.Command == "slow");
        Assert.Equal((CommandStatus.Failed, AgentCommandCodes.Cancelled, "the time limit of the step expired"),
            (cancelled.Status, cancelled.Code, cancelled.Args["reason"]));
    }

    // ---------------------------------------------------------------- the close and the restore

    [Fact]
    public async Task A_close_at_rest_whose_state_cannot_be_written_leaves_the_flow_waiting_and_it_goes_on()
    {
        var idle = 0;
        var secondIdle = NewSignal();
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_asker", "ask-task")],
            onInput: input => input.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL " + input) : null);
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { IdleTimeout = Idle, ResultDelivery = AgentResultDelivery.Inline },
            ("asker", AsksThenAnswers(AgentToolNames.AskUser)));
        coordinator.IdleExpired = session =>
        {
            if (Interlocked.Increment(ref idle) == 1)
            {
                // What the close would write has a value that cannot be written.
                session.FindProcess("p-1")!.Conversation.Metadata["poison"] = new Poison();
            }
            else
            {
                secondIdle.TrySetResult();
            }
        };
        var context = new LlmPipelineContext(null, Services());
        var run = Run(coordinator, context);

        await secondIdle.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        var snapshot = session.GetSnapshot();
        Assert.False(snapshot.IsClosed);
        Assert.Null(snapshot.CloseReason);
        var question = Assert.Single(snapshot.PendingQuestions);

        Assert.True(session.AnswerQuestion("p-1", question.QuestionId, "blue"));
        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        Assert.Null(result.SuspendInfo);
        Assert.Contains("got:blue", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restored_flow_of_commands_only_ends_with_what_its_last_command_answered()
    {
        await using var channel = new EventChannel();
        var (services, storage) = ServicesWithStorage(channel);
        using var _ = storage;
        var creatorLlm = new ScriptedLlmService((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1];
            var content = last.Content ?? "";
            if (last.Role != LlmConstants.MessageRoles.Tool)
            {
                return Task.FromResult(content.StartsWith("[A request of the user", StringComparison.Ordinal)
                    ? ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, """{"question": "Which length?"}"""))
                    : ScriptedLlmService.ToolCalls((AgentToolNames.ListModels, "{}")));
            }

            return Task.FromResult(content.Contains("\"models\"", StringComparison.Ordinal)
                ? ScriptedLlmService.ToolCalls((AgentToolNames.DefineAgent, Spec("summarizer").ToString()))
                : ScriptedLlmService.Text(content.StartsWith("Error", StringComparison.Ordinal) ? "REFUSED " + content : "CREATED " + JObject.Parse(content)["created"]));
        });
        var principalLlm = Immediate("never");
        AgentCoordinatorStep Build() => new("Coordinator", LlmStep("Principal", principalLlm), [Alpha()],
            new AgentCoordinatorOptions { IdleTimeout = Idle, Creation = Creation(creatorLlm, Immediate("x")) });
        var context = new LlmPipelineContext(channel, services);

        var first = await Run(Build(), context, "/create-agent a summarizer").WaitAsync(Limit);
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, first.SuspendInfo);
        var question = Assert.Single(AgentCoordinatorStep.GetRestSnapshot(first)!.PendingQuestions);

        var loaded = await Load(storage, context);
        var resumed = await Resume(Build(), loaded, new AgentQuestionAnswer("p-1", question.QuestionId, "short"));

        Assert.False(resumed.HasError, Error(resumed));
        Assert.Equal("CREATED summarizer", resumed.Value);
        Assert.Equal(0, principalLlm.Calls);
    }

    [Fact]
    public async Task A_restore_does_not_put_back_in_the_conversation_an_agent_another_flow_moved_to_the_library()
    {
        await using var channel = new EventChannel();
        var (services, storage) = ServicesWithStorage(channel);
        using var _ = storage;
        string folder = TempFolder();
        try
        {
            var library = new FileAgentLibrary(folder);
            var helper = new AgentSpecification("helper", "Helps.", "You help.", "fake", "small", [], [], AgentOrigin.Conversation, DateTimeOffset.UtcNow);
            var registry = new InMemoryConversationAgentRegistry();
            registry.TryAdd("conv-l", helper, 5);
            var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_asker", "ask-task")],
                onInput: input => input.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL " + input) : null);
            AgentCoordinatorStep Build(InMemoryConversationAgentRegistry agents) => new("Coordinator", LlmStep("Principal", principalLlm),
                [new AgentCatalogEntry("asker", "Asks.", LlmStep("AskerStep", AsksThenAnswers(AgentToolNames.AskUser)))],
                new AgentCoordinatorOptions
                {
                    IdleTimeout = Idle,
                    ResultDelivery = AgentResultDelivery.Inline,
                    Creation = Creation(CreatorLlm(Spec("x")), Immediate("x"), library) with { ConversationAgents = agents }
                });
            var context = new LlmPipelineContext(channel, services);
            AgentConversation.SetKey(context, "conv-l");

            var first = await Run(Build(registry), context).WaitAsync(Limit);
            var snapshot = AgentCoordinatorStep.GetRestSnapshot(first)!;
            Assert.Equal("helper", Assert.Single(snapshot.CreatedAgents).Name);

            // Another flow of the conversation kept it in the library while this one was at rest.
            Assert.True(await library.TryAddAsync(helper.WithOrigin(AgentOrigin.Library)));
            var restarted = new InMemoryConversationAgentRegistry();
            var loaded = await Load(storage, context);
            var resumed = await Resume(Build(restarted), loaded, new AgentQuestionAnswer("p-1", Assert.Single(snapshot.PendingQuestions).QuestionId, "blue"));

            Assert.False(resumed.HasError, Error(resumed));
            Assert.Contains("got:blue", Assert.IsType<string>(resumed.Value), StringComparison.Ordinal);
            Assert.Empty(restarted.GetAgents("conv-l"));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    // ---------------------------------------------------------------- stores

    [Fact]
    public async Task The_library_skips_files_of_other_types_or_versions_cleans_old_temporaries_and_updates_an_agent()
    {
        string folder = TempFolder();
        try
        {
            Directory.CreateDirectory(folder);
            const string fields = "\"description\": \"d\", \"systemPrompt\": \"p\", \"provider\": \"fake\", \"model\": \"small\"";
            File.WriteAllText(Path.Combine(folder, "number.json"), $$"""{ "version": 1, "name": 5, {{fields}} }""");
            File.WriteAllText(Path.Combine(folder, "tools.json"), $$"""{ "version": 1, "name": "tools", {{fields}}, "tools": "echo" }""");
            File.WriteAllText(Path.Combine(folder, "future.json"), $$"""{ "version": 99, "name": "future", {{fields}} }""");
            File.WriteAllText(Path.Combine(folder, "nested.json"), """{ "version": 1, "name": "nested", "description": { "a": 1 }, "systemPrompt": "p", "provider": "fake", "model": "small" }""");
            File.WriteAllText(Path.Combine(folder, "array.json"), "[1, 2]");
            string stale = Path.Combine(folder, ".old.0123.tmp");
            File.WriteAllText(stale, "half");
            File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
            string fresh = Path.Combine(folder, ".new.4567.tmp");
            File.WriteAllText(fresh, "being written");

            var library = new FileAgentLibrary(folder);
            var good = new AgentSpecification("good", "Good.", "You are good.", "fake", "small", ["echo"], [], AgentOrigin.Library, DateTimeOffset.UtcNow);
            Assert.True(await library.TryAddAsync(good));

            Assert.Equal(["good"], (await library.ListAsync()).Select(a => a.Name));
            Assert.Null(await library.GetAsync("future"));
            Assert.Null(await library.GetAsync("nested"));
            Assert.False(File.Exists(stale));
            Assert.True(File.Exists(fresh));

            Assert.True(await library.TryUpdateAsync(good with { Description = "Better." }));
            Assert.Equal("Better.", (await library.GetAsync("good"))!.Description);
            Assert.False(await library.TryUpdateAsync(good with { Name = "missing" }));
            Assert.Empty(Directory.EnumerateFiles(folder, ".good.*.tmp"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_specification_is_compared_by_its_content_and_read_only_from_fields_of_the_right_type()
    {
        var moment = DateTimeOffset.UtcNow;
        var a = new AgentSpecification("same", "D.", "P.", "fake", "small", new List<string> { "echo" }, new List<string> { "tone" }, AgentOrigin.Library, moment);
        var b = new AgentSpecification("same", "D.", "P.", "fake", "small", ["echo"], ["tone"], AgentOrigin.Library, moment);
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, b with { Tools = ["other"] });

        Assert.True(AgentSpecification.TryFromJson(a.ToJson(), out var read, out _));
        Assert.Equal(a with { CreatedAt = read!.CreatedAt }, read);
        Assert.False(AgentSpecification.TryFromJson(JObject.Parse("""{ "name": "x", "description": ["d"], "systemPrompt": "p", "provider": "f", "model": "m" }"""), out _, out var problem));
        Assert.NotNull(problem);
        Assert.False(AgentSpecification.TryFromJson(JObject.Parse("""{ "version": "1", "name": "x", "description": "d", "systemPrompt": "p", "provider": "f", "model": "m" }"""), out _, out _));
        Assert.False(AgentSpecification.TryFromJson(JObject.Parse("""{ "name": "x", "description": "d", "systemPrompt": "p", "provider": "f", "model": "m", "skills": [1] }"""), out _, out _));
    }

    [Fact]
    public void A_conversation_that_is_over_is_forgotten_by_the_registry()
    {
        var registry = new InMemoryConversationAgentRegistry();
        registry.TryAdd("over", new AgentSpecification("one", "D.", "P.", "fake", "small", [], [], AgentOrigin.Conversation, DateTimeOffset.UtcNow), 5);
        registry.TryAdd("over", new AgentSpecification("two", "D.", "P.", "fake", "small", [], [], AgentOrigin.Conversation, DateTimeOffset.UtcNow), 5);
        registry.TryAdd("other", new AgentSpecification("three", "D.", "P.", "fake", "small", [], [], AgentOrigin.Conversation, DateTimeOffset.UtcNow), 5);

        Assert.Equal(2, registry.RemoveConversation("over"));
        Assert.Empty(registry.GetAgents("over"));
        Assert.Single(registry.GetAgents("other"));
        Assert.Equal(0, registry.RemoveConversation("over"));
    }
}
