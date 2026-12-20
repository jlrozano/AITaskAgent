using AITaskAgent.Core.Abstractions;

namespace AITaskAgent.Core.StepResults
{
    /// <summary>Result of a step that finished without error; its value is a message.</summary>
    public sealed class SuccessStepResult : StepResult<string>
    {
        /// <summary>Creates a successful result carrying a message.</summary>
        /// <param name="step">Step that produced the result.</param>
        /// <param name="message">Value of the result.</param>
        public SuccessStepResult(IStep step, string message) : base(step)
        {
            Value = message;
        }
    }
}

