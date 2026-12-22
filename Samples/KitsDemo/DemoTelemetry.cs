using AITaskAgent.Core;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace KitsDemo;

/// <summary>
/// Opt-in OpenTelemetry export of what the framework emits: set the standard <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> variable
/// (for example <c>http://localhost:4317</c>, the OTLP/gRPC port of the Aspire Dashboard) and the demo sends the framework's
/// traces (<c>AITaskAgent</c>: pipelines, steps, model calls, tools and agents), its metrics (<c>AITaskAgent.Pipeline</c>) and
/// the logs, each on the span it was written in. Without the variable nothing is registered and the host is exactly what it was.
/// </summary>
/// <remarks>
/// Content (answers, prompts, tool arguments and results) stays out of the spans unless
/// <c>AITaskAgent:Observability:IncludeContent</c> is true, and out of the logs above the <c>Trace</c> level. The event bridge
/// (<c>AITaskAgent.Events</c>, one span per event) is off: the spans above already tell the run. Turn it on with
/// <c>AITaskAgent:Observability:EventTelemetry:Enabled</c>; its source is registered here. The exporter is gRPC (the Aspire Dashboard accepts
/// only gRPC); <c>OTEL_EXPORTER_OTLP_PROTOCOL</c>, <c>OTEL_SERVICE_NAME</c> and the other standard variables apply.
/// ASP.NET Core request spans are not added: they would only put an HTTP root above runs that go on in the background.
/// <para>
/// The sampler is <c>AlwaysOn</c> on purpose. The flows start inside the HTTP request that posts the first message, and
/// ASP.NET creates the request's activity whether or not anyone listens to it, but not sampled when nobody does. With the
/// default parent-based sampler every span of the framework below it is dropped (the logs show a trace id and the
/// dashboard shows no trace). Adding <c>AddSource("Microsoft.AspNetCore")</c> would sample the request instead, at the
/// price of a trace for every poll of the client.
/// </para>
/// </remarks>
public static class DemoTelemetry
{
    /// <summary>The standard OpenTelemetry variable that turns the export on.</summary>
    public const string EndpointVariable = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>Service name of the demo in the backend, unless <c>OTEL_SERVICE_NAME</c> says another.</summary>
    public const string ServiceName = "KitsDemo";

    /// <summary>Whether the configuration (environment variables included) asks for the export.</summary>
    public static bool IsRequested(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration[EndpointVariable]);

    /// <summary>Registers the exporters. Call it only when <see cref="IsRequested"/>.</summary>
    public static void Add(IServiceCollection services)
    {
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(ServiceName))
            .WithTracing(tracing => tracing
                .SetSampler(new AlwaysOnSampler())
                .AddSource(AITaskAgentConstants.TelemetryTags.ActivitySourceName)
                .AddSource(AITaskAgentConstants.TelemetryTags.EventsActivitySourceName))
            .WithMetrics(metrics => metrics.AddMeter(AITaskAgentConstants.TelemetryTags.MeterName))
            .WithLogging(configureBuilder: null, configureOptions: options =>
            {
                options.IncludeScopes = true;
                options.IncludeFormattedMessage = true;
            })
            .UseOtlpExporter();
    }
}
