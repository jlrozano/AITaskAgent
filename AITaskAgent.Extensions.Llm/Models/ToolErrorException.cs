namespace AITaskAgent.LLM.Models;

/// <summary>
/// An expected failure of a tool (the remote answered 404, an argument was refused): its message goes back to the model
/// as the call's error, as with any exception, but <see cref="Tools.Base.LlmTool"/> logs it as one warning without a
/// stack trace instead of an error. Throw it, or derive from it, for failures the tool foresees; anything else is
/// logged as an error with its stack.
/// </summary>
/// <param name="message">What failed, for the model.</param>
/// <param name="innerException">The cause, if any.</param>
public class ToolErrorException(string message, Exception? innerException = null) : Exception(message, innerException);
