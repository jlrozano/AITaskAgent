using Microsoft.Extensions.Logging;

namespace AITaskAgent.Configuration;

/// <summary>
/// Observability configuration options.
/// </summary>
public sealed class ObservabilityOptions
{
    /// <summary>Default of <see cref="MaxContentChars"/>.</summary>
    public const int DefaultMaxContentChars = 8192;

    /// <summary>Log level for EventChannel events.</summary>
    public LogLevel EventLogLevel { get; init; } = LogLevel.Debug;

    /// <summary>
    /// Event-to-span bridge (<c>AITaskAgent:Observability:EventTelemetry</c>). Off by default; see
    /// <see cref="EventTelemetryOptions"/>.
    /// </summary>
    public EventTelemetryOptions EventTelemetry { get; init; } = new();

    /// <summary>Event channel buffer capacity per subscriber. Default: 1000.</summary>
    public int EventChannelCapacity { get; init; } = 1000;

    /// <summary>
    /// Whether the framework records its metrics on the <c>AITaskAgent.Pipeline</c> meter. Applied process-wide by
    /// <c>UseAITaskAgentCore</c> (<c>Telemetry.MetricsEnabled</c>).
    /// </summary>
    public bool EnableMetrics { get; init; } = true;

    /// <summary>
    /// Whether the framework creates its spans on the <c>AITaskAgent</c> ActivitySource. Applied process-wide by
    /// <c>UseAITaskAgentCore</c> (<c>Telemetry.TracingEnabled</c>).
    /// </summary>
    public bool EnableTracing { get; init; } = true;

    /// <summary>
    /// Whether the framework's own spans carry content: the messages and the answer of <c>LLM.Invoke</c>, the arguments and
    /// result of <c>Tool.&lt;name&gt;</c>, the task, questions and answers of <c>Agent.&lt;name&gt;</c>. Default false, because
    /// that data can hold customer data. Independent of <see cref="EventTelemetryOptions.IncludeContent"/>, which is the
    /// event bridge's. Applied process-wide by <c>UseAITaskAgentCore</c> (<c>Telemetry.IncludeContent</c>).
    /// </summary>
    public bool IncludeContent { get; init; }

    /// <summary>Longest content value kept in a tag of those spans, in characters; the rest is cut. Default 8192.</summary>
    public int MaxContentChars { get; init; } = DefaultMaxContentChars;
}
