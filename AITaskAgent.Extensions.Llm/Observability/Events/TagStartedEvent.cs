namespace AITaskAgent.Observability.Events;

/// <summary>
/// Event emitted by the tag scanner when it recognizes the opening tag of a registered handler, before the body has
/// arrived (for streamed and non-streamed responses alike); the handler has not run yet.
/// </summary>
public sealed record TagStartedEvent : ProgressEventBase
{
    /// <inheritdoc />
    public override string EventType => AITaskAgent.Core.AITaskAgentConstants.EventTypes.TagStarted;

    /// <summary>Name of the tag being executed (e.g., "write_file").</summary>
    public required string TagName { get; init; }

    /// <summary>Tag attributes parsed from the opening tag.</summary>
    public Dictionary<string, string>? Attributes { get; init; }

    /// <summary>Additional data; the framework's tag scanner does not set it (handlers have no hook on this event).</summary>
    public Dictionary<string, object>? AdditionalData { get; init; }
}
