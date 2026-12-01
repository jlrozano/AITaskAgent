using System.Diagnostics;
using AITaskAgent.LLM.Models;
using Newtonsoft.Json.Linq;
using Xunit.Abstractions;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>Streaming with the real <c>claude</c> (skipped unless <c>AITASK_CLAUDE_CODE_LIVE=1</c>): one call of the cheapest model, capped at 0.03 USD.</summary>
public sealed class LiveStreamingTests(ITestOutputHelper output) : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    [LiveFact]
    public async Task A_real_answer_of_about_150_words_arrives_in_pieces_spread_in_time_that_add_up_to_the_result()
    {
        var path = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";
        var request = _h.Request(
                "Write a plain-text paragraph of about 150 words describing how a river forms, from rain to the sea. No title, no lists.",
                new { Tools = "", Isolation = "Safe", RetryMaxAttempts = 1, MaxTurns = 2, RequestTimeoutSeconds = 120, MaxBudgetUsd = 0.03 },
                system: "You are a concise writer.", baseUrl: path)
            with { Model = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_MODEL") is { Length: > 0 } m ? m : "haiku" };
        // The real CLI needs its own login: the whole environment of the host for this test only (the provider never passes ANTHROPIC_API_KEY).
        var service = new ClaudeCodeLlmService(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);

        var clock = Stopwatch.StartNew();
        var chunks = new List<(TimeSpan At, LlmStreamChunk Chunk)>();
        await foreach (var chunk in service.InvokeStreamingAsync(request))
            chunks.Add((clock.Elapsed, chunk));

        var final = chunks[^1].Chunk;
        Assert.True(final.IsComplete);
        var content = chunks.Where(c => !c.Chunk.IsComplete && !c.Chunk.IsThinking).ToList();
        var reconstructed = string.Concat(chunks.Where(c => !c.Chunk.IsThinking).Select(c => c.Chunk.Delta));
        var raw = Assert.IsType<JObject>(final.NativeChunk);
        var spread = content.Count > 0 ? content[^1].At - content[0].At : TimeSpan.Zero;
        output.WriteLine(FormattableString.Invariant(
            $"content chunks before the final one: {content.Count}; first at {content.FirstOrDefault().At.TotalMilliseconds:0} ms, last at {content.LastOrDefault().At.TotalMilliseconds:0} ms, final at {chunks[^1].At.TotalMilliseconds:0} ms; final delta {final.Delta.Length} chars; words {reconstructed.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length}; cost {raw["total_cost_usd"]} USD; tokens prompt {final.PromptTokens} output {final.CompletionTokens}"));

        Assert.Equal(raw["result"]!.Value<string>(), reconstructed);
        Assert.True(content.Count >= 5, $"{content.Count} content chunks");
        Assert.True(spread >= TimeSpan.FromMilliseconds(300), $"the content chunks arrived within {spread.TotalMilliseconds:0} ms");
        Assert.True(chunks[^1].At - content[0].At >= TimeSpan.FromMilliseconds(300), "the first piece did not arrive before the end");
    }
}
