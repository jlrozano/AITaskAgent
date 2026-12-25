using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AITaskAgent.Tests;

/// <summary>
/// ToolResultRetention (DP-14): what a stateful step keeps of its turn's tool traffic once the turn ends. Discard (default)
/// keeps today's [user / assistant] pair; Summarize keeps each call followed by its result replaced by the tool's summary,
/// with the tool_call_id pairing and the bookmarks intact; Full keeps the complete results.
/// </summary>
public sealed class ToolResultRetentionTests
{
    private const string LongResult = "{\"rows\": [1, 2, 3], \"text\": \"a very long result that the next turns do not need in full\"}";

    /// <summary>An LlmTool that names what matters of its result.</summary>
    private sealed class CountingTool : LlmTool
    {
        public override string Name => "read_rows";
        public override string Description => "test";
        protected override BinaryData ParametersSchema => BinaryData.FromString("{}");

        protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken) =>
            Task.FromResult(LongResult);

        public override string SummarizeResult(string argumentsJson, string result) => "read_rows → 3 rows";
    }

    /// <summary>An LlmTool that keeps the default summary.</summary>
    private sealed class PlainTool : LlmTool
    {
        public override string Name => "plain";
        public override string Description => "test";
        protected override BinaryData ParametersSchema => BinaryData.FromString("{}");

        protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken) =>
            Task.FromResult(LongResult);
    }

    /// <summary>Calls the tools of the script in order, one call per model turn, then answers.</summary>
    private sealed class ScriptService(params string[] tools) : ILlmService
    {
        private int _calls;

        public string Name => "retention-stub";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            int n = ++_calls;
            return Task.FromResult(n <= tools.Length
                ? LlmResult.Success([new LlmResponse
                {
                    Content = "voy " + n,
                    FinishReason = FinishReason.ToolCalls,
                    ToolCalls = [new ToolCall { Id = "c" + n, Name = tools[n - 1], Arguments = "{\"page\": " + n + "}" }],
                }])
                : LlmResult.Success([new LlmResponse { Content = "final", FinishReason = FinishReason.Stop }]));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    private static async Task<(IReadOnlyList<Message> Messages, ConversationContext Conversation, string Before)> RunTurnAsync(
        ToolResultRetention? stepRetention, ToolResultRetention? registered, params string[] script)
    {
        ServiceCollection services = new();
        if (registered is { } value)
        {
            services.AddSingleton<IOptions<AITaskAgentOptions>>(Options.Create(new AITaskAgentOptions { Conversation = new ConversationOptions { ToolResultRetention = value } }));
        }

        LlmPipelineContext context = new(null, services.BuildServiceProvider());
        ConversationContext conversation = context.AsLlmContext("Chat").Conversation;
        conversation.AddUserMessage("earlier question");
        conversation.AddAssistantMessage("earlier answer");
        string before = conversation.CreateBookmark();

        TemplateLlmStep<LlmStringStepResult, LlmStringStepResult> step = new(
            "Chat",
            LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = new ScriptService(script) }, Model = "test-model", Inference = new LlmInferenceSettings { UseStreaming = false } }),
            templateProvider: null,
            promptTemplateString: "{{Input}}")
        {
            Tools = [new CountingTool(), new PlainTool(), new EchoTool()],
            ToolResultRetention = stepRetention,
        };

        IStep asStep = step;
        IStepResult result = await asStep.ExecuteAsync(new LlmStringStepResult(new EmptyStep("Seed")) { Content = "hazlo" }, context, 1, null, CancellationToken.None);
        Assert.False(result.HasError, result.Error?.Message);
        await asStep.FinalizeAsync(result, context, CancellationToken.None);
        return (context.AsLlmContext("Chat").Conversation.History.Messages, context.AsLlmContext("Chat").Conversation, before);
    }

    [Fact]
    public async Task Default_discards_the_tool_traffic_as_before()
    {
        var (messages, _, _) = await RunTurnAsync(null, null, "read_rows");

        Assert.Equal(["earlier question", "earlier answer", "hazlo", "final"], messages.Select(m => m.Content));
        Assert.DoesNotContain(messages, m => m.Role == LlmConstants.MessageRoles.Tool || m.ToolCalls is { Count: > 0 });
    }

    [Fact]
    public async Task Summarize_keeps_each_call_with_its_result_replaced_by_the_tool_summary()
    {
        var (messages, _, _) = await RunTurnAsync(ToolResultRetention.Summarize, null, "read_rows", "plain");

        Assert.Collection(messages.Skip(2),
            m => { Assert.Equal(LlmConstants.MessageRoles.User, m.Role); Assert.Equal("hazlo", m.Content); },
            m => { Assert.Equal("c1", Assert.Single(m.ToolCalls!).Id); Assert.Equal("voy 1", m.Content); },
            m =>
            {
                Assert.Equal(LlmConstants.MessageRoles.Tool, m.Role);
                Assert.Equal("c1", m.ToolCallId);
                Assert.Equal("read_rows → 3 rows", m.Content);
                Assert.Equal(true, m.Metadata[BaseLlmStep<LlmStringStepResult, LlmStringStepResult>.SummarizedToolResultMetadataKey]);
            },
            m => Assert.Equal("c2", Assert.Single(m.ToolCalls!).Id),
            m =>
            {
                Assert.Equal("c2", m.ToolCallId);
                Assert.StartsWith("[tool result summarized] plain({\"page\": 2}) → " + LongResult.Length + " chars: {", m.Content);
            },
            m => { Assert.Equal(LlmConstants.MessageRoles.Assistant, m.Role); Assert.Equal("final", m.Content); Assert.Null(m.ToolCalls); });
    }

    [Fact]
    public async Task A_tool_that_is_not_an_LlmTool_gets_the_default_summary()
    {
        var (messages, _, _) = await RunTurnAsync(ToolResultRetention.Summarize, null, "list_dir");

        Message result = Assert.Single(messages, m => m.Role == LlmConstants.MessageRoles.Tool);
        Assert.Equal("[tool result summarized] list_dir({\"page\": 1}) → 7 chars: listing", result.Content);
    }

    [Fact]
    public async Task Full_keeps_the_complete_results()
    {
        var (messages, _, _) = await RunTurnAsync(ToolResultRetention.Full, null, "read_rows");

        Message result = Assert.Single(messages, m => m.Role == LlmConstants.MessageRoles.Tool);
        Assert.Equal(LongResult, result.Content);
        Assert.Equal("c1", result.ToolCallId);
        Assert.Equal("final", messages[^1].Content);
    }

    [Fact]
    public async Task The_registered_option_applies_and_the_step_overrides_it()
    {
        var (fromOptions, _, _) = await RunTurnAsync(null, ToolResultRetention.Summarize, "read_rows");
        var (overridden, _, _) = await RunTurnAsync(ToolResultRetention.Discard, ToolResultRetention.Summarize, "read_rows");

        Assert.Equal("read_rows → 3 rows", Assert.Single(fromOptions, m => m.Role == LlmConstants.MessageRoles.Tool).Content);
        Assert.DoesNotContain(overridden, m => m.Role == LlmConstants.MessageRoles.Tool);
    }

    [Fact]
    public async Task A_bookmark_taken_before_the_turn_still_points_at_the_same_place()
    {
        var (_, conversation, before) = await RunTurnAsync(ToolResultRetention.Summarize, null, "read_rows");

        Assert.Equal(2, conversation.History.Bookmarks[before]);
        Assert.Equal(["hazlo", "voy 1", "read_rows → 3 rows", "final"], conversation.History.GetMessagesFromBookmark(before).Select(m => m.Content));
    }

    [Fact]
    public void The_default_summary_bounds_the_arguments_and_the_start()
    {
        string summary = LlmTool.DefaultResultSummary("t", "{\n  \"q\": \"" + new string('x', 50) + "\"\n}", new string('r', 500), maxArguments: 10, maxStart: 20);

        Assert.Equal("[tool result summarized] t({ \"q\": \"xx…) → 500 chars: " + new string('r', 20) + "…", summary);
        Assert.Equal("[tool result summarized] t() → 0 chars", LlmTool.DefaultResultSummary("t", null, null));
    }
}
