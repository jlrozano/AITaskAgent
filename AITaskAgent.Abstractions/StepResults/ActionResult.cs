using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;

namespace AITaskAgent.Core.StepResults
{
    /// <summary>Result of an <c>ActionStep</c>: a message, plus an error when the action failed. Built through the <c>From...</c> factory methods.</summary>
    public class ActionResult : StepResult<string>
    {

        private ActionResult(IStep step, string message, IStepError? error) : base(step)
        {
            Value = message;
            base.Error = error;
        }

        /// <summary>Free-form key/value data a caller may attach to the result. Empty by default; <c>ActionStep</c> does not fill it.</summary>
        public Dictionary<string, object?> Metadata { get; init; } = [];
        /// <summary>Creates a failed result from an exception; the exception is kept as the error's original exception.</summary>
        /// <param name="step">Step that produced the result.</param>
        /// <param name="ex">Exception the action threw.</param>
        /// <param name="message">Value of the result; the exception's message when <c>null</c>.</param>
        /// <returns>A result with an error.</returns>
        public static ActionResult FromExceptionAction(IStep step, Exception ex, string? message = null) => new(step, message ?? ex.Message, new StepError
        {
            Message = ex.Message,

            OriginalException = ex
        });

        /// <summary>Creates a failed result from a message, with no original exception.</summary>
        /// <param name="step">Step that produced the result.</param>
        /// <param name="message">Value of the result and message of its error.</param>
        /// <returns>A result with an error.</returns>
        public static ActionResult FromErrorMessage(IStep step, string message) => new(step, message, new StepError
        {
            Message = message,

        });

        /// <summary>Creates a successful result that carries a message.</summary>
        /// <param name="step">Step that produced the result.</param>
        /// <param name="message">Value of the result.</param>
        /// <returns>A result with no error.</returns>
        public static ActionResult FromSuccessMessage(IStep step, string message) => new(step, message, null);
    }
}

