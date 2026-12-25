using AITaskAgent.Configuration;
using AITaskAgent.Core;
using AITaskAgent.Core.Base;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;

namespace AITaskAgent.Observability;

/// <summary>
/// A global subscriber of the <see cref="IEventChannel"/> that turns events into spans on the
/// <see cref="Source"/> (<c>AITaskAgent.Events</c>) ActivitySource, so OpenTelemetry exports them next to the spans the
/// framework creates itself. It uses only <c>System.Diagnostics</c>: the framework references no OpenTelemetry package,
/// the host adds the exporter and <c>AddSource("AITaskAgent.Events")</c>.
/// </summary>
/// <remarks>
/// <para>
/// What becomes a span: every event except the start markers (<c>*.started</c>, <c>*_started</c>, <c>pipeline.resuming</c>:
/// the matching completion event carries the duration), the streaming chunks of <c>llm.response</c> (the final response
/// carries the usage and the cost; with <see cref="EventTelemetryOptions.IncludeContent"/> it also carries the answer, glued back from the chunks) and <see cref="StepProgressEvent"/> (free-form progress, one event per file or line).
/// An event with a <c>Duration</c> becomes a span that ends at the event's timestamp and starts <c>Duration</c> before it:
/// a reconstruction, not a measurement, and it lands under the span that was current when the event was created
/// (<see cref="IProgressEvent.TraceContext"/>), so it nests under its <c>Step.*</c>, <c>Tool.*</c> or <c>LLM.Invoke</c>.
/// </para>
/// <para>
/// Tags come from the event's public properties by name (<c>Success</c>, <c>Duration</c>, <c>ToolName</c>,
/// <c>TokensUsed</c>, <c>CostUsd</c>, <c>Model</c>...), so a custom event with those properties is covered without code.
/// Properties that can hold customer data (<c>Content</c>, <c>SystemPrompt</c>, <c>UserMessage</c>, <c>Display</c>,
/// <c>AdditionalData</c>...) are tagged only with <see cref="EventTelemetryOptions.IncludeContent"/>.
/// </para>
/// <para>
/// Limits: events marked <see cref="IProgressEvent.SuppressFromUser"/> never reach subscribers, so never reach the bridge;
/// a run that has its own channel (<c>ExecuteAsync(..., subscribers: [...])</c>) does not feed the singleton channel the
/// bridge listens to; the handler runs on a background loop and a slow consumer loses the oldest events
/// (<see cref="EventChannel"/>). With no listener on <see cref="Source"/>, or with <see cref="Core.Base.Telemetry.TracingEnabled"/>
/// false (<c>AITaskAgent:Observability:EnableTracing</c>), the handler returns before touching the event.
/// </para>
/// </remarks>
public sealed class EventTelemetryBridge : IDisposable
{
    /// <summary>Event type of the pipeline's "resuming" marker, a start marker with no duration of its own.</summary>
    private const string ResumingEventType = "pipeline.resuming";

    /// <summary>Message of the <c>pipeline.completed</c> of a run that stopped to wait for input: not a failure.</summary>
    private const string SuspendedMessage = "Suspended awaiting input";

    /// <summary>Tag of the model's answer (the <c>Content</c> binding of <c>llm.response</c>).</summary>
    private const string LlmContentTag = "llm.content";

    /// <summary>The ActivitySource the bridge's spans are created on (<c>AITaskAgent.Events</c>).</summary>
    public static readonly ActivitySource Source = new(
        AITaskAgentConstants.TelemetryTags.EventsActivitySourceName,
        AITaskAgentConstants.TelemetryTags.ActivitySourceVersion);

    private static readonly ConcurrentDictionary<Type, EventShape> Shapes = new();

    private readonly ILogger _logger;
    private readonly bool _includeContent;
    private readonly int _maxContentChars;
    private readonly IDisposable _subscription;

    // Null with content off: nothing is stored and the chunk path costs one null check.
    private readonly StreamedContentAssembler? _streams;

    /// <summary>Subscribes to <paramref name="channel"/> (all events, whatever their correlation id).</summary>
    /// <param name="channel">The channel to listen to; the singleton one in a host.</param>
    /// <param name="options">What the spans carry; read once, later changes have no effect. Null: the defaults.</param>
    /// <param name="logger">Receives the failures of the handler (at debug level: telemetry never breaks a run).</param>
    public EventTelemetryBridge(IEventChannel channel, EventTelemetryOptions? options = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _logger = logger ?? NullLogger.Instance;
        _includeContent = options?.IncludeContent ?? false;
        _maxContentChars = options is { MaxContentChars: > 0 } ? options.MaxContentChars : EventTelemetryOptions.DefaultMaxContentChars;
        _streams = _includeContent ? new StreamedContentAssembler(_maxContentChars) : null;
        _subscription = channel.Subscribe(HandleAsync);
    }

