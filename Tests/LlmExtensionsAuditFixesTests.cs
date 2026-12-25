using AITaskAgent.Configuration;
using AITaskAgent.Core;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Base;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Hooks;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Conversation.Storage;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Support;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;

namespace AITaskAgent.Tests;

/// <summary>
/// Medium and low findings of the 2026-11-15 audit for <c>AITaskAgent.Extensions.Llm</c>: culture-dependent parsing,
/// JSON extraction, usage and <c>tool_choice</c> of the tool loop's final-answer turn, the intention step's history
/// edit, the tools of <c>TemplateLlmStep</c>, <c>JsonSupport</c> from the profile, provider resolution by partial name, the
/// bookmark after a fallback switch, the key in <c>LlmRequest.ToString()</c> and the conversation file write.
/// </summary>
public sealed class LlmExtensionsAuditFixesTests
{
    private static IStepResult Start => new StepResult<string>(new EmptyStep(), "hola");

    private static LlmResponse ToolCall(int n) => new()
    {
        Content = "",
        FinishReason = FinishReason.ToolCalls,
        ToolCalls = [new ToolCall { Id = $"call_{n}", Name = "list_dir", Arguments = $"{{\"path\":\"dir{n}\"}}" }],
    };

    private static LlmResponse Answer(string text) => new() { Content = text, FinishReason = FinishReason.Stop };

    /// <summary>LLM double that answers from a script with a fixed usage per call and records each request.</summary>
    private sealed class UsageLlm(Func<int, LlmResponse> respond) : ILlmService
    {
        private int _calls;

        public ConcurrentQueue<LlmRequest> Requests { get; } = new();

        public string Name => "usage";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref _calls);
            Requests.Enqueue(request);
            return Task.FromResult(LlmResult.Success([respond(call)], tokensUsed: 10, promptTokens: 7, completionTokens: 3));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;

        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    private const string ToolAsk = """
        name: p
        steps:
          - id: Ask
            type: LlmStep
            userPrompt: go
            tools: [list_dir]
            maxToolIterations: 2
            hooks:
              onToolLimit: Auditor.Final
        """;

    private static HookKit ToolKit(ILlmService llm)
    {
        HookKit kit = new(llm, s => s.AddSingleton<ITool>(new EchoTool()));
        kit.Hooks.Add("Auditor.Final", HookKind.Hook,
            (Func<ToolLimitArgs, Task<ToolLimitDecision>>)(_ => Task.FromResult(ToolLimitDecision.FinalAnswer("Answer now."))));
        return kit;
    }

    // ── LlmHelpers ───────────────────────────────────────────────────────────

    [Fact]
    public void ConvertOrThrow_reads_numbers_with_the_invariant_culture()
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("es-ES");

