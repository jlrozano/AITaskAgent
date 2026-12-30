using System.ComponentModel;
using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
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
using AITaskAgent.LLM.Support;
using NJsonSchema;

namespace AITaskAgent.Tests;

/// <summary>
/// The strict structured output of some providers makes a model write every property, null for the ones it does not use. Those nulls were
/// read as they came: a number with a default failed to parse, and an optional text failed the validation against its schema.
/// </summary>
public class OptionalNullsTests
{
    public sealed record Line
    {
        public string Text { get; init; } = "";
        [DefaultValue(5)] public int Times { get; init; } = 5;
    }

    public sealed record Reply
    {
        public string Title { get; init; } = "";
        public string? Note { get; init; }
        [DefaultValue(3)] public int Count { get; init; } = 3;
        public List<Line> Lines { get; init; } = [];
    }

    private sealed class OneAnswer(string text) : ILlmService
    {
        public string Name => "one";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(LlmResult.Success([new LlmResponse { Content = text, FinishReason = FinishReason.Stop }]));

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;

        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    [Fact]
    public async Task A_typed_step_reads_the_null_of_an_optional_property_as_not_given()
    {
        LlmAgent agent = LlmAgent.FromProfile(new LlmProfile
        {
            Provider = new LlmProvider
            {
                Service = new OneAnswer("""{ "title": "2026-12-29T10:00:00Z", "note": null, "count": null, "lines": [ { "text": "a", "times": null }, { "text": "b", "times": 2 } ] }"""),
            },
            Model = "m",
            Inference = new LlmInferenceSettings { JsonSupport = true },
        });
        BaseLlmStep<IStepResult, LlmStepResult<Reply>> step = new("Ask", agent, "go") { MaxRetries = 1 };

        IStepResult result = await new Pipeline().ExecuteAsync("run", [step], new StepResult<string>(step, ""), new LlmPipelineContext());

        Assert.False(result.HasError, result.Error?.Message);
        Reply reply = ((LlmStepResult<Reply>)result).Value!;
        Assert.Equal("2026-12-29T10:00:00Z", reply.Title);   // a text that looks like a date is not touched
        Assert.Null(reply.Note);
        Assert.Equal(3, reply.Count);
        Assert.Equal([5, 2], reply.Lines.Select(l => l.Times));
    }

    [Theory]
    [InlineData("""{"a":null,"b":null,"c":null,"x":null}""", """{"a":null,"c":null,"x":null}""")]   // required, optional, admits null, not in the schema
    [InlineData("""{"a": "null", "b": "v"}""", """{"a": "null", "b": "v"}""")]                      // nothing to take out: the same text
    [InlineData("""{"a": null, """, """{"a": null, """)]                                             // not JSON: whoever parses it tells
    public async Task Only_the_nulls_that_stand_for_an_absent_property_are_removed(string json, string expected)
    {
        JsonSchema schema = await JsonSchema.FromJsonAsync("""
            { "type": "object", "required": ["a"],
              "properties": { "a": { "type": "string" }, "b": { "type": "string" }, "c": { "type": ["string", "null"] } } }
            """);

        Assert.Equal(expected, OptionalNulls.Remove(json, schema));
        Assert.Equal(json, OptionalNulls.Remove(json, null));
    }
}
