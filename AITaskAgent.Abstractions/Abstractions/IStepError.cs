namespace AITaskAgent.Core.Abstractions
{
    /// <summary>Error carried by a failed step result.</summary>
    public interface IStepError
    {
        /// <summary>Human-readable description of the failure.</summary>
        string Message { get; init; }
        /// <summary>Exception that caused the failure, or <c>null</c> when the step reported an error without one. The retry middleware does not retry an error that carries an exception.</summary>
        Exception? OriginalException { get; init; }

    }
}

