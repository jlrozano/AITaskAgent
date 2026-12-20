using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Support;
using System.Text;

namespace AITaskAgent.LLM.Models;

/// <summary>
/// Request to an LLM service using provider-agnostic types.
/// </summary>
public sealed record LlmRequest : LlmInferenceSettings
{
    /// <summary>The conversation messages.</summary>
    public required ConversationContext Conversation { get; init; }
    /// <summary>
    /// True to trim the conversation to <c>SlidingWindowMaxTokens</c> before the call. True by default.
    /// </summary>
    public bool UseSlidingWindow { get; init; } = true;
    /// <summary>
    /// Token budget of the sliding window. 8192 by default.
    /// </summary>
    public int SlidingWindowMaxTokens { get; init; } = 8192;
    /// <summary>
    /// Intended token limit of a single message. 8192 by default. Nothing in the framework or in the bundled providers reads
    /// it: setting it has no effect unless a custom <c>ILlmService</c> uses it.
    /// </summary>
    public int MessageMaxTokens { get; init; } = 8192;
    /// <summary>Optional system prompt (prepended to messages).</summary>
    public string? SystemPrompt { get; init; }
    /// <summary>The model name to use.</summary>
    public required string Model { get; init; }
    /// <summary>
    /// Output format requested from the model. Null leaves the provider's default.
    /// </summary>
    public ResponseFormatOptions? ResponseFormat { get; init; }
    /// <summary>User identifier for tracking.</summary>
    public string? User { get; init; }
    /// <summary>Available tools for the LLM to call.</summary>
    public IList<ToolDefinition>? Tools { get; init; }
    /// <summary>
    /// Base URL of the provider's API for this request.
    /// </summary>
    public string? BaseUrl { get; init; }
    /// <summary>
    /// API key for this request.
    /// </summary>
    public string? ApiKey { get; init; }
    /// <summary>
    /// API version for this request, when the provider uses one.
    /// </summary>
    public string? ApiVersion { get; init; }
    /// <summary>
    /// Creates a shallow copy of this request.
    /// Useful for modifying request properties without mutating the original.
    /// </summary>
    public LlmRequest Copy() => this with { };

    /// <summary>
    /// The record's <c>ToString()</c> members, with <see cref="ApiKey"/> masked: the synthesized one printed the key in
    /// clear, so logging a request (<c>$"{request}"</c>, <c>{Request}</c>) would have leaked it.
    /// </summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        if (base.PrintMembers(builder))
        {
            builder.Append(", ");
        }

        builder.Append("Conversation = ").Append(Conversation)
            .Append(", UseSlidingWindow = ").Append(UseSlidingWindow)
            .Append(", SlidingWindowMaxTokens = ").Append(SlidingWindowMaxTokens)
            .Append(", MessageMaxTokens = ").Append(MessageMaxTokens)
            .Append(", SystemPrompt = ").Append(SystemPrompt)
            .Append(", Model = ").Append(Model)
            .Append(", ResponseFormat = ").Append(ResponseFormat)
            .Append(", User = ").Append(User)
            .Append(", Tools = ").Append(Tools)
            .Append(", BaseUrl = ").Append(BaseUrl)
            .Append(", ApiKey = ").Append(ApiKey == null ? "" : "***")
            .Append(", ApiVersion = ").Append(ApiVersion);
        return true;
    }
}

