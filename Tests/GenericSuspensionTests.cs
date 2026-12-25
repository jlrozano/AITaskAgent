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
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Streaming;
using AITaskAgent.LLM.Tools.Base;
using AITaskAgent.LLM.Tools.Implementation;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Tests;

/// <summary>
/// The generic suspension: a <see cref="SuspensionRequest"/> left in the context by code that is not a
/// step (a tool, a tag) suspends the run. A step that knows nothing about it is cached as finished and the
/// run pauses before the next step; an LLM step cooperates, suspends its own turn and resumes it with the
/// answer as a user message. Both survive a round trip through <see cref="PipelineContextSerializer"/>.
/// </summary>
public sealed class GenericSuspensionTests
{
    /// <summary>Counts its runs; optionally asks for a suspension; returns "{name}-out".</summary>
    private sealed class AskingStep(string name, SuspensionRequest? request = null) : StepBase(name, typeof(IStepResult), typeof(IStepResult))
    {
        public int Runs;

        protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        {
            Runs++;
            if (request != null)
            {
                PipelineSuspension.Request(context, request);
            }

            return Task.FromResult<IStepResult>(new StepResult<string>(this, $"{Name}-out"));
        }
    }

    /// <summary>Returns "{input}|{answer of the last pause}".</summary>
    private sealed class ReadingStep(string name) : StepBase(name, typeof(IStepResult), typeof(IStepResult))
    {
        public int Runs;

        protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        {
            Runs++;
            PipelineSuspension.TryGetResponse(context, out var response);
            return Task.FromResult<IStepResult>(new StepResult<string>(this, $"{input.Value}|{response?.Value}"));
        }
    }

    private static readonly IServiceProvider Services = new ServiceCollection().BuildServiceProvider();

    private static PipelineContext Persisted(PipelineContext context, PipelineContext fresh) =>
        PipelineContextSerializer.Deserialize(PipelineContextSerializer.Serialize(context), fresh);

    private static IStepResult Start => new StepResult<string>(new EmptyStep(), "start");

    private static IStepResult Answer(object value) => new StepResult<object>(new EmptyStep("Human"), value);

    [Fact]
    public void The_first_request_wins_and_the_second_is_refused()
    {
        var context = new PipelineContext(null, Services);

        Assert.True(PipelineSuspension.Request(context, new SuspensionRequest { Message = "first" }));
        Assert.False(PipelineSuspension.Request(context, new SuspensionRequest { Message = "second" }));

        Assert.True(PipelineSuspension.TryGetPendingRequest(context, out var pending));
        Assert.Equal("first", pending!.Message);
    }

    [Fact]
    public async Task A_step_that_leaves_a_request_pauses_the_run_before_the_next_step_and_the_resume_continues_there()
    {
        var ask = new AskingStep("A", new SuspensionRequest { Message = "Go on?", Marker = "confirm", RequestedBy = "test" });
        var read = new ReadingStep("B");
        IStep[] steps = [ask, read];
        var context = new PipelineContext(null, Services);

        var first = await new Pipeline().ExecuteAsync("pause", steps, Start, context);

        var waiting = Assert.IsType<AwaitingInputResult>(first);
        Assert.Equal("confirm", waiting.SuspendInfo);
        Assert.Equal("Go on?", waiting.Message);
        Assert.Equal("test", waiting.RequestedBy);
        Assert.True(PipelineResume.IsSuspended(context));
        Assert.Equal("A", PipelineResume.GetSuspendedStepPath(context));
        Assert.Equal(0, read.Runs);
        Assert.False(PipelineSuspension.TryGetPendingRequest(context, out _));

        // As a host restarting would: the run comes back from storage onto a fresh context.
        var restored = Persisted(context, new PipelineContext(null, Services));
        var resumed = await new Pipeline().ExecuteAsync("pause", steps, Answer("yes"), restored);

        Assert.Null(resumed.SuspendInfo);
        Assert.False(resumed.HasError, resumed.Error?.Message);
        Assert.Equal("A-out|yes", resumed.Value);
        Assert.Equal(1, ask.Runs);
        Assert.False(PipelineResume.IsSuspended(restored));
    }

    [Fact]
    public async Task Inside_a_group_the_run_pauses_after_the_child_and_resumes_with_the_next_child()
    {
        var ask = new AskingStep("A", new SuspensionRequest { Message = "Go on?" });
        var b = new ReadingStep("B");
        var c = new ReadingStep("C");
        IStep[] steps = [new GroupStep("grp", [ask, b]), c];
        var context = new PipelineContext(null, Services);

        var first = await new Pipeline().ExecuteAsync("group", steps, Start, context);

        Assert.Equal(SuspensionRequest.DefaultMarker, first.SuspendInfo);
        Assert.Equal("grp/A", PipelineResume.GetSuspendedStepPath(context));
        Assert.Equal(0, b.Runs);

        var restored = Persisted(context, new PipelineContext(null, Services));
        var resumed = await new Pipeline().ExecuteAsync("group", steps, Answer("ok"), restored);

        Assert.False(resumed.HasError, resumed.Error?.Message);
        Assert.Equal("A-out|ok|ok", resumed.Value);
        Assert.Equal(1, ask.Runs);
        Assert.Equal(1, b.Runs);
    }

