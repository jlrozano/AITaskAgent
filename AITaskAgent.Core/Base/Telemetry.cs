using System.Diagnostics;

namespace AITaskAgent.Core.Base;

/// <summary>
/// Centralized ActivitySource for OpenTelemetry distributed tracing.
/// The framework creates its spans through <see cref="StartActivity"/>, which honours <see cref="TracingEnabled"/>.
/// Tag constants are in AITaskAgentConstants.TelemetryTags.
/// </summary>
public static class Telemetry
{
    private static volatile bool _tracingEnabled = true;
    private static volatile bool _metricsEnabled = true;

    /// <summary>
    /// The ActivitySource for creating spans.
    /// </summary>
    public static readonly ActivitySource Source = new(
        AITaskAgentConstants.TelemetryTags.ActivitySourceName,
        AITaskAgentConstants.TelemetryTags.ActivitySourceVersion);

    /// <summary>
    /// Whether the framework creates spans (default true). Process-wide, like <see cref="Source"/>: set from
    /// <c>AITaskAgent:Observability:EnableTracing</c> by <c>UseAITaskAgentCore</c>, or directly by a host without DI.
    /// Spans a host creates itself on <see cref="Source"/> are not affected.
    /// </summary>
    public static bool TracingEnabled
    {
        get => _tracingEnabled;
        set => _tracingEnabled = value;
    }

    /// <summary>
    /// Whether the framework records its metrics on the <c>AITaskAgent.Pipeline</c> meter (default true).
    /// Process-wide: set from <c>AITaskAgent:Observability:EnableMetrics</c> by <c>UseAITaskAgentCore</c>, or directly
    /// by a host without DI.
    /// </summary>
    public static bool MetricsEnabled
    {
        get => _metricsEnabled;
        set => _metricsEnabled = value;
    }

    /// <summary>
    /// Starts a span on <see cref="Source"/>, or returns null when <see cref="TracingEnabled"/> is false (or nobody
    /// listens, as <see cref="ActivitySource.StartActivity(string, ActivityKind)"/> does).
    /// </summary>
    public static Activity? StartActivity(string name, ActivityKind kind = ActivityKind.Internal) =>
        _tracingEnabled ? Source.StartActivity(name, kind) : null;
}
