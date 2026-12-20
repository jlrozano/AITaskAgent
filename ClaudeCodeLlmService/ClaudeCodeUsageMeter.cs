namespace AITaskAgent.ClaudeCode;

/// <summary>Totals of the calls made through one service instance.</summary>
/// <param name="Calls">Calls made.</param>
/// <param name="Failures">Calls that failed.</param>
/// <param name="Turns">Model round trips (turns) of the calls.</param>
/// <param name="ToolCalls">Tool calls made by Claude Code.</param>
/// <param name="Usage">Tokens of all the calls.</param>
/// <param name="ListCostUsd">Claude Code's list price in USD, not what the subscription charges.</param>
/// <param name="Elapsed">Total time of the calls.</param>
/// <param name="ByModel">Tokens per model.</param>
/// <param name="RateLimit">The last rate-limit reading; null when none was reported.</param>
public sealed record ClaudeCodeUsageSnapshot(
    int Calls, int Failures, int Turns, int ToolCalls, ClaudeCodeUsage Usage, decimal ListCostUsd, TimeSpan Elapsed, IReadOnlyDictionary<string, ClaudeCodeUsage> ByModel, ClaudeCodeRateLimit? RateLimit)
{
    /// <summary>Formats the totals as one line: calls, turns, tool calls, tokens, list cost, elapsed time and the rate limit when known.</summary>
    /// <returns>The formatted totals.</returns>
    public override string ToString() =>
        FormattableString.Invariant(
            $"{Calls} calls ({Failures} failed), {Turns} turns, {ToolCalls} tool calls, tokens: prompt {Usage.Prompt} (new {Usage.Input}, cache write {Usage.CacheCreation}, cache read {Usage.CacheRead}), output {Usage.Output}, list cost {ListCostUsd:0.####} USD, {Elapsed.TotalSeconds:0.#} s{(RateLimit is null ? "" : ", subscription: " + RateLimit)}");
}

/// <summary>
/// Counts calls, turns and tokens of the Claude Code calls of a run. The subscription has no price per token, so tokens
/// and the number of calls are what estimates the quota a run consumed; <c>total_cost_usd</c> is Claude Code's list price,
/// not what the subscription charges.
/// </summary>
public sealed class ClaudeCodeUsageMeter
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ClaudeCodeUsage> _byModel = new(StringComparer.OrdinalIgnoreCase);
    private int _calls;
    private int _failures;
    private int _turns;
    private int _toolCalls;
    private ClaudeCodeRateLimit? _rateLimit;
    private ClaudeCodeUsage _usage = ClaudeCodeUsage.Zero;
    private decimal _cost;
    private TimeSpan _elapsed;

    internal void Record(string? model, ClaudeCodeUsage usage, decimal? cost, int? turns, TimeSpan elapsed, int toolCalls = 0)
    {
        lock (_lock)
        {
            _calls++;
            _turns += turns ?? 0;
            _toolCalls += toolCalls;
            _usage += usage;
            _cost += cost ?? 0;
            _elapsed += elapsed;
            var key = model ?? "unknown";
            _byModel[key] = _byModel.TryGetValue(key, out var previous) ? previous + usage : usage;
        }
    }

    /// <summary>A process stopped before its result (a live turn of <c>ToolMode.InProcess</c> nobody came back to): a failed call with the usage the stream showed.</summary>
    internal void RecordAbandoned(string? model, ClaudeCodeUsage usage, TimeSpan elapsed, int toolCalls)
    {
        lock (_lock)
        {
            _calls++;
            _failures++;
            _toolCalls += toolCalls;
            _usage += usage;
            _elapsed += elapsed;
            var key = model ?? "unknown";
            _byModel[key] = _byModel.TryGetValue(key, out var previous) ? previous + usage : usage;
        }
    }

    /// <summary>
    /// The usage the stream showed of a turn whose last invocation failed: the failure is already counted (<see cref="RecordFailure"/>), the call is not
    /// counted again, only the tokens and tool calls the failed result did not report.
    /// </summary>
    internal void RecordFailedUsage(string? model, ClaudeCodeUsage usage, int toolCalls)
    {
        lock (_lock)
        {
            _toolCalls += toolCalls;
            _usage += usage;
            var key = model ?? "unknown";
            _byModel[key] = _byModel.TryGetValue(key, out var previous) ? previous + usage : usage;
        }
    }

    internal void RecordRateLimit(ClaudeCodeRateLimit rateLimit)
    {
        lock (_lock)
        {
            _rateLimit = rateLimit;
        }
    }

    internal void RecordFailure(TimeSpan elapsed)
    {
        lock (_lock)
        {
            _calls++;
            _failures++;
            _elapsed += elapsed;
        }
    }

    /// <summary>Returns a copy of the totals as of now.</summary>
    /// <returns>The totals of all the calls made so far.</returns>
    public ClaudeCodeUsageSnapshot Snapshot()
    {
        lock (_lock)
        {
            return new ClaudeCodeUsageSnapshot(_calls, _failures, _turns, _toolCalls, _usage, _cost, _elapsed, new Dictionary<string, ClaudeCodeUsage>(_byModel), _rateLimit);
        }
    }

    /// <summary>Back to zero (the start of a new run).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _byModel.Clear();
            _calls = _failures = _turns = _toolCalls = 0;
            _rateLimit = null;
            _usage = ClaudeCodeUsage.Zero;
            _cost = 0;
            _elapsed = TimeSpan.Zero;
        }
    }
}
