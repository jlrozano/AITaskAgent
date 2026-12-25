namespace AITaskAgent.Observability.Events;

/// <summary>
/// Event emitted by the retry middleware when a step result fails validation (it is not emitted for a result that passes).
/// </summary>
public sealed record StepValidationEvent : ProgressEventBase
{
    /// <inheritdoc />
    public override string EventType => AITaskAgent.Core.AITaskAgentConstants.EventTypes.StepValidation;

    /// <summary>Whether the validation passed.</summary>
    public bool IsValid { get; init; }

    /// <summary>Path of the step within the pipeline, when known.</summary>
    public string? StepPath { get; init; }

    /// <summary>Error message if validation failed.</summary>
    public string? ValidationError { get; init; }

    /// <summary>
    /// Type of validation: "structural" (<c>IStepResult.ValidateAsync</c>, which runs the result validators) or "semantic"
    /// (<c>IStep.ValidateAsync</c>, the step validators).
    /// </summary>
    public string ValidationType { get; init; } = AITaskAgent.Core.AITaskAgentConstants.ValidationTypes.Structural;

    /// <summary>Current attempt number when validation occurred.</summary>
    public int AttemptNumber { get; init; } = 1;
}
