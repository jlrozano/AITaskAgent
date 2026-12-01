using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.CSharp;

/// <summary>
/// What the generated method of a <c>CSharpStep</c> receives: the same things a <c>DelegatedStep</c> gets (the step, the
/// previous result, the <see cref="PipelineContext"/>, the attempt, the last result) plus the services of the run, the
/// cancellation token and helpers to build the result. The body of the step must return an <see cref="IStepResult"/>.
/// </summary>
public sealed class StepCall
{
    /// <summary>
    /// Prefix of the logger category <see cref="Log"/> writes under: the category is this prefix followed by the step's id
    /// (<see cref="LogCategory"/>), so a host can route the log of each step (a logging provider that forwards these categories).
    /// </summary>
    public const string LogCategoryPrefix = "CSharpStep.";

    /// <summary>The <see cref="StepProgressEvent.EventType"/> of <see cref="ProgressAsync"/> when none is given.</summary>
    public const string ProgressEventType = "progress";

    internal StepCall(
        CSharpStep step, IStepResult input, PipelineContext context, int attempt, IStepResult? lastResult, IServiceProvider services, CancellationToken cancellationToken)
    {
        Step = step;
        Input = input;
        Context = context;
        Attempt = attempt;
        LastResult = lastResult;
        Services = services;
        CancellationToken = cancellationToken;
    }

    /// <summary>The step being run.</summary>
    public CSharpStep Step { get; }

    /// <summary>The id of the step.</summary>
    public string StepName => Step.Name;

    /// <summary>The previous step's result.</summary>
    public IStepResult Input { get; }

    /// <summary>The pipeline's context (variables, conversation, services).</summary>
    public PipelineContext Context { get; }

    /// <summary>The attempt (1 on the first).</summary>
    public int Attempt { get; }

    /// <summary>The result of the previous attempt of this step, when retried.</summary>
    public IStepResult? LastResult { get; }

    /// <summary>The services of the run.</summary>
    public IServiceProvider Services { get; }

    /// <summary>Cancelled when the run is cancelled or the step times out.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>The previous result's value as <typeparamref name="T"/> (JSON values are converted with <c>ToObject</c>); default when it is null.</summary>
    public T? InputAs<T>() => Convert<T>(Input.Value);

    /// <summary>A context variable as <typeparamref name="T"/>; default when it is missing.</summary>
    public T? Get<T>(string key) => Context.Metadata.TryGetValue(key, out object? value) ? Convert<T>(value) : default;

    /// <summary>Sets a context variable.</summary>
    public void Set(string key, object? value) => Context.Metadata[key] = value is null or JToken ? value : JToken.FromObject(value);

    /// <summary>A successful result holding <paramref name="value"/> as JSON.</summary>
    public IStepResult Ok(object? value = null) => new JsonStepResult(Step, ToToken(value));

    /// <summary>A successful result that also asks the pipeline to run <paramref name="nextSteps"/> after this step.</summary>
    public IStepResult Ok(object? value, IEnumerable<IStep> nextSteps)
    {
        ArgumentNullException.ThrowIfNull(nextSteps);
        IStepResult result = Ok(value);
        result.NextSteps.AddRange(nextSteps);
        return result;
    }

    /// <summary>An error result.</summary>
    public IStepResult Fail(string message, Exception? exception = null)
        => exception == null ? ErrorStepResult.FromMessage(Step, message) : ErrorStepResult.FromException(Step, new InvalidOperationException(message, exception));

    /// <summary>
    /// Builds a step of the registry (<paramref name="tag"/> as in the YAML <c>type</c>) with its YAML properties as
    /// <paramref name="config"/>, named <paramref name="id"/>: what <see cref="IStepResult.NextSteps"/> takes.
    /// </summary>
    public IStep CreateStep(string tag, string id, JObject? config = null)
    {
        IStep step = Services.GetRequiredService<IStepRegistry>().Create(tag, config, Services);
        if (step is StepBase)
        {
            // The setter is protected internal (the YAML factory names steps this way): reflection is how code outside the framework does it.
            typeof(StepBase).GetProperty(nameof(StepBase.Name))!.GetSetMethod(nonPublic: true)!.Invoke(step, [id]);
        }

        return step;
    }

    /// <summary>The logger category of the step named <paramref name="stepName"/>: <see cref="LogCategoryPrefix"/> plus the name.</summary>
    public static string LogCategory(string stepName) => LogCategoryPrefix + stepName;

    /// <summary>
    /// Writes to the step's log: the <c>ILogger</c> of category <see cref="LogCategory"/> of the run's <c>ILoggerFactory</c> (nothing is
    /// written when the run has none). What a host shows of it is the host's choice of categories and levels.
    /// </summary>
    public void Log(string message, LogLevel level = LogLevel.Information)
        => Services.GetService<ILoggerFactory>()?.CreateLogger(LogCategory(StepName)).Log(level, "{Message}", message);

    /// <summary>
    /// Reports progress of this step and returns once the event is sent: <see cref="ProgressAsync"/> with the default event type, for a
    /// body that does not want to <c>await</c> (the counterpart of a script's <c>progress(message, current?, total?)</c>). The framework's
    /// event channel hands the event over without waiting; with a channel that does wait, this call blocks until it is done. Additive (2026-11-17).
    /// </summary>
    public void Progress(string message, int? current = null, int? total = null)
        => ProgressAsync(message, current, total).GetAwaiter().GetResult();

    /// <summary>
    /// Reports progress of this step: sends a <see cref="StepProgressEvent"/> named after the step through the context's event channel
    /// (<see cref="PipelineContext.SendEventAsync"/>), with <paramref name="message"/>, the optional <paramref name="current"/> and
    /// <paramref name="total"/> figures and <paramref name="eventType"/> as its <c>EventType</c>. It never fails the step: without an event
    /// channel nothing is sent, and a failure to deliver the event is swallowed. Additive (2026-11-17).
    /// </summary>
    public Task ProgressAsync(string message, int? current = null, int? total = null, string eventType = ProgressEventType)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrEmpty(eventType);
        return Context.SendEventAsync(
            new StepProgressEvent
            {
                StepName = StepName,
                EventType = eventType,
                Message = message,
                CurrentProgress = current,
                TotalProgress = total,
                CorrelationId = Context.CorrelationId,
            },
            CancellationToken);
    }

    private static JToken ToToken(object? value) => value switch
    {
        null => JValue.CreateNull(),
        JToken token => token,
        _ => JToken.FromObject(value),
    };

    private static T? Convert<T>(object? value) => value switch
    {
        null => default,
        T typed => typed,
        JToken token => token.ToObject<T>(),
        _ => JToken.FromObject(value).ToObject<T>(),
    };
}
