namespace AITaskAgent.Core.Models;

/// <summary>
/// Exception for a failed deterministic validation of a step.
/// </summary>
/// <remarks>
/// Available to step and validator authors; the framework itself does not throw it. A validator that
/// throws makes the step fail without retries.
/// </remarks>
public class StepValidationException : Exception
{
    /// <summary>Name of the step whose validation failed.</summary>
    public string StepName { get; }
    /// <summary>Description of the validation failure.</summary>
    public string ValidationError { get; }

    /// <summary>Creates the exception for a failed validation.</summary>
    /// <param name="stepName">Name of the step whose validation failed.</param>
    /// <param name="validationError">Description of the validation failure.</param>
    public StepValidationException(string stepName, string validationError)
        : base($"Step '{stepName}' failed validation: {validationError}")
    {
        StepName = stepName;
        ValidationError = validationError;
    }

    /// <summary>Creates the exception for a failed validation caused by another exception.</summary>
    /// <param name="stepName">Name of the step whose validation failed.</param>
    /// <param name="validationError">Description of the validation failure.</param>
    /// <param name="innerException">Exception that caused the failure.</param>
    public StepValidationException(string stepName, string validationError, Exception innerException)
        : base($"Step '{stepName}' failed validation: {validationError}", innerException)
    {
        StepName = stepName;
        ValidationError = validationError;
    }
}

