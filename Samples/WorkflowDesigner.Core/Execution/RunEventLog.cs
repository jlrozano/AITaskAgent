using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace WorkflowDesigner.Core.Execution;

/// <summary>
/// The events of one run, numbered with <c>seq</c> from 1 without gaps, for live readers and replay (the SSE of
/// <c>GET /runs/{id}/events?after=</c>).
/// </summary>
/// <remarks>
/// <see cref="Append"/> and <see cref="Subscribe"/> share a lock, so a reader that joins halfway gets the replay and
/// then the live events with neither gaps nor duplicates. Each reader has its own unbounded channel: a slow client
/// never slows the run. At most <c>maxEvents</c> are kept; when older ones were dropped, a replay that would have
/// included them starts with a <c>log</c> warning whose <c>seq</c> is the last dropped one.
/// </remarks>
public sealed class RunEventLog(string runId, int maxEvents = RunEventLog.DefaultMaxEvents)
{
    /// <summary>Default cap of stored events.</summary>
    public const int DefaultMaxEvents = 20_000;

    private readonly Lock _lock = new();
    private readonly Queue<RunEventDto> _events = new();
    private readonly List<Channel<RunEventDto>> _readers = [];
    private long _lastSeq;
    private long _droppedUpToSeq;
    private bool _completed;
    private RunUsage _usage = RunUsage.None;

    /// <summary>The run.</summary>
    public string RunId { get; } = runId;

    /// <summary><c>seq</c> of the last event appended (0 when none).</summary>
    public long LastSeq
    {
        get
        {
            lock (_lock)
            {
                return _lastSeq;
            }
        }
    }

    /// <summary>True once the run has finished and its last event is in.</summary>
    public bool IsCompleted
    {
        get
        {
            lock (_lock)
            {
                return _completed;
            }
        }
    }

    /// <summary>Numbers the event, stores it and hands it to the live readers. Ignored (null) after <see cref="Complete"/>.</summary>
    public RunEventDto? Append(RunEventDto evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        lock (_lock)
        {
            if (_completed)
            {
                return null;
            }

            RunEventDto stored = evt with { Seq = ++_lastSeq, RunId = RunId };
            if (stored.Type == RunEventTypes.LlmResponse)
            {
                _usage = _usage.Add(stored.Data);
            }

            _events.Enqueue(stored);
            while (_events.Count > Math.Max(1, maxEvents))
            {
                _droppedUpToSeq = _events.Dequeue().Seq;
            }

            foreach (Channel<RunEventDto> reader in _readers)
            {
                reader.Writer.TryWrite(stored);
            }

            return stored;
        }
    }

    /// <summary>
    /// Tokens and cost of the run so far: the sum of its <c>llm.response</c> events, counted as they arrive (so events
    /// dropped by the cap still count).
    /// </summary>
    public RunUsage Usage
    {
        get
        {
            lock (_lock)
            {
                return _usage;
            }
        }
    }

    /// <summary>The stored events with <c>seq &gt; after</c>.</summary>
    public IReadOnlyList<RunEventDto> Snapshot(long after = 0)
    {
        lock (_lock)
        {
            return [.. _events.Where(e => e.Seq > after)];
        }
    }

    /// <summary>
    /// The stored events with <c>seq &gt; after</c> and a reader of the ones that come later. Once the log is complete
    /// the reader is already completed. Dispose the reader to stop receiving.
    /// </summary>
    public (IReadOnlyList<RunEventDto> Replay, RunEventReader Live) Subscribe(long after = 0)
    {
        lock (_lock)
        {
            List<RunEventDto> replay = [];
            if (_droppedUpToSeq > after)
            {
                replay.Add(new RunEventDto
                {
                    Seq = _droppedUpToSeq,
                    RunId = RunId,
                    Ts = DateTimeOffset.UtcNow,
                    Type = RunEventTypes.Log,
                    Level = RunEventLevels.Warning,
                    Message = $"Events up to {_droppedUpToSeq} were dropped (limit of {maxEvents} per run).",
                    Data = new Dictionary<string, JsonNode?> { ["droppedUpToSeq"] = _droppedUpToSeq }
                });
            }

            replay.AddRange(_events.Where(e => e.Seq > after));

            Channel<RunEventDto> channel = Channel.CreateUnbounded<RunEventDto>(new UnboundedChannelOptions { SingleReader = true });
            if (_completed)
            {
                channel.Writer.TryComplete();
            }
            else
            {
                _readers.Add(channel);
            }

            return (replay, new RunEventReader(channel.Reader, () => Unsubscribe(channel)));
        }
    }

    /// <summary>Closes the log: no more events, live readers complete.</summary>
    public void Complete()
    {
        lock (_lock)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            foreach (Channel<RunEventDto> reader in _readers)
            {
                reader.Writer.TryComplete();
            }

            _readers.Clear();
        }
    }

    private void Unsubscribe(Channel<RunEventDto> channel)
    {
        lock (_lock)
        {
            _readers.Remove(channel);
        }

        channel.Writer.TryComplete();
    }
}

/// <summary>Live reader of a <see cref="RunEventLog"/>; disposing it unsubscribes.</summary>
public sealed class RunEventReader(ChannelReader<RunEventDto> reader, Action unsubscribe) : IDisposable
{
    private int _disposed;

    /// <summary>Events appended after the subscription; completes when the run ends.</summary>
    public ChannelReader<RunEventDto> Reader { get; } = reader;

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            unsubscribe();
        }
    }
}

/// <summary>
/// Sum of the <c>llm.response</c> events of a run (<c>promptTokens</c>, <c>completionTokens</c>, <c>costUsd</c>). A total
/// is null while no response reported it.
/// </summary>
public sealed record RunUsage(long? PromptTokens, long? CompletionTokens, decimal? CostUsd, int Responses)
{
    /// <summary>No response yet.</summary>
    public static RunUsage None { get; } = new(null, null, null, 0);

    /// <summary>This usage plus one <c>llm.response</c>'s data.</summary>
    public RunUsage Add(IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonNode?>? data)
        => new(
            Sum(PromptTokens, Long(data, "promptTokens")),
            Sum(CompletionTokens, Long(data, "completionTokens")),
            Sum(CostUsd, Decimal(data, "costUsd")),
            Responses + 1);

    /// <summary>Both usages added (the attempts of one session turn).</summary>
    public RunUsage Add(RunUsage other)
        => new(Sum(PromptTokens, other.PromptTokens), Sum(CompletionTokens, other.CompletionTokens), Sum(CostUsd, other.CostUsd), Responses + other.Responses);

    private static long? Sum(long? a, long? b) => a == null && b == null ? null : (a ?? 0) + (b ?? 0);

    private static decimal? Sum(decimal? a, decimal? b) => a == null && b == null ? null : (a ?? 0) + (b ?? 0);

    private static long? Long(IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonNode?>? data, string key)
        => Decimal(data, key) is { } number ? (long)number : null;

    private static decimal? Decimal(IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonNode?>? data, string key)
        // Through the JSON text: the event stores int, long, double or decimal values depending on the provider.
        => data != null && data.TryGetValue(key, out var node) && node is System.Text.Json.Nodes.JsonValue value
           && decimal.TryParse(value.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal number)
            ? number : null;
}
