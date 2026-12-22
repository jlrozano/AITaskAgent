using AITaskAgent.Configuration;
using System.Diagnostics;

namespace AITaskAgent.Core.Base;

/// <summary>
/// Centralized ActivitySource for OpenTelemetry distributed tracing.
/// The framework creates its spans through <see cref="StartActivity(string, ActivityKind)"/>, which honours <see cref="TracingEnabled"/>.
/// Tag constants are in AITaskAgentConstants.TelemetryTags.
/// </summary>
public static class Telemetry
{
    private static volatile bool _tracingEnabled = true;
    private static volatile bool _metricsEnabled = true;
    private static volatile bool _includeContent;
    private static volatile int _maxContentChars = ObservabilityOptions.DefaultMaxContentChars;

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

    /// <summary>
    /// As <see cref="StartActivity(string, ActivityKind)"/>, under <paramref name="parent"/> instead of the current span:
    /// for work that starts on a thread that belongs to something else (a request that answers a question of a flow).
    /// A default <paramref name="parent"/> means the current span.
    /// </summary>
    public static Activity? StartActivity(string name, ActivityKind kind, ActivityContext parent, IEnumerable<ActivityLink>? links = null) =>
        _tracingEnabled ? Source.StartActivity(name, kind, parent, tags: null, links: links) : null;

    /// <summary>The current span when the framework created it; null when it is the host's (its HTTP request, say) or there is none.</summary>
    public static Activity? Current => Activity.Current is { } current && ReferenceEquals(current.Source, Source) ? current : null;

    /// <summary>
    /// Whether the framework's own spans carry content: prompts, answers, tool arguments and results, questions (default
    /// false). Process-wide: set from <c>AITaskAgent:Observability:IncludeContent</c> by <c>UseAITaskAgentCore</c>, or
    /// directly by a host without DI.
    /// </summary>
    public static bool IncludeContent
    {
        get => _includeContent;
        set => _includeContent = value;
    }

    /// <summary>Longest content value kept in a tag; set like <see cref="IncludeContent"/>. Zero or less means the default.</summary>
    public static int MaxContentChars
    {
        get => _maxContentChars;
        set => _maxContentChars = value > 0 ? value : ObservabilityOptions.DefaultMaxContentChars;
    }

    /// <summary>Whether content should be put on <paramref name="activity"/>: check it before building an expensive text.</summary>
    public static bool WantsContent(Activity? activity) => _includeContent && activity is { IsAllDataRequested: true };

    /// <summary>
    /// Tags <paramref name="activity"/> with a content text, cut to <see cref="MaxContentChars"/>; nothing without
    /// <see cref="IncludeContent"/>. With <paramref name="keepEnd"/> the start is what is cut (a conversation, whose last
    /// messages matter most).
    /// </summary>
    public static void SetContent(Activity? activity, string tag, string? text, bool keepEnd = false)
    {
        if (WantsContent(activity) && !string.IsNullOrEmpty(text))
        {
            activity!.SetTag(tag, Clip(text, keepEnd));
        }
    }

    /// <summary>Marks <paramref name="activity"/> as failed: error status with the message, and the exception's type as <c>error.type</c>.</summary>
    public static void SetError(Activity? activity, Exception? error, string? message = null)
    {
        activity?.SetStatus(ActivityStatusCode.Error, message ?? error?.Message);
        activity?.SetTag(AITaskAgentConstants.TelemetryTags.ErrorType, error?.GetType().FullName);
    }

    /// <summary>
    /// Adds a span event (a point in time inside the span) to <paramref name="activity"/>. <paramref name="content"/>
    /// goes in the <c>content</c> tag, only with <see cref="IncludeContent"/>.
    /// </summary>
    public static void AddEvent(Activity? activity, string name, ActivityTagsCollection tags, string? content = null)
    {
        if (activity is not { IsAllDataRequested: true })
        {
            return;
        }

        if (_includeContent && !string.IsNullOrEmpty(content))
        {
            tags["content"] = Clip(content, keepEnd: false);
        }

        activity.AddEvent(new ActivityEvent(name, tags: tags));
    }

    private static string Clip(string text, bool keepEnd)
    {
        int max = _maxContentChars;
        return text.Length <= max ? text
            : keepEnd ? string.Concat("...", text.AsSpan(text.Length - max))
            : string.Concat(text.AsSpan(0, max), "...");
    }
}