    /// <summary>Unsubscribes from the channel and drops the text of the answers still being streamed.</summary>
    public void Dispose()
    {
        _subscription.Dispose();
        _streams?.Clear();
    }

    /// <summary>Calls whose streamed answer is being assembled (always 0 without <see cref="EventTelemetryOptions.IncludeContent"/>).</summary>
    internal int PendingStreams => _streams?.Count ?? 0;

    private Task HandleAsync(IProgressEvent evt, CancellationToken cancellationToken)
    {
        try
        {
            Emit(evt);
        }
        catch (Exception ex)
        {
            // The channel would log this as an error on every event; telemetry must not make noise of its own.
            _logger.LogDebug(ex, "Event telemetry failed for {EventType}", evt.EventType);
        }

        return Task.CompletedTask;
    }

    private void Emit(IProgressEvent evt)
    {
        // The cheap exits first: nobody listens (the usual case in a host without OpenTelemetry), or tracing is off.
        if (!Telemetry.TracingEnabled || !Source.HasListeners())
        {
            return;
        }

        string type = evt.EventType;
        if (IsStartMarker(type) || evt is StepProgressEvent)
        {
            return;
        }

        EventShape shape = Shapes.GetOrAdd(evt.GetType(), EventShape.Build);
        string? streamedAnswer = null;
        if (type == AITaskAgentConstants.EventTypes.LlmResponse)
        {
            if (shape.IsStreamingChunk(evt))
            {
                // A chunk makes no span; with content on, its text is kept to be put on the final response's span.
                // Thinking chunks stay out: the reasoning is not the answer, and nobody asked to export it.
                if (_streams is not null && !shape.IsThinking(evt))
                {
                    _streams.Append(evt.CorrelationId ?? string.Empty, shape.StreamKey(evt), shape.ChoiceIndexOf(evt), shape.ContentOf(evt));
                }

                return;
            }

            // The final response ends the call: its entry goes whether or not it is used.
            streamedAnswer = _streams?.Take(evt.CorrelationId ?? string.Empty, shape.StreamKey(evt), shape.ChoiceIndexOf(evt));
        }
        else if (type == AITaskAgentConstants.EventTypes.PipelineCompleted)
        {
            // Calls of this run that never got a final event (cancelled, failed) must not stay in memory.
            _streams?.RemoveCorrelation(evt.CorrelationId ?? string.Empty);
        }

        TimeSpan duration = shape.DurationOf(evt);
        DateTimeOffset end = evt.Timestamp;
        DateTimeOffset start = duration > TimeSpan.Zero ? end - duration : end;

        using Activity? span = Source.StartActivity(
            $"Event.{type}", ActivityKind.Internal, evt.TraceContext ?? default, tags: null, links: null, startTime: start);
        if (span is null)
        {
            return;
        }

        // Stop() would stamp "now", which for a reconstructed span is the moment the handler happened to run.
        span.SetEndTime(end.UtcDateTime);

        if (!span.IsAllDataRequested)
        {
            return;
        }

        span.SetTag(AITaskAgentConstants.TelemetryTags.EventType, type);
        span.SetTag(AITaskAgentConstants.TelemetryTags.StepName, evt.StepName);
        span.SetTag(AITaskAgentConstants.TelemetryTags.CorrelationId, evt.CorrelationId);
        span.SetTag(AITaskAgentConstants.TelemetryTags.EventSchemaVersion, evt.SchemaVersion);

        foreach (Binding binding in shape.Bindings)
        {
            if (binding.Sensitive && !_includeContent)
            {
                continue;
            }

            object? tag = ToTag(binding.Read(evt), binding.Sensitive ? _maxContentChars : NonSensitiveMaxChars);
            if (tag is not null)
            {
                span.SetTag(binding.Tag, tag);
            }
        }

        // The answer of a streamed call travels in the chunks; the final event has none of its own. Never overwrite one it has.
        if (streamedAnswer is not null && string.IsNullOrEmpty(shape.ContentOf(evt)))
        {
            span.SetTag(LlmContentTag, streamedAnswer);
        }

        string? failure = shape.FailureOf(evt, type);
        if (failure is not null)
        {
            span.SetStatus(ActivityStatusCode.Error, failure);
        }
    }

