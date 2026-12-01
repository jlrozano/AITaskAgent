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
    public bool UseSlidingWindow { get; init; } = true;
    public int SlidingWindowMaxTokens { get; init; } = 8192;
    public int MessageMaxTokens { get; init; } = 8192;
    /// <summary>Optional system prompt (prepended to messages).</summary>
    public string? SystemPrompt { get; init; }
    /// <summary>The model name to use.</summary>
    public required string Model { get; init; }
    public ResponseFormatOptions? ResponseFormat { get; init; }
    /// <summary>User identifier for tracking.</summary>
    public string? User { get; init; }
    /// <summary>Available tools for the LLM to call.</summary>
    public IList<ToolDefinition>? Tools { get; init; }
    public string? BaseUrl { get; init; }
    public string? ApiKey { get; init; }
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

