namespace AITaskAgent.LLM.Models;

/// <summary>
/// Thrown by a tool to end the step's tool loop: the model keeps asking for something the tool will not give, and
/// another round-trip cannot change that. The message goes to the conversation as the tool's result, the rest of the
/// batch still runs, and the step ends the loop as the repeat detector does - a final candidate carrying the message in
/// <see cref="LlmResponse.ToolLoopStopMessage"/>, with no further LLM call.
/// </summary>
public sealed class ToolLoopStopRequestedException(string message) : Exception(message)
{
    /// <summary>
    /// Whether ending the loop is the tool's normal outcome (for example, it asked a question and the turn waits for the
    /// answer) rather than a sign of a model that keeps asking for something. The step ends the loop the same way; it
    /// only logs an expected stop at debug level instead of as a warning.
    /// </summary>
    public bool IsExpected { get; init; }
}
