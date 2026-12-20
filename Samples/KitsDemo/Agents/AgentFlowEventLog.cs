using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KitsDemo.Agents;

/// <summary>
/// The events of one session: a bounded list with a growing <c>seq</c> (from 1) that any number of SSE subscribers read
/// at once, each from the point it asks for. Appending never waits for a reader; a reader that fell behind what is kept
/// is told so (<see cref="Page.FirstSeq"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Compaction of deltas.</b> A model writes its answer in many small <c>text.delta</c> and <c>thinking.delta</c>
/// events, and with them a log of a few thousand events would keep only the end of a long flow. The deltas are appended
/// with <see cref="AppendDelta"/>, which names their stream (an activation of the principal, a process of an agent).
/// Consecutive deltas of one kind of one stream form a run; the run ends with a delta of the other kind, with
/// <see cref="EndStreams"/> (the caller ends a stream with any other event of it: a tool, a question, the end of the
/// activation) or when its flow ends. An ended run is replaced by a single event: the first delta's, with the text of
/// all of them and <c>merged: { to, count }</c> (<c>to</c> is the <c>seq</c> of its last delta). It keeps the place and
/// the <c>seq</c> of the first one, so what the client draws comes out in the same order: the text of a stream is
/// joined, and the events of other streams that came between its deltas stay where they were. A long run is not left
/// whole until it ends: every few deltas (a fraction of the capacity, at most 64) the part already read is joined into
/// that same event, which grows, so a long answer takes one event of the log and not thousands.
/// </para>
/// <para>
/// A run is replaced only when every reader connected now has read it whole (<see cref="OpenReader"/>): a connected
/// client receives the deltas as they were sent. A client that comes back with a <c>seq</c> inside a replaced run
/// (it read some of its deltas and then lost the connection) receives the rest of that run's text in one event whose
/// <c>seq</c> is the first delta it did not read, with the same <c>merged.to</c>; a client that had received the whole
/// replaced event has seen that stream up to <c>merged.to</c> and drops it. That is the client's one rule: per stream,
/// a delta at or below the highest <c>seq</c> (or <c>merged.to</c>) already applied is not applied again.
/// </para>
/// </remarks>
public sealed class AgentFlowEventLog(int capacity = AgentFlowEventLog.DefaultCapacity)
{
    public const int DefaultCapacity = 5000;

    // Text as it is (accents, quotes) instead of \uXXXX: the stream is UTF-8 and line breaks are still escaped.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Lock _gate = new();
    private readonly int _capacity = Math.Max(1, capacity);
    private readonly int _piece = Math.Clamp(Math.Max(1, capacity) / 4, 2, 64);
    private readonly List<Entry> _entries = [];
    private readonly Dictionary<string, Run> _open = new(StringComparer.Ordinal);
    private readonly List<Run> _pending = [];
    private readonly HashSet<Reader> _readers = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastSeq;
    private long _widestMerge;

    /// <summary>One stored event, already rendered as an SSE frame.</summary>
    public readonly record struct Entry(long Seq, string Type, string Frame)
    {
        /// <summary>The deltas this event replaced (null for any other event).</summary>
        internal Merged? Merged { get; init; }
    }

    /// <summary>What a reader gets: the events after the point it asked for, and a task that completes on the next append.</summary>
    /// <param name="Entries">The events with <c>seq</c> greater than the one asked for.</param>
    /// <param name="FirstSeq">The oldest <c>seq</c> kept (last + 1 when nothing is kept).</param>
    /// <param name="LastSeq">The newest <c>seq</c> ever appended (0: none).</param>
    /// <param name="Changed">Completes when something is appended after this read.</param>
    public sealed record Page(IReadOnlyList<Entry> Entries, long FirstSeq, long LastSeq, Task Changed);

    /// <summary>The newest <c>seq</c> (0 when nothing was ever appended).</summary>
    public long LastSeq
    {
        get
        {
            lock (_gate)
            {
                return _lastSeq;
            }
        }
    }

    /// <summary>
    /// Applied to the text of a joined event when it is rendered. Each delta was redacted on its own; a secret the model
    /// wrote across two deltas is only whole once they are joined, and this is where it is caught.
    /// </summary>
    public Func<string, string>? RedactJoined { get; set; }

    /// <summary>Events kept now (after compaction and trimming).</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Readers connected now (<see cref="OpenReader"/>).</summary>
    public int Readers
    {
        get
        {
            lock (_gate)
            {
                return _readers.Count;
            }
        }
    }