    private static bool IsStartMarker(string type) =>
        type.EndsWith(".started", StringComparison.Ordinal)
        || type.EndsWith("_started", StringComparison.Ordinal)
        || type == ResumingEventType;

    // A defensive cap for the tags that are not content (paths, names): they are short unless something is wrong.
    private const int NonSensitiveMaxChars = 512;

    private static object? ToTag(object? value, int maxChars)
    {
        switch (value)
        {
            case null:
                return null;
            case string text:
                return Clip(text, maxChars);
            case bool or int or long or short or byte or double or float:
                return value;
            case decimal money:
                return (double)money;
            case TimeSpan span:
                return span.TotalMilliseconds;
            case Enum:
                return value.ToString();
            case IEnumerable<string> names:
                return names.Select(n => Clip(n, NonSensitiveMaxChars)).ToArray();
            case IEnumerable and not string:
                return Clip(Serialize(value), maxChars);
            default:
                return Clip(Convert.ToString(value, CultureInfo.InvariantCulture), maxChars);
        }
    }

    private static string? Clip(string? text, int maxChars) =>
        text is null || text.Length <= maxChars ? text : string.Concat(text.AsSpan(0, maxChars), "...");

    private static string Serialize(object value)
    {
        try
        {
            return JsonConvert.SerializeObject(value, new JsonSerializerSettings
            {
                ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
                // Never let a hostile or half-built object graph stall the handler.
                MaxDepth = 8,
                Error = (_, args) => args.ErrorContext.Handled = true
            });
        }
        catch (Exception)
        {
            return "<unserializable>";
        }
    }

    /// <summary>One event property exposed as a tag.</summary>
    private sealed record Binding(string Tag, bool Sensitive, PropertyInfo Property)
    {
        public object? Read(object evt) => Property.GetValue(evt);
    }

    /// <summary>
    /// Which tags an event type has, found once per type by property name. Public properties named like the ones the
    /// framework's events use are bound; everything else on the event is ignored.
    /// </summary>
    private sealed class EventShape
    {
        // Property name -> (tag, can hold customer data). Keep the content ones in sync with EventTelemetryOptions.IncludeContent.
        private static readonly Dictionary<string, (string Tag, bool Sensitive)> Known = new(StringComparer.Ordinal)
        {
            ["Success"] = ("event.success", false),
            ["IsValid"] = ("validation.is_valid", false),
            ["ValidationType"] = ("validation.type", false),
            ["AttemptNumber"] = ("step.attempt", false),
            ["StepPath"] = ("step.path", false),
            ["TargetStepPath"] = ("step.target_path", false),
            ["PipelineName"] = ("pipeline.name", false),
            ["TotalSteps"] = (AITaskAgentConstants.TelemetryTags.PipelineStepCount, false),
            ["ToolName"] = (AITaskAgentConstants.TelemetryTags.ToolName, false),
            ["TagName"] = ("tag.name", false),
            ["BranchName"] = ("branch.name", false),
            ["BranchId"] = ("branch.id", false),
            ["LoopName"] = ("loop.name", false),
            ["IterationsCompleted"] = ("loop.iterations", false),
            ["MaxIterations"] = ("loop.max_iterations", false),
            ["SelectedRoute"] = ("routing.selected_route", false),
            ["RoutingReason"] = ("routing.reason", false),
            ["ConfiguredTimeout"] = ("step.timeout_ms", false),
            ["Timeout"] = ("event.timeout_ms", false),
            ["Model"] = (AITaskAgentConstants.TelemetryTags.LlmModel, false),
            ["Provider"] = (AITaskAgentConstants.TelemetryTags.LlmProvider, false),
            ["TokensUsed"] = (AITaskAgentConstants.TelemetryTags.TokensUsed, false),
            ["PromptTokens"] = ("llm.prompt_tokens", false),
            ["CompletionTokens"] = ("llm.completion_tokens", false),
            ["CachedPromptTokens"] = ("llm.cached_prompt_tokens", false),
            ["CostUsd"] = ("llm.cost_usd", false),
            ["FinishReason"] = ("llm.finish_reason", false),
            ["HistoryMessages"] = ("llm.history_messages", false),
            ["Tools"] = ("llm.tools", false),
            ["AgentName"] = ("agent.name", false),
            ["ProcessId"] = ("agent.process_id", false),
            ["PlanId"] = ("agent.plan_id", false),
            ["PlanStepId"] = ("agent.plan_step_id", false),
            ["Status"] = ("event.status", false),
            ["QuestionId"] = ("question.id", false),
            ["CommandId"] = ("command.id", false),
            ["Command"] = ("command.name", false),
            ["Code"] = ("command.code", false),

            ["Content"] = (LlmContentTag, true),
            ["SystemPrompt"] = ("llm.system_prompt", true),
            ["UserMessage"] = ("llm.user_message", true),
            ["Display"] = ("event.display", true),
            ["AdditionalData"] = ("event.data", true),
            ["ValidationError"] = ("validation.error", true),
            ["Question"] = ("event.question", true),
            ["Answer"] = ("event.answer", true),
            ["Arguments"] = ("command.arguments", true),
            ["Message"] = ("event.message", true),
            ["Task"] = ("agent.task", true),
        };