            Assert.Equal(0.85, (double)LlmHelpers.ConvertOrThrow("0.85", typeof(double)));
            Assert.Equal(0.85m, (decimal)LlmHelpers.ConvertOrThrow(" 0.85 ", typeof(decimal)));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("{\"a\":1}\n\nNote: see [1].", "{\"a\":1}")]
    [InlineData("Here: {\"s\":\"a } b\"} and {\"b\":2}", "{\"s\":\"a } b\"}")]
    [InlineData("```json\n[{\"x\":[1,2]}]\n```", "[{\"x\":[1,2]}]")]
    [InlineData("{\"a\":{\"b\":\"\\\"}\"}}", "{\"a\":{\"b\":\"\\\"}\"}}")]
    public void CleanJsonResponse_stops_at_the_bracket_that_closes_the_payload(string content, string expected)
        => Assert.Equal(expected, LlmHelpers.CleanJsonResponse(content));

    [Fact]
    public void CleanJsonResponse_keeps_the_old_span_when_the_payload_never_closes()
        => Assert.Equal("{\"a\":[1,2]", LlmHelpers.CleanJsonResponse("{\"a\":[1,2]"));

    // ── Tool loop: usage and the final-answer turn ───────────────────────────

    [Fact]
    public async Task The_final_answer_after_the_iteration_limit_counts_the_usage_of_the_whole_tool_loop()
    {
        UsageLlm llm = new(n => n <= 2 ? ToolCall(n) : Answer("final answer"));

        IStepResult result = await ToolKit(llm).RunAsync(ToolAsk);

        Assert.False(result.HasError, result.Error?.Message);
        LlmStringStepResult answer = Assert.IsType<LlmStringStepResult>(result);
        Assert.Equal(3, llm.Requests.Count);
        Assert.Equal(30, answer.TokensUsed);
    }

    [Fact]
    public async Task The_final_answer_turn_does_not_leave_tool_choice_none_for_the_next_attempt()
    {
        ToolScriptLlm llm = new(n => n <= 2 ? ToolCall(n) : Answer("final answer"));
        HookKit kit = ToolKit(llm);
        int parses = 0;
        kit.Hooks.Add("Parse.Once", HookKind.Hook, (HookAround<ParseResponseArgs, (IStepResult? Result, string? Error)>)(async (args, next) =>
            ++parses == 1 ? (null, "rejected once") : await next()));

        IStepResult result = await kit.RunAsync(ToolAsk.Replace("onToolLimit: Auditor.Final", "onToolLimit: Auditor.Final\n      parseResponse: Parse.Once"));

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal(4, llm.Calls);
        Assert.Equal("none", llm.Requests.ElementAt(2).ToolChoice);
        Assert.Null(llm.Requests.ElementAt(3).ToolChoice);
    }

    [Fact]
    public async Task A_provider_that_throws_in_the_final_answer_turn_is_a_typed_provider_failure()
    {
        ToolScriptLlm llm = new(n => n <= 2
            ? ToolCall(n)
            : throw new HttpRequestException("unavailable", null, HttpStatusCode.ServiceUnavailable));

        IStepResult result = await ToolKit(llm).RunAsync(ToolAsk);

        Assert.True(result.HasError);
        LlmProviderException failure = Assert.IsType<LlmProviderException>(result.Error!.OriginalException);
        Assert.IsType<HttpRequestException>(failure.InnerException);
    }

    // ── IntentionAnalyzerStep ────────────────────────────────────────────────

    private const string IntentionJson =
        """{"SelectedOption":"A","SelectionReason":"r","UserFeedback":{"Message":"m","NeedMoreInfo":false},"DetailedPrompt":"p"}""";

    [Fact]
    public async Task IntentionAnalyzer_does_not_remove_an_earlier_turn_when_its_own_turn_went_to_another_conversation()
    {
        ScriptedLlmService llm = new(_ => IntentionJson);
        LlmAgent agent = LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = llm }, Model = "m" });
        IntentionAnalyzerStep<IStepResult> step = new("Intent", agent, [new IntentionOption { Id = "A", Description = "a" }])
        {
            // The turn runs on a fresh conversation, so nothing of it is written to the context's history.
            Hooks = new LlmStepHooks { SelectConversation = a => { a.UseHistory = false; return Task.CompletedTask; } }
        };
        LlmPipelineContext context = new();
        context.Conversation.AddUserMessage("u0");
        context.Conversation.AddAssistantMessage("a0");

        IStepResult result = await new Pipeline().ExecuteAsync("run", [step], Start, context);

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal(["u0", "a0"], context.Conversation.History.Messages.Select(m => m.Content));
    }

    [Fact]
    public async Task IntentionAnalyzer_still_drops_its_own_json_answer_from_the_history()
    {
        ScriptedLlmService llm = new(_ => IntentionJson);
        LlmAgent agent = LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = llm }, Model = "m" });
        IntentionAnalyzerStep<IStepResult> step = new("Intent", agent, [new IntentionOption { Id = "A", Description = "a" }]);
        LlmPipelineContext context = new();

        IStepResult result = await new Pipeline().ExecuteAsync("run", [step], Start, context);

        Assert.False(result.HasError, result.Error?.Message);
        Message only = Assert.Single(context.Conversation.History.Messages);
        Assert.Equal(LlmConstants.MessageRoles.User, only.Role);
    }

    // ── TemplateLlmStep tools ────────────────────────────────────────────────

    [Fact]
    public void TemplateLlmStep_without_tool_names_offers_the_agents_tools()
    {
        LlmAgent agent = new LlmAgent { Profile = new LlmProfile { Provider = new LlmProvider { Service = new ScriptedLlmService(_ => "ok") }, Model = "m" }, Tools = [new EchoTool()] };

        TemplateLlmStep<IStepResult, LlmStringStepResult> step = new("T", agent, promptTemplateString: "hi");

        Assert.Equal("list_dir", Assert.Single(step.EffectiveTools).Name);
        Assert.Empty(step.Tools);
    }

    [Fact]
    public async Task TemplateLlmStep_warns_about_a_tool_name_that_is_not_registered()
    {
        LlmAgent agent = LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = new ScriptedLlmService(_ => "ok") }, Model = "m" });
        TemplateLlmStep<IStepResult, LlmStringStepResult> step = new("T", agent, tools: ["no_such_tool_m2"], promptTemplateString: "hi");
        WarningLoggerFactory logs = new();
        ServiceProvider services = new ServiceCollection().AddSingleton<ILoggerFactory>(logs).BuildServiceProvider();

        IStepResult result = await new Pipeline().ExecuteAsync("run", [step], Start, new LlmPipelineContext(null, services));

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Empty(step.Tools);
        Assert.Contains(logs.Warnings, w => w.Contains("no_such_tool_m2"));
    }

    // ── JsonSupport ──────────────────────────────────────────────────────────

    [Fact]
    public async Task JsonSupport_declared_by_the_profile_asks_for_native_structured_output()
    {
        UsageLlm llm = new(_ => Answer(IntentionJson));
        LlmAgent agent = LlmAgent.FromProfile(new LlmProfile
        {
            Provider = new LlmProvider { Service = llm },
            Model = "m",
            Inference = new LlmInferenceSettings { JsonSupport = true }
        });
        IntentionAnalyzerStep<IStepResult> step = new("Intent", agent, [new IntentionOption { Id = "A", Description = "a" }]);

        IStepResult result = await new Pipeline().ExecuteAsync("run", [step], Start, new LlmPipelineContext());

        Assert.False(result.HasError, result.Error?.Message);
        LlmRequest sent = Assert.Single(llm.Requests);
        Assert.Equal(ResponseFormatType.JsonObject, sent.ResponseFormat?.Type);
        Assert.NotNull(sent.ResponseFormat!.JsonSchema);
    }

    // ── Fallback switch and the bookmark ─────────────────────────────────────

    private sealed class FailingLlm : ILlmService
    {
        public string Name => "down";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(LlmResult.Failure(new HttpRequestException("down", null, HttpStatusCode.ServiceUnavailable), true));

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;

        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    [Fact]
    public async Task A_round_that_fails_before_taking_its_bookmark_after_a_fallback_switch_finalizes_cleanly()
    {
        LlmAgent agent = LlmAgent.FromProfile(new LlmProfile
        {
            Provider = new LlmProvider { Service = new FailingLlm() },
            Model = "primary",
            Fallbacks = [new LlmFallback("backup", new LlmProvider { Service = new ScriptedLlmService(_ => "ok") })]
        });
        int selections = 0;
        BaseLlmStep<IStepResult, LlmStringStepResult> step = new("Ask", agent, "go")
        {
            // Second round (the fallback's): the hook fails before the round takes its bookmark.
            Hooks = new LlmStepHooks
            {
                SelectConversation = _ => ++selections == 2 ? throw new InvalidOperationException("hook bug") : Task.CompletedTask
            }
        };

        IStepResult result = await new Pipeline().ExecuteAsync("run", [step], Start, new LlmPipelineContext());

        Assert.True(result.HasError);
        Assert.IsType<StepHookException>(result.Error!.OriginalException);
        Assert.Equal(2, selections);
    }

    // ── LlmRequest.ToString ──────────────────────────────────────────────────

    [Fact]
    public void LlmRequest_ToString_does_not_print_the_api_key()
    {
        LlmRequest request = new() { Conversation = new ConversationContext(), Model = "m", ApiKey = "sk-secret-m2-123", BaseUrl = "https://x.test" };

        string text = request.ToString();

        Assert.DoesNotContain("sk-secret-m2-123", text);
        Assert.Contains("ApiKey = ***", text);
        Assert.Contains("BaseUrl = https://x.test", text);
        Assert.Contains("Model = m", text);
    }

    // ── FileConversationStorage ──────────────────────────────────────────────

    /// <summary>
    /// A crash in the middle of the write is what the temporary file protects against, and it cannot be reproduced
    /// here; this checks the write still round-trips, replaces the previous file and leaves no temporary behind.
    /// </summary>
    [Fact]
    public async Task FileConversationStorage_replaces_the_file_and_leaves_no_temporary_behind()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"conv-m2-{Guid.NewGuid():N}");
        try
        {
            FileConversationStorage storage = new(folder);
            ConversationContext conversation = new() { ConversationId = "c1" };
            conversation.AddUserMessage("first");
            await storage.SaveConversationAsync(conversation);
            conversation.AddAssistantMessage("second");
            await storage.SaveConversationAsync(conversation);

            ConversationContext? loaded = await storage.GetConversationAsync("c1");

            Assert.Equal(["first", "second"], loaded!.History.Messages.Select(m => m.Content));
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
            Assert.Equal(["c1"], await storage.ListConversationsAsync());
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    // ── Provider service resolution ──────────────────────────────────────────

    private sealed class NamedService(string name) : ILlmService
    {
        public string Name => name;
        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(LlmResult.Success([]));
        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => AsyncEnumerable.Empty<LlmStreamChunk>();
        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    private static LlmEnvironment Environment(string serviceType, params string[] registered)
    {
        const string llm = "AITaskAgent:LlmProviders";
        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{llm}:Providers:P1:BaseUrl"] = "https://example.test",
            [$"{llm}:Providers:P1:ServiceType"] = serviceType,
            [$"{llm}:Profiles:default:Provider"] = "P1",
            [$"{llm}:Profiles:default:Model"] = "m"
        }).Build());
        foreach (string name in registered)
        {
            services.AddSingleton<ILlmService>(new NamedService(name));
        }
        services.AddAITaskAgent();
        using ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<LlmEnvironment>>().Value;
    }

    [Fact]
    public void A_partial_service_type_matching_several_services_fails_instead_of_taking_the_first()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Environment("openai", "azure-openai", "openai-responses"));

        Assert.Contains("matches several", ex.Message);
    }

    [Fact]
    public void Exact_and_unambiguous_partial_service_types_still_resolve()
    {
        Assert.Equal("openai", Environment("OpenAI", "azure-openai", "openai").Providers["P1"].Service.Name);
        Assert.Equal("azure-openai-responses", Environment("responses", "azure-openai-responses", "openai").Providers["P1"].Service.Name);
    }
}

