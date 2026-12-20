using AITaskAgent.Core.Abstractions;
using AITaskAgent.LLM.Constants;

namespace AITaskAgent.LLM.Abstractions;

/// <summary>
/// Result of an LLM step, with the metrics of the call.
/// </summary>
public interface ILlmStepResult : IStepResult
{
    /// <summary>
    /// The text of the assistant's answer.
    /// </summary>
    string AssistantMessage { get; set; }
    /// <summary>
    /// Cost of the call in USD, or null when the model's price is not configured.
    /// </summary>
    decimal? CostUsd { get; }
    /// <summary>
    /// Why the model stopped, or null when the provider did not say.
    /// </summary>
    FinishReason? FinishReason { get; }
    /// <summary>
    /// Name of the model that answered, or null.
    /// </summary>
    string? Model { get; }
    /// <summary>
    /// Tokens used by the call, or null when the provider did not report them.
    /// </summary>
    int? TokensUsed { get; }

    /// <summary>
    /// Returns the assistant message. When the step failed, returns the error message; when there is no text, returns defaultMessage.
    /// </summary>
    /// <param name="defaultMessage">Text used when there is no message. Null gives a generic text.</param>
    /// <returns>The message to show.</returns>
    string GetAssistantMessageOrDefault(string? defaultMessage = null);
}

/// <summary>
/// Result of an LLM step whose value has type T.
/// </summary>
/// <typeparam name="T">Type of the parsed value.</typeparam>
public interface ILlmStepResult<T> : ILlmStepResult, IStepResult<T>
{
}
