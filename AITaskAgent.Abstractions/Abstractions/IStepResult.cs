using AITaskAgent.Core.Models;

namespace AITaskAgent.Core.Abstractions;

/// <summary>
/// Represents the result of a step execution.
/// </summary>
public interface IStepResult
{
    /// <summary>Gets whether this is an error result.</summary>
    bool HasError => Error != null;

    /// <summary>Gets error information if HasError is true.</summary>
    IStepError? Error { get; set; }

    /// <summary>Gets or sets information related to suspension.</summary>
    object? SuspendInfo { get; set; }

    /// <summary>Validates the result content.</summary>
    /// <remarks>
    /// Known limitation: there is no <see cref="CancellationToken"/> parameter, so the result validators this runs (in
    /// <c>StepResult</c>) receive <see cref="CancellationToken.None"/>. Long or I/O-bound checks belong in
    /// <see cref="IStep.ValidateAsync"/>, which receives the step's token.
    /// </remarks>
    Task<(bool IsValid, string? Error)> ValidateAsync(PipelineContext context)
        => Task.FromResult((true, (string?)null));
    /// <summary>Name of the step that produced this result.</summary>
    string StepName { get; }
    /// <summary>Type name of the step that produced this result.</summary>
    string StepType { get; }
    /// <summary>Gets the result value.</summary>
    object? Value { get; }

    /// <summary>
    /// Returns additional steps to execute after this result.
    /// Used by routing steps (IntentionRouter, Switch) to dynamically determine next steps.
    /// <c>StepResult</c> starts with an empty list.
    /// </summary>
    List<IStep> NextSteps { get; }
}

/// <summary>
/// Strongly-typed step result interface.
/// </summary>
/// <typeparam name="T">The type of the result value.</typeparam>
public interface IStepResult<T> : IStepResult
{
    /// <summary>Gets the strongly-typed result value.</summary>
    new T? Value { get; }
}