    /// <summary>Appends an event and returns its <c>seq</c>.</summary>
    /// <param name="type">The event type.</param>
    /// <param name="flowId">The flow it belongs to.</param>
    /// <param name="fields">The fields of the event, after <c>seq</c>, <c>type</c>, <c>ts</c> and <c>flowId</c>.</param>
    public long Append(string type, string flowId, params (string Key, JsonNode? Value)[] fields)
    {
        lock (_gate)
        {
            return AppendLocked(type, flowId, fields).Seq;
        }
    }

    /// <summary>
    /// Appends a delta of a model's text or reasoning: an event whose <c>event</c> field is
    /// <c>{ type: "text.delta" | "thinking.delta", text }</c>, part of <paramref name="stream"/> (see the remarks of the class).
    /// </summary>
    /// <param name="stream">The stream it belongs to; it ends with <see cref="EndStreams"/>.</param>
    /// <param name="type">The event type.</param>
    /// <param name="flowId">The flow it belongs to.</param>
    /// <param name="fields">The fields of the event, <c>event</c> among them.</param>
    public long AppendDelta(string stream, string type, string flowId, params (string Key, JsonNode? Value)[] fields)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (_gate)
        {
            (long seq, JsonObject e) = AppendLocked(type, flowId, fields);
            if (e["event"] is not JsonObject inner || (string?)inner["type"] is not { } kind || (string?)inner["text"] is not { } text)
            {
                EndLocked(stream, exact: true);
                return seq;
            }

            if (_open.TryGetValue(stream, out Run? run) && run.Kind == kind)
            {
                run.Add(seq, text);
                if (run.Count - run.Joined >= _piece)
                {
                    CompactLocked();
                }
            }
            else
            {
                if (run is not null)
                {
                    EndLocked(stream, exact: true);
                }

                Run started = new(stream, kind, type, e, seq, text);
                _open[stream] = started;
                _pending.Add(started);
            }

            return seq;
        }
    }

    /// <summary>
    /// Ends the runs of deltas of every stream whose name starts with <paramref name="prefix"/>: they are replaced as soon
    /// as the connected readers have read them. Called before the event that ends them is appended, or after it.
    /// </summary>
    public void EndStreams(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        lock (_gate)
        {
            EndLocked(prefix, exact: false);
        }
    }

    /// <summary>
    /// Runs <paramref name="condition"/> and, when it is true, appends the event, both under the log's lock: nothing
    /// else is appended in between, so an event that records an accepted action precedes whatever that action causes.
    /// The condition must be quick and must not append to this log.
    /// </summary>
    public bool AppendIf(Func<bool> condition, string type, string flowId, params (string Key, JsonNode? Value)[] fields)
    {
        ArgumentNullException.ThrowIfNull(condition);
        lock (_gate)
        {
            if (!condition())
            {
                return false;
            }

            AppendLocked(type, flowId, fields);
            return true;
        }
    }

    /// <summary>
    /// A reader connected now, from <paramref name="after"/>: until it is disposed, no run of deltas it has not read whole
    /// is replaced. <see cref="ReadAfter"/> with it moves it.
    /// </summary>
    public Reader OpenReader(long after)
    {
        lock (_gate)
        {
            Reader reader = new(this, after);
            _readers.Add(reader);
            return reader;
        }
    }

    /// <summary>The events after <paramref name="after"/>; with <paramref name="reader"/>, that reader is now past them.</summary>
    public Page ReadAfter(long after, Reader? reader = null)
    {
        lock (_gate)
        {
            long first = _entries.Count > 0 ? _entries[0].Seq : _lastSeq + 1;
            List<Entry> entries = [];
            if (after < _lastSeq)
            {
                int from = FirstAfter(after);

                // A replaced run that holds the point asked for: the part of its text after it. Only the ones that start
                // close enough before that point can hold it.
                bool partial = false;
                for (int i = from - 1; i >= 0 && _entries[i].Seq >= after - _widestMerge; i--)
                {
                    if (_entries[i].Merged is { } merged && merged.LastSeq > after)
                    {
                        entries.Add(merged.Rest(after, RedactJoined));
                        partial = true;
                    }
                }

                for (int i = from; i < _entries.Count; i++)
                {
                    entries.Add(_entries[i]);
                }

                if (partial)
                {
                    entries.Sort((a, b) => a.Seq.CompareTo(b.Seq));
                }
            }

            if (reader is not null && _readers.Contains(reader))
            {
                reader.Position = Math.Max(after, entries.Count > 0 ? entries[^1].Seq : after);
                CompactLocked();
            }

            return new Page(entries, first, _lastSeq, _changed.Task);
        }
    }

    /// <summary>
    /// The frame of an event that is not stored: the notice a reader gets instead of the events it asked for and that
    /// are not here (<c>log.truncated</c>).
    /// </summary>
    public static string Frame(long seq, string type, params (string Key, JsonNode? Value)[] fields)
    {
        JsonObject e = new() { ["seq"] = seq, ["type"] = type, ["ts"] = DateTimeOffset.UtcNow.ToString("O") };
        foreach ((string key, JsonNode? value) in fields)
        {
            e[key] = value;
        }

        return Render(seq, type, e);
    }

    private (long Seq, JsonObject Event) AppendLocked(string type, string flowId, (string Key, JsonNode? Value)[] fields)
    {
        long seq = ++_lastSeq;
        JsonObject e = new() { ["seq"] = seq, ["type"] = type, ["ts"] = DateTimeOffset.UtcNow.ToString("O"), ["flowId"] = flowId };
        foreach ((string key, JsonNode? value) in fields)
        {
            e[key] = value;
        }

        _entries.Add(new Entry(seq, type, Render(seq, type, e)));
        if (_entries.Count > _capacity)
        {
            _entries.RemoveRange(0, _entries.Count - _capacity);
        }

        // Wake the readers that are waiting; the next ones wait on a new task.
        TaskCompletionSource changed = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();
        return (seq, e);
    }

    private void EndLocked(string key, bool exact)
    {
        List<Run> ending = exact
            ? _open.TryGetValue(key, out Run? one) ? [one] : []
            : [.. _open.Values.Where(r => r.Stream.StartsWith(key, StringComparison.Ordinal))];
        if (ending.Count == 0)
        {
            return;
        }

        foreach (Run run in ending)
        {
            _open.Remove(run.Stream);
            run.Ended = true;
        }

        CompactLocked();
    }

    /// <summary>
    /// Joins what every connected reader has read of the runs: the ended ones whole, the open ones once a piece of new
    /// deltas has been read.
    /// </summary>
    private void CompactLocked()
    {
        if (_pending.Count == 0)
        {
            return;
        }

        long slowest = long.MaxValue;
        foreach (Reader reader in _readers)
        {
            slowest = Math.Min(slowest, reader.Position);
        }

        for (int i = 0; i < _pending.Count; i++)
        {
            Run run = _pending[i];
            int read = run.CountUpTo(slowest);
            if (run.Ended || read - run.Joined >= _piece)
            {
                Replace(run, read);
            }

            if (run.Ended && read == run.Count)
            {
                _pending.RemoveAt(i--);
            }
        }
    }

    /// <summary>
    /// Puts one event in the place of the first <paramref name="upTo"/> deltas of a run that are still kept: the event
    /// that already holds its first ones grows, or a new one starts when that one was trimmed.
    /// </summary>
    private void Replace(Run run, int upTo)
    {
        int start;
        if (run.Joined > run.JoinStart && IsMerged(run.SeqAt(run.JoinStart)))
        {
            start = run.JoinStart;
        }
        else
        {
            long oldest = _entries.Count > 0 ? _entries[0].Seq : long.MaxValue;
            start = Math.Max(run.Joined, run.FirstKept(oldest));
        }

        if (upTo - start < 2 || upTo <= run.Joined)
        {
            return;
        }

        Merged merged = run.Merge(start, upTo);
        int at = FirstAfter(merged.Seq - 1);
        if (at >= _entries.Count || _entries[at].Seq != merged.Seq)
        {
            return;
        }

        _entries[at] = new Entry(merged.Seq, run.Type, merged.Rest(merged.Seq - 1, RedactJoined).Frame) { Merged = merged };
        HashSet<long> covered = [.. merged.Seqs.Skip(1)];
        _entries.RemoveAll(e => e.Seq > merged.Seq && e.Seq <= merged.LastSeq && covered.Contains(e.Seq));
        _widestMerge = Math.Max(_widestMerge, merged.LastSeq - merged.Seq);
        run.JoinStart = start;
        run.Joined = upTo;
    }

    private bool IsMerged(long seq)
    {
        int at = FirstAfter(seq - 1);
        return at < _entries.Count && _entries[at].Seq == seq && _entries[at].Merged is not null;
    }

    /// <summary>Index of the first entry with a <c>seq</c> greater than <paramref name="seq"/> (the count when none).</summary>
    private int FirstAfter(long seq)
    {
        int lo = 0, hi = _entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_entries[mid].Seq <= seq)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private static string Render(long seq, string type, JsonObject e) => $"id: {seq}\nevent: {type}\ndata: {e.ToJsonString(Json)}\n\n";

    /// <summary>A reader of the log connected now (<see cref="OpenReader"/>); dispose it when it leaves.</summary>
    public sealed class Reader : IDisposable
    {
        private readonly AgentFlowEventLog _log;

        internal Reader(AgentFlowEventLog log, long after)
        {
            _log = log;
            Position = after;
        }

        /// <summary>The newest <c>seq</c> it has been given.</summary>
        internal long Position { get; set; }

        public void Dispose()
        {
            lock (_log._gate)
            {
                if (_log._readers.Remove(this))
                {
                    _log.CompactLocked();
                }
            }
        }
    }

    /// <summary>Consecutive deltas of one kind of one stream.</summary>
    private sealed class Run(string stream, string kind, string type, JsonObject first, long seq, string text)
    {
        private readonly List<long> _seqs = [seq];
        private readonly List<int> _ends = [text.Length];
        private readonly StringBuilder _text = new(text);

        public string Stream { get; } = stream;

        public string Kind { get; } = kind;

        public string Type { get; } = type;

        public int Count => _seqs.Count;

        public long LastSeq => _seqs[^1];

        /// <summary>It will get no more deltas.</summary>
        public bool Ended { get; set; }

        /// <summary>The index of its first delta held by its joined event (meaningful when <see cref="Joined"/> is greater).</summary>
        public int JoinStart { get; set; }

        /// <summary>How many of its deltas, from the first, are joined (or were trimmed with their event).</summary>
        public int Joined { get; set; }

        public long SeqAt(int index) => _seqs[index];

        /// <summary>How many of its deltas have a <c>seq</c> at or below <paramref name="seq"/>.</summary>
        public int CountUpTo(long seq)
        {
            int i = _seqs.BinarySearch(seq);
            return i >= 0 ? i + 1 : ~i;
        }

        public void Add(long seq, string text)
        {
            _seqs.Add(seq);
            _text.Append(text);
            _ends.Add(_text.Length);
        }

        /// <summary>How many of its first deltas are older than <paramref name="oldest"/>.</summary>
        public int FirstKept(long oldest)
        {
            int skip = 0;
            while (skip < _seqs.Count && _seqs[skip] < oldest)
            {
                skip++;
            }

            return skip;
        }

        /// <summary>Its deltas from <paramref name="from"/> to <paramref name="to"/> (excluded), as one event.</summary>
        public Merged Merge(int from, int to)
        {
            int start = from == 0 ? 0 : _ends[from - 1];
            int end = _ends[to - 1];
            return new Merged(first, Type, _text.ToString(start, end - start), [.. _seqs.Skip(from).Take(to - from)], [.. _ends.Skip(from).Take(to - from).Select(e => e - start)]);
        }
    }

    /// <summary>The deltas an event replaced: enough to give a reader the text it has not read yet.</summary>
    internal sealed class Merged(JsonObject template, string type, string text, long[] seqs, int[] ends)
    {
        public long Seq => seqs[0];

        public long LastSeq => seqs[^1];

        public IReadOnlyList<long> Seqs => seqs;

        /// <summary>The event with the text of the deltas after <paramref name="after"/> (all of them when it precedes the first).</summary>
        public Entry Rest(long after, Func<string, string>? redact)
        {
            int i = 0;
            while (i < seqs.Length - 1 && seqs[i] <= after)
            {
                i++;
            }

            int start = i == 0 ? 0 : ends[i - 1];
            JsonObject e = (JsonObject)template.DeepClone();
            e["seq"] = seqs[i];
            if (e["event"] is JsonObject inner)
            {
                inner["text"] = redact is null ? text[start..] : redact(text[start..]);
            }

            e["merged"] = new JsonObject { ["to"] = LastSeq, ["count"] = seqs.Length - i };
            return new Entry(seqs[i], type, Render(seqs[i], type, e)) { Merged = this };
        }
    }
}
