using System.Text;

namespace AITaskAgent.Observability;

/// <summary>
/// Glues the streaming chunks of an <c>llm.response</c> back into the text of the answer, so the span of the final response
/// can carry it (the final event has no content of its own when the answer was streamed). Used by
/// <see cref="EventTelemetryBridge"/> only with <c>IncludeContent</c>, so with content off nothing is ever stored.
/// </summary>
/// <remarks>
/// Entries are keyed by (correlation id, step path or step name, choice index) and live from the first chunk to the final
/// event of that call. Bounds: each entry holds at most <c>maxChars</c> characters (the rest is dropped and the text is
/// marked as cut), at most <see cref="MaxLiveEntries"/> entries exist (the oldest is dropped), a run's entries go when its
/// <c>pipeline.completed</c> arrives, and <see cref="Clear"/> drops everything. All methods are thread-safe.
/// </remarks>
internal sealed class StreamedContentAssembler(int maxChars)
{
    /// <summary>Most calls assembled at once; far above the concurrency of a real host, there to bound a leak.</summary>
    internal const int MaxLiveEntries = 256;

    private readonly Lock _gate = new();
    private readonly Dictionary<(string Correlation, string Step, int Choice), Entry> _entries = [];
    private long _sequence;

    private sealed class Entry(long sequence)
    {
        public long Sequence { get; } = sequence;
        public StringBuilder Text { get; } = new();
        public bool Cut { get; set; }
    }

    /// <summary>Calls being assembled right now.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Adds one chunk of the answer of a call.</summary>
    public void Append(string correlationId, string step, int choice, string? chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        lock (_gate)
        {
            var key = (correlationId, step, choice);
            if (!_entries.TryGetValue(key, out Entry? entry))
            {
                if (_entries.Count >= MaxLiveEntries)
                {
                    var oldest = _entries.MinBy(pair => pair.Value.Sequence).Key;
                    _entries.Remove(oldest);
                }

                entry = new Entry(++_sequence);
                _entries[key] = entry;
            }

            int room = maxChars - entry.Text.Length;
            if (room <= 0)
            {
                entry.Cut = true;
                return;
            }

            if (chunk.Length > room)
            {
                entry.Text.Append(chunk, 0, room);
                entry.Cut = true;
            }
            else
            {
                entry.Text.Append(chunk);
            }
        }
    }

    /// <summary>The assembled text of a call (marked with an ellipsis when it was cut), removing the entry; null when there was none.</summary>
    public string? Take(string correlationId, string step, int choice)
    {
        lock (_gate)
        {
            if (!_entries.Remove((correlationId, step, choice), out Entry? entry))
            {
                return null;
            }

            string text = entry.Text.ToString();
            return entry.Cut ? text + "..." : text;
        }
    }

    /// <summary>Drops what is left of a run (calls that never got their final event).</summary>
    public void RemoveCorrelation(string correlationId)
    {
        lock (_gate)
        {
            foreach (var key in _entries.Keys.Where(k => k.Correlation == correlationId).ToList())
            {
                _entries.Remove(key);
            }
        }
    }

    /// <summary>Drops everything.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }
}
