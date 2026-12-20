using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.StepResults;

/// <summary>
/// Step result whose value is a text message.
/// </summary>
/// <param name="step">The step that produced the result.</param>
public class InputMessage(IStep step) : StepResult<string>(step)
{


}