        private readonly PropertyInfo? _duration;
        private readonly PropertyInfo? _success;
        private readonly PropertyInfo? _isValid;
        private readonly PropertyInfo? _errorMessage;
        private readonly PropertyInfo? _finishReason;
        private readonly PropertyInfo? _content;
        private readonly PropertyInfo? _isThinking;
        private readonly PropertyInfo? _choiceIndex;
        private readonly PropertyInfo? _stepPath;

        private EventShape(Binding[] bindings, Type type)
        {
            Bindings = bindings;
            _duration = TimeSpanProperty(type, "Duration");
            _success = BoolProperty(type, "Success");
            _isValid = BoolProperty(type, "IsValid");
            _errorMessage = type.GetProperty("ErrorMessage", BindingFlags.Public | BindingFlags.Instance);
            _finishReason = type.GetProperty("FinishReason", BindingFlags.Public | BindingFlags.Instance);
            _content = type.GetProperty("Content", BindingFlags.Public | BindingFlags.Instance);
            _isThinking = BoolProperty(type, "IsThinking");
            _choiceIndex = type.GetProperty("ChoiceIndex", BindingFlags.Public | BindingFlags.Instance) is { } c && c.PropertyType == typeof(int) ? c : null;
            _stepPath = type.GetProperty("StepPath", BindingFlags.Public | BindingFlags.Instance);
        }

        public Binding[] Bindings { get; }

        public static EventShape Build(Type type)
        {
            List<Binding> bindings = [];
            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length == 0
                    && property.CanRead
                    && Known.TryGetValue(property.Name, out (string Tag, bool Sensitive) known))
                {
                    bindings.Add(new Binding(known.Tag, known.Sensitive, property));
                }
            }

            return new EventShape([.. bindings], type);
        }

        /// <summary>A <c>llm.response</c> chunk: <c>FinishReason</c> is <c>Streaming</c> (the final response has another value).</summary>
        public bool IsStreamingChunk(IProgressEvent evt) =>
            _finishReason?.GetValue(evt)?.ToString() == "Streaming";

        public string? ContentOf(IProgressEvent evt) => _content?.GetValue(evt) as string;

        public bool IsThinking(IProgressEvent evt) => _isThinking?.GetValue(evt) is true;

        public int ChoiceIndexOf(IProgressEvent evt) => _choiceIndex?.GetValue(evt) is int index ? index : 0;

        /// <summary>What tells two calls of a run apart: the step execution's path, or the step name when the sender set no path.</summary>
        public string StreamKey(IProgressEvent evt) =>
            _stepPath?.GetValue(evt) as string is { Length: > 0 } path ? path : evt.StepName;

        public TimeSpan DurationOf(IProgressEvent evt) =>
            _duration?.GetValue(evt) is TimeSpan duration && duration > TimeSpan.Zero ? duration : TimeSpan.Zero;

        /// <summary>The error description when the event reports a failure, or null.</summary>
        public string? FailureOf(IProgressEvent evt, string type)
        {
            string? message = _errorMessage?.GetValue(evt) as string;

            if (type == "step.timeout")
            {
                return "Step timed out";
            }

            if (_isValid?.GetValue(evt) is false)
            {
                return "Validation failed";
            }

            if (_success?.GetValue(evt) is false)
            {
                // A suspended run completes with Success = false: it waits for input, it did not fail.
                return message == SuspendedMessage ? null : Clip(message, NonSensitiveMaxChars) ?? "Failed";
            }

            return null;
        }

        private static PropertyInfo? TimeSpanProperty(Type type, string name) =>
            type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is { } p && p.PropertyType == typeof(TimeSpan) ? p : null;

        private static PropertyInfo? BoolProperty(Type type, string name) =>
            type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is { } p && p.PropertyType == typeof(bool) ? p : null;
    }
}