/// <summary>The LLM.Invoke span of a tool-loop iteration; the tracing switch is process-wide, hence the collection.</summary>
[Collection(TelemetrySwitchCollection.Name)]
public sealed class LlmInvokeSpanTests
{
    [Fact]
    public async Task Each_iteration_of_the_tool_loop_gets_its_own_span_not_a_child_of_the_previous_one()
    {
        string model = $"span-{Guid.NewGuid():N}";
        ConcurrentQueue<Activity> spans = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == AITaskAgentConstants.TelemetryTags.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "LLM.Invoke"
                    && Equals(activity.GetTagItem(AITaskAgentConstants.TelemetryTags.LlmModel), model))
                {
                    spans.Enqueue(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        bool tracing = Telemetry.TracingEnabled;
        Telemetry.TracingEnabled = true;
        try
        {
            ToolScriptLlm llm = new(n => n == 1
                ? new LlmResponse
                {
                    Content = "",
                    FinishReason = FinishReason.ToolCalls,
                    ToolCalls = [new ToolCall { Id = "call_1", Name = "list_dir", Arguments = "{}" }]
                }
                : new LlmResponse { Content = "done", FinishReason = FinishReason.Stop });
            LlmAgent agent = LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = llm }, Model = model });
            BaseLlmStep<IStepResult, LlmStringStepResult> step = new("Ask", agent, "go") { Tools = [new EchoTool()] };

            IStepResult result = await new Pipeline().ExecuteAsync("run", [step], new StepResult<string>(new EmptyStep(), "x"), new LlmPipelineContext());

            Assert.False(result.HasError, result.Error?.Message);
            Assert.Equal(2, spans.Count);
            Activity first = spans.Single(a => Equals(a.GetTagItem("llm.iteration"), 0));
            Activity second = spans.Single(a => Equals(a.GetTagItem("llm.iteration"), 1));
            Assert.NotEqual(first.SpanId, second.ParentSpanId);
            Assert.Equal(first.ParentSpanId, second.ParentSpanId);
        }
        finally
        {
            Telemetry.TracingEnabled = tracing;
        }
    }
}
