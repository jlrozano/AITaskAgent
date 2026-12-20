
using AITaskAgent.Core.Abstractions;

namespace AITaskAgent.Observability.Events
{
    /// <summary>Contract of the event raised when a step completes; lets a step's <c>IEnrichable</c> hook return an enriched event in place of the base one.</summary>
    public interface IStepCompletedEvent : IProgressEvent
    {
        /// <summary>Extra data a step adds to the event (tokens, cost and the like). Empty by default.</summary>
        Dictionary<string, object?> AdditionalData => [];
        /// <summary>How long the step ran.</summary>
        TimeSpan Duration { get; init; }
        /// <summary>Error message when the step failed; otherwise <c>null</c>.</summary>
        string? ErrorMessage { get; init; }

        /// <summary>Result the step produced, when available.</summary>
        IStepResult? StepResult { get; init; }

    }
}
