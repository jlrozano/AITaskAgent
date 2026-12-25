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
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Tests;

/// <summary>An LLM step announces what it sends (rendered prompts, model, tools) with an <see cref="LlmRequestEvent"/> before the first call.</summary>
public sealed class LlmRequestEventTests
{
    private sealed class EchoTool : ITool
    {
        public string Name => "echo";
        public string Description => "test tool";
        public bool IsReadOnly => true;
        public ToolDefinition GetDefinition() => new() { Name = Name, Description = Description, ParametersJsonSchema = "{}" };
        public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken) =>
            Task.FromResult("ok");
    }

    private sealed class OneAnswerService : ILlmService
    {
        public string Name => "stub";
        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(LlmResult.Success([new LlmResponse { Content = "hola", FinishReason = FinishReason.Stop }], tokensUsed: 2, promptTokens: 1, completionTokens: 1, model: "m"));
        public async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield break;
        }
        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    private static async Task<List<LlmRequestEvent>> RunAsync(string input, string? system)
    {
        var provider = new LlmProvider { Service = new OneAnswerService(), Models = [] };
        IStep step = new StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>(
            "Req",
            LlmAgent.FromProfile(new LlmProfile { Provider = provider, Model = "deployment", Inference = new LlmInferenceSettings { UseStreaming = false } }),
            templateProvider: null,
            promptTemplateString: "Datos: {{Input}}",
            systemTemplateString: system ?? "")
        {
            Tools = [new EchoTool()]
        };

        var events = new List<IProgressEvent>();
        var channel = new EventChannel();
        using (channel.Subscribe((ev, _) => { lock (events) events.Add(ev); return Task.CompletedTask; }))
        {
            await step.ExecuteAsync(new LlmStringStepResult(new EmptyStep("Seed")) { Content = input }, new LlmPipelineContext(channel), attempt: 1, lastStepResult: null, CancellationToken.None);
            await channel.DisposeAsync();
            lock (events) return [.. events.OfType<LlmRequestEvent>()];
        }
    }

    [Fact]
    public async Task It_carries_the_rendered_user_message_the_model_and_the_tool_names_once()
    {
        var ev = Assert.Single(await RunAsync("hazlo", system: "Eres un test"));

        Assert.Equal("Req", ev.StepName);
        Assert.Equal("Datos: hazlo", ev.UserMessage);
        Assert.Equal("deployment", ev.Model);
        Assert.Equal(["echo"], ev.Tools);
        Assert.False(ev.Truncated);
        Assert.Contains("Eres un test", ev.SystemPrompt);
    }

    [Fact]
    public async Task A_message_over_the_cap_is_cut_and_flagged()
    {
        var ev = Assert.Single(await RunAsync(new string('x', LlmRequestEvent.MaxTextChars + 500), system: null));

        Assert.True(ev.Truncated);
        Assert.Equal(LlmRequestEvent.MaxTextChars, ev.UserMessage!.Length);
    }
}
