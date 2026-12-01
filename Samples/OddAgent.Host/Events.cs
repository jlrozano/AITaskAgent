using AITaskAgent.LLM.Constants;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using System.Text.Json.Nodes;

namespace OddAgent.Host;

/// <summary>Removes known secrets (the host key, the provider's API key) from any text that leaves the host, and cuts long text.</summary>
public sealed class SecretRedactor
{
    private const int MinSecretLength = 8;
    private readonly string[] _secrets;

    /// <summary>Creates a redactor for the given secrets (null, empty and very short values are ignored).</summary>
    public SecretRedactor(IEnumerable<string?> secrets)
        => _secrets = [.. secrets.Where(s => !string.IsNullOrEmpty(s) && s.Length >= MinSecretLength).Select(s => s!).Distinct(StringComparer.Ordinal)];

    /// <summary>The text with every secret replaced by <c>***</c>; null stays null.</summary>
    public string? Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        foreach (string secret in _secrets)
        {
            text = text.Replace(secret, "***", StringComparison.Ordinal);
        }

        return text;
    }

    /// <summary>Redacts and cuts <paramref name="text"/> to <paramref name="max"/> characters (an ellipsis marks the cut).</summary>
    public string? Clip(string? text, int max)
    {
        string? clean = Redact(text);
        return clean is not null && clean.Length > max ? clean[..max] + "…" : clean;
    }
}

/// <summary>An event only the host sends through the run's channel: asks the subscriber to confirm it has handled everything sent before it.</summary>
internal sealed record FlushEvent : ProgressEventBase
{
    public override string EventType => "odd.flush";

    public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// Turns the framework's events into what a client may see: a fixed projection per event type (never the raw record, which may carry step
/// results, tool arguments or whole conversations), with free text redacted and cut. Events marked <c>SuppressFromUser</c>, streaming chunks and
/// thinking chunks are not sent.
/// </summary>
public sealed class EventProjector(SecretRedactor redactor, int maxText)
{
    /// <summary>The event type and JSON payload of <paramref name="evt"/>, or null when it must not be shown.</summary>
    public (string Type, JsonObject Data)? Project(IProgressEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (evt.SuppressFromUser || evt is FlushEvent)
        {
            return null;
        }

        JsonObject data = new()
        {
            ["type"] = evt.EventType,
            ["stepName"] = redactor.Clip(evt.StepName, 200),
            ["timestamp"] = evt.Timestamp
        };

        switch (evt)
        {
            case StepStartedEvent e:
                data["stepPath"] = e.StepPath;
                data["attempt"] = e.AttemptNumber;
                Text(data, "display", e.Display);
                break;
            case StepCompletedEvent e:
                data["stepPath"] = e.StepPath;
                data["success"] = e.Success;
                data["durationMs"] = (long)e.Duration.TotalMilliseconds;
                Text(data, "error", e.ErrorMessage);
                Text(data, "display", e.Display);
                break;
            case StepRoutingEvent e:
                data["selectedRoute"] = redactor.Clip(e.SelectedRoute, 200);
                Text(data, "reason", e.RoutingReason);
                break;
            case StepValidationEvent e:
                data["valid"] = e.IsValid;
                data["validationType"] = e.ValidationType;
                data["attempt"] = e.AttemptNumber;
                Text(data, "error", e.ValidationError);
                break;
            case StepTimeoutEvent e:
                data["timeoutSeconds"] = (long)e.ConfiguredTimeout.TotalSeconds;
                break;
            case BranchStartedEvent e:
                data["branchName"] = redactor.Clip(e.BranchName, 200);
                data["stepPath"] = e.StepPath;
                break;
            case BranchCompletedEvent e:
                data["branchName"] = redactor.Clip(e.BranchName, 200);
                data["stepPath"] = e.StepPath;
                data["success"] = e.Success;
                data["durationMs"] = (long)e.Duration.TotalMilliseconds;
                Text(data, "error", e.ErrorMessage);
                break;
            case LoopExhaustedEvent e:
                data["loopName"] = redactor.Clip(e.LoopName, 200);
                data["iterations"] = e.IterationsCompleted;
                data["maxIterations"] = e.MaxIterations;
                break;
            case PipelineStartedEvent e:
                data["totalSteps"] = e.TotalSteps;
                break;
            case PipelineCompletedEvent e:
                data["success"] = e.Success;
                data["durationMs"] = (long)e.Duration.TotalMilliseconds;
                Text(data, "error", e.ErrorMessage);
                break;
            case PipelineSuspendedEvent e:
                data["targetStepPath"] = e.TargetStepPath;
                data["branch"] = e.IsBranchSuspension;
                break;
            case LlmResponseEvent e:
                if (e.IsThinking || e.FinishReason == FinishReason.Streaming)
                {
                    return null;
                }

                Text(data, "content", e.Content);
                data["finishReason"] = e.FinishReason.ToString();
                data["tokens"] = e.TokensUsed;
                data["costUsd"] = e.CostUsd;
                data["model"] = redactor.Clip(e.Model, 100);
                if (e.ToolCalls is { Count: > 0 } calls)
                {
                    data["toolCalls"] = new JsonArray([.. calls.Select(c => (JsonNode?)JsonValue.Create(redactor.Clip(c.Name, 100)))]);
                }

                break;
            case ToolStartedEvent e:
                data["toolName"] = redactor.Clip(e.ToolName, 100);
                Text(data, "display", e.Display);
                break;
            case ToolCompletedEvent e:
                data["toolName"] = redactor.Clip(e.ToolName, 100);
                data["success"] = e.Success;
                data["durationMs"] = (long)e.Duration.TotalMilliseconds;
                Text(data, "error", e.ErrorMessage);
                Text(data, "display", e.Display);
                break;
            case TagStartedEvent e:
                data["tagName"] = redactor.Clip(e.TagName, 100);
                break;
            case TagCompletedEvent e:
                data["tagName"] = redactor.Clip(e.TagName, 100);
                data["success"] = e.Success;
                break;
            default:
                // Unknown events (yours, a plugin's): only their identity, never their payload.
                break;
        }

        return (evt.EventType, data);
    }

