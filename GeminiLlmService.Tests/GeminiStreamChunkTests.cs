using Google.GenAI.Types;
using Microsoft.Extensions.Logging.Abstractions;
using LlmFinishReason = AITaskAgent.LLM.Constants.FinishReason;

namespace GeminiLlmService.Tests;

/// <summary>
/// Streaming conversion of Gemini responses: the closing chunk must survive a candidate without text, and tool calls
/// that arrive in different chunks must keep distinct indices and ids.
/// </summary>
public class GeminiStreamChunkTests
{
    private static GeminiLlmServiceClass Service() => new(NullLogger<GeminiLlmServiceClass>.Instance);

    private static GenerateContentResponse Response(Candidate candidate, GenerateContentResponseUsageMetadata? usage = null) =>
        new() { Candidates = [candidate], UsageMetadata = usage };

    private static GenerateContentResponseUsageMetadata Usage() =>
        new() { PromptTokenCount = 10, CandidatesTokenCount = 5, TotalTokenCount = 15 };

    private static Candidate Call(string name) => new()
    {
        Content = new Content
        {
            Role = "model",
            Parts = [new Part { FunctionCall = new FunctionCall { Name = name, Args = new Dictionary<string, object> { ["x"] = 1 } } }]
        }
    };

    [Fact]
    public void A_final_chunk_with_finish_reason_and_no_parts_emits_a_closing_chunk_with_usage()
    {
        var response = Response(new Candidate { FinishReason = FinishReason.MAX_TOKENS }, Usage());

        var chunk = Assert.Single(Service().ProcessStreamChunk(response, []));

        Assert.True(chunk.IsComplete);
        Assert.Equal(LlmFinishReason.Length, chunk.FinishReason);
        Assert.Equal("MAX_TOKENS", chunk.RawFinishReason);
        Assert.Equal(15, chunk.TokensUsed);
        Assert.Equal(10, chunk.PromptTokens);
        Assert.Equal(5, chunk.CompletionTokens);
    }

    [Fact]
    public void A_final_chunk_with_empty_text_still_closes_the_candidate()
    {
        var candidate = new Candidate
        {
            FinishReason = FinishReason.SAFETY,
            Content = new Content { Parts = [new Part { Text = "" }] }
        };

        var chunk = Assert.Single(Service().ProcessStreamChunk(Response(candidate, Usage()), []));

        Assert.True(chunk.IsComplete);
        Assert.Equal(LlmFinishReason.ContentFilter, chunk.FinishReason);
    }

    [Fact]
    public void A_final_chunk_with_text_emits_a_single_closing_chunk()
    {
        var candidate = new Candidate
        {
            FinishReason = FinishReason.STOP,
            Content = new Content { Parts = [new Part { Text = "fin" }] }
        };

        var chunk = Assert.Single(Service().ProcessStreamChunk(Response(candidate, Usage()), []));

        Assert.Equal("fin", chunk.Delta);
        Assert.True(chunk.IsComplete);
    }

    [Fact]
    public void A_usage_only_chunk_without_candidates_keeps_the_usage()
    {
        var chunk = Assert.Single(Service().ProcessStreamChunk(new GenerateContentResponse { UsageMetadata = Usage() }, []));

        Assert.True(chunk.IsComplete);
        Assert.Null(chunk.FinishReason);
        Assert.Equal(15, chunk.TokensUsed);
    }

    [Fact]
    public void Tool_calls_in_different_chunks_get_distinct_indices_and_ids()
    {
        var service = Service();
        var counters = new Dictionary<int, int>();

        var first = service.ProcessStreamChunk(Response(Call("read_file")), counters).Single().ToolCallUpdates!.Single();
        var second = service.ProcessStreamChunk(Response(Call("write_file")), counters).Single().ToolCallUpdates!.Single();

        Assert.Equal(0, first.Index);
        Assert.Equal(1, second.Index);
        Assert.NotEqual(first.ToolCallId, second.ToolCallId);
        Assert.Equal("read_file", first.FunctionName);
        Assert.Equal("write_file", second.FunctionName);
    }

    [Fact]
    public void Tool_call_counters_are_per_stream()
    {
        var service = Service();

        var a = service.ProcessStreamChunk(Response(Call("f")), []).Single().ToolCallUpdates!.Single();
        var b = service.ProcessStreamChunk(Response(Call("f")), []).Single().ToolCallUpdates!.Single();

        Assert.Equal(0, a.Index);
        Assert.Equal(0, b.Index);
        Assert.NotEqual(a.ToolCallId, b.ToolCallId);
    }
}