    [Fact]
    public async Task An_answer_that_does_not_match_the_schema_suspends_again_with_the_reason()
    {
        var ask = new AskingStep("A", new SuspensionRequest
        {
            Message = "Approve?",
            ResponseSchema = """{ "type": "object", "properties": { "approved": { "type": "boolean" } }, "required": ["approved"] }"""
        });
        var read = new ReadingStep("B");
        IStep[] steps = [ask, read];
        var context = new PipelineContext(null, Services);
        await new Pipeline().ExecuteAsync("schema", steps, Start, context);

        var rejected = await new Pipeline().ExecuteAsync("schema", steps, Answer("sure"), context);

        var waiting = Assert.IsType<AwaitingInputResult>(rejected);
        Assert.False(string.IsNullOrEmpty(waiting.RejectionReason));
        Assert.True(PipelineResume.IsSuspended(context));
        Assert.Equal(0, read.Runs);

        var accepted = await new Pipeline().ExecuteAsync("schema", steps, Answer(new JObject { ["approved"] = true }), context);

        Assert.Null(accepted.SuspendInfo);
        Assert.Equal(1, read.Runs);
    }

    [Fact]
    public async Task A_tag_with_a_valid_body_asks_the_question_and_one_with_text_asks_with_the_raw_text()
    {
        var handler = new RequestUserInputTagHandler();

        var valid = new PipelineContext(null, Services);
        await handler.OnCompleteTagAsync([], """{"question": "Which one?", "kind": "choice", "options": ["a", "b"]}""", valid, default);
        Assert.True(PipelineSuspension.TryGetPendingRequest(valid, out var request));
        Assert.Equal("Which one?", request!.Message);
        Assert.Equal(UserInputRequest.Marker, request.Marker);
        Assert.Equal("choice", Assert.IsType<JObject>(request.DataToReview)["kind"]!.ToString());

        var raw = new PipelineContext(null, Services);
        await handler.OnCompleteTagAsync([], "Which module first, billing or orders?", raw, default);
        Assert.True(PipelineSuspension.TryGetPendingRequest(raw, out var rawRequest));
        Assert.Equal("Which module first, billing or orders?", rawRequest!.Message);
        Assert.Equal(UserInputRequest.RawMarker, rawRequest.Marker);
    }

    /// <summary>First call asks through the tool; every later call answers with what the last user message said.</summary>
    private sealed class AskingLlmService : ILlmService
    {
        private int _calls;

        public ConcurrentQueue<List<string>> Conversations { get; } = new();

        public string Name => "asking";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            var messages = request.Conversation.History.Messages;
            Conversations.Enqueue([.. messages.Select(m => $"{m.Role}:{m.Content}")]);

            return Task.FromResult(Interlocked.Increment(ref _calls) == 1
                ? LlmResult.Success([new LlmResponse
                {
                    Content = "",
                    FinishReason = FinishReason.ToolCalls,
                    ToolCalls = [new ToolCall { Id = "c1", Name = UserInputRequest.Name, Arguments = """{"question": "Which colour?"}""" }]
                }])
                : LlmResult.Success([new LlmResponse { Content = $"Colour: {messages[^1].Content}", FinishReason = FinishReason.Stop }]));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;

        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    [Fact]
    public async Task A_stateless_llm_step_suspends_on_its_tool_and_resumes_its_turn_from_storage_with_the_answer_as_a_user_message()
    {
        var llm = new AskingLlmService();
        LlmAgent agent = LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = llm }, Model = "test-model" });

        // A new instance for the resume: nothing of the turn may live in the step object.
        StatelessTemplateLlmStep<StepResult<string>, LlmStringStepResult> NewStep() =>
            new("Picker", agent, promptTemplateString: "Pick a colour", systemTemplateString: "You pick colours")
            {
                Tools = [new RequestUserInputTool()]
            };

        var context = new LlmPipelineContext(null, Services);
        var first = await new Pipeline().ExecuteAsync("llm", [NewStep()], new StepResult<string>(new EmptyStep(), "go"), context);

        var waiting = Assert.IsType<AwaitingInputResult>(first);
        Assert.Equal(UserInputRequest.Marker, waiting.SuspendInfo);
        Assert.Equal("Which colour?", waiting.Message);
        Assert.Equal("Picker", PipelineResume.GetSuspendedStepPath(context));

        var restored = Persisted(context, new LlmPipelineContext(null, Services));
        var resumed = await new Pipeline().ExecuteAsync("llm", [NewStep()], Answer("blue"), restored);

        Assert.False(resumed.HasError, resumed.Error?.Message);
        Assert.Equal("Colour: blue", resumed.Value);
        Assert.Equal(2, llm.Conversations.Count);
        Assert.Equal(
            ["user:Pick a colour", "assistant:", $"tool:{SuspendTool.RequestSentMessage}", "user:blue"],
            llm.Conversations.Last());
        Assert.False(PipelineResume.IsSuspended(restored));
    }
}