    private void Text(JsonObject data, string name, string? text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            data[name] = redactor.Clip(text, maxText);
        }
    }
}

/// <summary>One event of a conversation's feed.</summary>
/// <param name="Id">Increasing id within the conversation (the SSE <c>id:</c>).</param>
/// <param name="Type">Event type (the SSE <c>event:</c>).</param>
/// <param name="Json">Compact JSON payload (the SSE <c>data:</c>).</param>
public sealed record FeedEvent(long Id, string Type, string Json);

/// <summary>What <see cref="EventFeed.ReadAfter"/> found.</summary>
/// <param name="Events">Events with an id above the cursor, in order.</param>
/// <param name="Gap">True when events between the cursor and the first one returned were dropped from the bounded buffer.</param>
/// <param name="Signal">Completes when something is appended (or the feed completes) after this read.</param>
/// <param name="Completed">The feed is closed: nothing more will come.</param>
/// <param name="LastId">Id of the newest event ever appended (0 if none).</param>
public sealed record FeedRead(IReadOnlyList<FeedEvent> Events, bool Gap, Task Signal, bool Completed, long LastId);

/// <summary>
/// The events of one conversation: a bounded buffer with increasing ids, so an SSE client can resume with <c>Last-Event-ID</c>.
/// Thread-safe; the oldest events are dropped when the buffer is full.
/// </summary>
public sealed class EventFeed(int capacity)
{
    private readonly Lock _lock = new();
    private readonly List<FeedEvent> _events = [];
    private TaskCompletionSource _signal = NewSignal();
    private long _last;
    private bool _completed;

    /// <summary>Appends an event and wakes the readers. Returns its id (0 once the feed is completed).</summary>
    public long Append(string type, JsonObject data)
    {
        string json = data.ToJsonString();
        TaskCompletionSource toWake;
        long id;
        lock (_lock)
        {
            if (_completed)
            {
                return 0;
            }

            id = ++_last;
            _events.Add(new FeedEvent(id, type, json));
            if (_events.Count > capacity)
            {
                _events.RemoveRange(0, _events.Count - capacity);
            }

            toWake = _signal;
            _signal = NewSignal();
        }

        toWake.TrySetResult();
        return id;
    }

    /// <summary>The events after <paramref name="cursor"/>. A cursor beyond the newest id (the host restarted) is treated as 0.</summary>
    public FeedRead ReadAfter(long cursor)
    {
        lock (_lock)
        {
            if (cursor > _last)
            {
                cursor = 0;
            }

            FeedEvent[] found = [.. _events.Where(e => e.Id > cursor)];
            bool gap = found.Length > 0 && found[0].Id > cursor + 1;
            return new FeedRead(found, gap, _signal.Task, _completed, _last);
        }
    }

    /// <summary>Closes the feed (the conversation is gone): readers finish after they drain it.</summary>
    public void Complete()
    {
        TaskCompletionSource toWake;
        lock (_lock)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            toWake = _signal;
        }

        toWake.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
