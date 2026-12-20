namespace AITaskAgent.Core.Models;

/// <summary>
/// Exception thrown when a deterministic validation step fails.
/// </summary>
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

