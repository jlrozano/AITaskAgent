namespace AITaskAgent.Configuration;

/// <summary>
/// Options of the event bridge (<c>AITaskAgent:Observability:EventTelemetry</c>): the subscriber that turns the events of
/// the <c>IEventChannel</c> into spans on the <c>AITaskAgent.Events</c> ActivitySource, so an OpenTelemetry pipeline can
/// export them next to the framework's own spans.
/// </summary>
public sealed class EventTelemetryOptions
{
    /// <summary>Default of <see cref="MaxContentChars"/>.</summary>
    public const int DefaultMaxContentChars = 2048;

    /// <summary>
    /// Whether the bridge runs. Default false: a host opts in (config key, or <c>AddAITaskAgentEventTelemetry()</c>).
    /// Started in <c>UseAITaskAgentCore</c> (so <c>UseAITaskAgent</c>), like the other singletons.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Whether spans carry content: the model's answer, system prompt and user message, the display text, the
    /// parameters and result of a tool call, validation and question text. Default false, because that data can hold
    /// customer data and a trace backend is rarely governed like the application database.
    /// </summary>
    public bool IncludeContent { get; set; }

    /// <summary>
    /// Longest content value kept in a tag, in characters; the rest is cut and marked with an ellipsis. Only matters with
    /// <see cref="IncludeContent"/>. Default 2048.
    /// </summary>
    public int MaxContentChars { get; set; } = DefaultMaxContentChars;
}
