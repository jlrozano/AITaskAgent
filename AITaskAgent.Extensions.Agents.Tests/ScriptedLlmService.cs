using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Streaming;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// An <see cref="ILlmService"/> whose answers come from a script: each call receives the request (with the conversation
/// as the step built it) and returns what the test decides. It records the conversation of every call as
/// <c>role:content</c> lines. No network, no real model.
/// </summary>
internal sealed class ScriptedLlmService(Func<LlmRequest, CancellationToken, Task<LlmResult>> script) : ILlmService
{
    private int _calls;

    public ConcurrentQueue<List<string>> Conversations { get; } = new();

    public int Calls => Volatile.Read(ref _calls);

    public string Name => "scripted";

    public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        Conversations.Enqueue([.. request.Conversation.History.Messages.Select(m => $"{m.Role}:{m.Content}")]);
        return script(request, cancellationToken);
    }

    public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public int EstimateTokenCount(string text) => text.Length / 4;

    public int GetMaxContextTokens(string? model = null) => 32768;

    public static LlmResult Text(string content) =>
        LlmResult.Success([new LlmResponse { Content = content, FinishReason = FinishReason.Stop }]);

    public static LlmResult ToolCalls(params (string Name, string Arguments)[] calls) =>
        LlmResult.Success([new LlmResponse
        {
            Content = "",
            FinishReason = FinishReason.ToolCalls,
            ToolCalls = [.. calls.Select(c => new ToolCall { Id = "c-" + Guid.NewGuid().ToString("N")[..6], Name = c.Name, Arguments = c.Arguments })]
        }]);
}
