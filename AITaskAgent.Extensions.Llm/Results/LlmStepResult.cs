using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Constants;

namespace AITaskAgent.LLM.Results;

/// <summary>
/// Result of an LLM step, with the metrics of the call.
/// </summary>
/// <param name="step">The step that produced the result.</param>
public class LlmStepResult(IStep step) : StepResult(step), ILlmStepResult
{
    private string? _assistantMessage;
    /// <inheritdoc />
    public decimal? CostUsd { get; internal set; }
    /// <inheritdoc />
    public FinishReason? FinishReason { get; internal set; }
    /// <inheritdoc />
    public string? Model { get; internal set; }
    /// <inheritdoc />
    public int? TokensUsed { get; internal set; }
    /// <summary>
    /// The text of the assistant's answer. Read through <see cref="GetAssistantMessageOrDefault"/>: the error message when
    /// the result has an error, else the text set (or the value as text), else a generic text when there is none.
    /// </summary>
    public string AssistantMessage { get => GetAssistantMessageOrDefault(); set => _assistantMessage = value; }
    /// <summary>
    /// Reasoning text the model returned with the answer, when the provider reports it.
    /// </summary>
    public string? Reasoning { get; internal set; }

    /// <summary>
    /// Not null when the tool loop was cut by the step rather than ended by the model (see
    /// <see cref="AITaskAgent.LLM.Models.LlmResponse.ToolLoopStopMessage"/>): the result is the cut-off turn, not an answer
    /// the model chose to give.
    /// </summary>
    public string? ToolLoopStopMessage { get; internal set; }

    /// <inheritdoc />
    public string GetAssistantMessageOrDefault(string? defaultMessage = null)
    {
        string? stringValue = _assistantMessage ?? ((IStepResult)this).Value?.ToString();
        return Error != null ? Error.Message : string.IsNullOrEmpty(stringValue) ? defaultMessage ?? "Action executed successfully" : stringValue;
    }
}


/// <summary>
/// Base class for results from LLM steps, includes metrics.
/// </summary>
public class LlmStepResult<T>(IStep step) : LlmStepResult(step), ILlmStepResult<T>
{
    /// <summary>
    /// Typed value of the step. It hides the base <c>Value</c>.
    /// </summary>
    new public T? Value { get => (T?)base.Value; internal protected set => base.Value = value; }
}


