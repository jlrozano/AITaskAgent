using AITaskAgent.Core.Models;

namespace AITaskAgent.LLM.Streaming;

/// <summary>
/// Optional companion of <see cref="ITagHandler"/>: lets a handler tell the tool-loop repeat detector that one of its
/// executions made no progress. By default every executed tag counts as progress (a note, a file write...), which
/// resets the detector's repetition count. A handler whose tag can be repeated without adding anything (the same note
/// written again about the same thing) implements this interface so that the repetition is still caught.
/// </summary>
public interface ITagProgressAware
{
    /// <summary>
    /// Called right before <see cref="ITagHandler.OnCompleteTagAsync"/> with the same arguments, so the handler can
    /// compare the tag with its state as it was before running. Must not throw and must not change state.
    /// </summary>
    /// <returns><c>false</c> when this execution adds nothing new and must not count as progress.</returns>
    bool CountsAsProgress(Dictionary<string, string> attributes, string content, PipelineContext context);
}
