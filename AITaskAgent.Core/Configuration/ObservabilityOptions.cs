using Microsoft.Extensions.Logging;

namespace AITaskAgent.Configuration;

/// <summary>
/// Observability configuration options.
/// </summary>
public sealed class ObservabilityOptions
{
    /// <summary>Log level for EventChannel events.</summary>
    public LogLevel EventLogLevel { get; init; } = LogLevel.Debug;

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
}
