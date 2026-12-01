using AITaskAgent.CSharp;
using AITaskAgent.Observability;
using AITaskAgent.Script.Steps;
using Microsoft.Extensions.Logging;
using System.Text.Json.Nodes;

namespace WorkflowDesigner.Core.Execution;

/// <summary>
/// The event channel of one run: every event is mapped (<see cref="RunEventMapper"/>) and appended to the run's
/// <see cref="RunEventLog"/> synchronously, in the order the pipeline sends them, so none is lost to a full buffer.
/// Subscriptions (<see cref="Subscribe"/>, <see cref="CreateSubscription"/>) still work, through a framework
/// <see cref="EventChannel"/> inside.
/// </summary>
internal sealed class RunEventChannel(RunEventLog log) : IEventChannel, IAsyncDisposable
{
    private readonly EventChannel _inner = new(new EventChannelOptions { EventLogLevel = LogLevel.None, ChannelCapacity = 1000 });

    public RunEventLog Log { get; } = log;

    public Task SendAsync<TEvent>(TEvent progressEvent, CancellationToken cancellationToken = default)
        where TEvent : IProgressEvent
    {
        ArgumentNullException.ThrowIfNull(progressEvent);

        if (!progressEvent.SuppressFromUser && RunEventMapper.Map(progressEvent) is { } dto)
        {
            Log.Append(dto);
        }

        return _inner.SendAsync(progressEvent, cancellationToken);
    }

    public IDisposable Subscribe(Func<IProgressEvent, CancellationToken, Task> handler, string? correlationId = null)
        => _inner.Subscribe(handler, correlationId);

    public IEventSubscription CreateSubscription(int capacity = 100, string? correlationId = null)
        => _inner.CreateSubscription(capacity, correlationId);

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}

/// <summary>
/// Logging provider of a run's engine: what the code of a step writes to its log becomes a <c>log</c> event of the run, attributed to
/// the step. JavaScript: <c>log(...)</c> and <c>console.*</c>, which ScriptStep sends to its <see cref="ILogger"/> (<c>data.source</c>
/// <c>script</c>; the step is the <c>Step</c> value of the line). C#: <c>call.Log(...)</c>, written under the category of the step
/// (<see cref="StepCall.LogCategory"/>; <c>data.source</c> <c>csharp</c>; the step is the rest of the category). Information and above
/// only; other categories are not forwarded.
/// </summary>
internal sealed class RunLogForwarder(RunEventLog log) : ILoggerProvider
{
    /// <summary><c>data.source</c> of a line a script wrote.</summary>
    public const string ScriptSource = "script";

    /// <summary><c>data.source</c> of a line the code of a <c>CSharpStep</c> wrote.</summary>
    public const string CSharpSource = "csharp";

    private static readonly string ScriptCategory = typeof(ScriptStep).FullName!;

    public ILogger CreateLogger(string categoryName)
        => categoryName == ScriptCategory ? new Forwarder(log, ScriptSource, null)
            : categoryName.StartsWith(StepCall.LogCategoryPrefix, StringComparison.Ordinal) && categoryName.Length > StepCall.LogCategoryPrefix.Length
                ? new Forwarder(log, CSharpSource, categoryName[StepCall.LogCategoryPrefix.Length..])
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public void Dispose()
    {
    }

    /// <summary>Appends each line as a <c>log</c> event; <paramref name="step"/> is the step of every line, or null when the line names it (<c>Step</c>).</summary>
    private sealed class Forwarder(RunEventLog log, string source, string? step) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            string? stepId = step ?? (state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.FirstOrDefault(kv => kv.Key == "Step").Value?.ToString()
                : null);

            log.Append(new RunEventDto
            {
                Ts = DateTimeOffset.UtcNow,
                Type = RunEventTypes.Log,
                StepId = stepId,
                Level = logLevel >= LogLevel.Error ? RunEventLevels.Error : logLevel == LogLevel.Warning ? RunEventLevels.Warning : RunEventLevels.Info,
                Message = formatter(state, exception),
                Data = new Dictionary<string, JsonNode?> { ["source"] = source }
            });
        }
    }
}
