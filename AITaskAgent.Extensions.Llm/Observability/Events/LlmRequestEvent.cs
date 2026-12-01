using Microsoft.Extensions.Logging;

namespace AITaskAgent.Observability.Events;

/// <summary>
/// Event emitted once per step invocation, right after the LLM step has rendered what it is going to send to the model
/// (system prompt and user message), before the first call. It is what a UI shows as «what this step sends».
/// </summary>
/// <remarks>
/// It carries the real prompts, which can hold customer data: the framework only emits it, a consumer decides whether to forward it.
/// Each text is cut to <see cref="MaxTextChars"/> characters (<see cref="Truncated"/> says so).
/// </remarks>
public sealed record LlmRequestEvent : ProgressEventBase
{
    /// <summary>Longest text (characters) kept for the system prompt and for the user message.</summary>
    public const int MaxTextChars = 16384;

    /// <inheritdoc />
    public override string EventType => AITaskAgent.Core.AITaskAgentConstants.EventTypes.LlmRequest;

    /// <summary>System prompt as sent (templates already resolved); null when the step has none.</summary>
    public string? SystemPrompt { get; init; }

    /// <summary>User message as sent (templates already resolved).</summary>
    public string? UserMessage { get; init; }

    /// <summary>Model the step calls.</summary>
    public string? Model { get; init; }

    /// <summary>Names of the tools offered to the model.</summary>
    public IReadOnlyList<string> Tools { get; init; } = [];

    /// <summary>Messages already in the conversation, the user message included.</summary>
    public int HistoryMessages { get; init; }

    /// <summary>True when <see cref="SystemPrompt"/> or <see cref="UserMessage"/> was cut to <see cref="MaxTextChars"/>.</summary>
    public bool Truncated { get; init; }

    /// <summary>Cuts a text to <see cref="MaxTextChars"/>; <paramref name="truncated"/> becomes true when it did.</summary>
    public static string? Clip(string? text, ref bool truncated)
    {
        if (text is null || text.Length <= MaxTextChars)
            return text;
        truncated = true;
        return text[..MaxTextChars];
    }

    /// <inheritdoc />
    /// <remarks>Does not log the prompts (they can hold customer data): only sizes.</remarks>
    public override void WriteLog(ILogger logger, LogLevel level) =>
        logger.Log(level,
            "{EventType} from {StepName} | CorrelationId: {CorrelationId} | Model: {Model} | System: {SystemChars} chars | User: {UserChars} chars | Tools: {Tools}",
            EventType, StepName, CorrelationId, Model, SystemPrompt?.Length ?? 0, UserMessage?.Length ?? 0, Tools.Count);
}
