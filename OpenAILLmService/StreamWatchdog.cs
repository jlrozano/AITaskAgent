using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace OpenAILLmService;

/// <summary>
/// The two limits of a streamed call and what it logs about its progress. The <b>inactivity</b> limit
/// (<c>StreamingInactivityTimeoutSeconds</c>) restarts with every line, keep-alives included, and also covers the
/// response headers, the opening of the body and the error body of a non-2xx answer. The <b>no-progress</b> limit
/// (<c>StreamingNoProgressTimeoutSeconds</c>) restarts only with a useful event (a text, reasoning or tool-call delta, an
/// output item, the completion): a provider that keeps the connection alive with keep-alives or status events without
/// writing anything is abandoned after it, even though the inactivity limit never fires.
/// </summary>
/// <remarks>
/// Both limits count only the time spent waiting for the provider: they are armed while a read is pending and disarmed
/// while the caller processes what was yielded. One <see cref="CancellationTokenSource"/> linked to the caller's token
/// serves both: each wait for a line arms it with the shorter of the two remaining limits and remembers which one that
/// was, so <see cref="StalledError"/> names the limit that fired. Disposing it writes the summary of the stream.
/// </remarks>
internal sealed class StreamWatchdog : IDisposable
{
    private readonly CancellationTokenSource _activity;
    private readonly CancellationToken _caller;
    private readonly ILogger _logger;
    private readonly string? _model;
    private readonly long _startedAt = Stopwatch.GetTimestamp();

    private long _armedAt;
    private bool _armedForLine;
    private bool _noProgressArmed;
    private TimeSpan _waitedSinceProgress;
    private long? _lastProgressAt;
    private bool _lineUseful;

    public StreamWatchdog(TimeSpan? inactivityLimit, TimeSpan? noProgressLimit, ILogger logger, string? model,
        CancellationToken callerToken)
    {
        InactivityLimit = inactivityLimit;
        NoProgressLimit = noProgressLimit;
        _logger = logger;
        _model = model;
        _caller = callerToken;
        _activity = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
    }

    /// <summary>Longest wait for any line (and for the headers and bodies); null: no limit.</summary>
    public TimeSpan? InactivityLimit { get; }

    /// <summary>Longest provider time without a useful event; null: no limit.</summary>
    public TimeSpan? NoProgressLimit { get; }

    /// <summary>The caller's token plus the limits: what every wait on the provider uses.</summary>
    public CancellationToken Token => _activity.Token;

    /// <summary>Lines read from the body, keep-alives and blank separators included.</summary>
    public int Lines { get; private set; }

    /// <summary>Lines that carried at least one useful event.</summary>
    public int UsefulLines { get; private set; }

    /// <summary>How the stream ended, for the summary; unset means it stopped early (an error, or the caller stopped reading).</summary>
    public string? Outcome { get; set; }

    /// <summary>True when the limits, not the caller, cancelled <see cref="Token"/>.</summary>
    public bool Stalled => _activity.IsCancellationRequested && !_caller.IsCancellationRequested;

    /// <summary>Arms the inactivity limit alone: headers, opening of the body, error body.</summary>
    public void ArmInactivity()
    {
        if (_activity.IsCancellationRequested) return;
        _noProgressArmed = false;
        if (InactivityLimit is { } limit) _activity.CancelAfter(limit);
    }

    /// <summary>Arms the wait for the next line: the shorter of the inactivity limit and what is left of the no-progress one.</summary>
    public void ArmLine()
    {
        // Already fired (the read that ended raced with the timer): keep the record of which limit it was.
        if (_activity.IsCancellationRequested) return;

        var limit = InactivityLimit;
        _noProgressArmed = false;
        if (NoProgressLimit is { } noProgress)
        {
            var left = noProgress - _waitedSinceProgress;
            if (left < TimeSpan.FromMilliseconds(1)) left = TimeSpan.FromMilliseconds(1);
            if (limit is null || left < limit)
            {
                limit = left;
                _noProgressArmed = true;
            }
        }

        _armedAt = Stopwatch.GetTimestamp();
        _armedForLine = true;
        if (limit is { } l) _activity.CancelAfter(l);
    }

    /// <summary>Stops the clock while the caller processes what was read.</summary>
    public void Disarm()
    {
        if (InactivityLimit != null || NoProgressLimit != null)
            _activity.CancelAfter(Timeout.InfiniteTimeSpan);
        if (_armedForLine)
        {
            _waitedSinceProgress += Stopwatch.GetElapsedTime(_armedAt);
            _armedForLine = false;
        }
    }

    /// <summary>A line arrived (before its events are classified).</summary>
    public void LineRead()
    {
        Lines++;
        _lineUseful = false;
    }

    /// <summary>The current line carried a useful event: the no-progress limit starts again.</summary>
    public void Progress()
    {
        _waitedSinceProgress = TimeSpan.Zero;
        _lastProgressAt = Stopwatch.GetTimestamp();
        if (_lineUseful) return;
        _lineUseful = true;
        UsefulLines++;
    }

    /// <summary>The response headers arrived: logs the status and the time since the call left the gate.</summary>
    public void HeadersReceived(int statusCode)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Stream from model {Model}: HTTP {Status} headers after {ElapsedMs} ms",
                _model, statusCode, (long)Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds);
    }

    /// <summary>
    /// The error of a stalled wait, logged: the no-progress one when that limit was the one armed, else the inactivity
    /// one (whose message is unchanged).
    /// </summary>
    public TimeoutException StalledError(string phase)
    {
        Outcome = "timed out";
        TimeoutException ex;
        if (_noProgressArmed && NoProgressLimit is { } noProgress)
        {
            ex = new TimeoutException(
                $"The stream from model '{_model}' made no progress for {OpenAILlmService.FormatSeconds(noProgress)} s: " +
                $"{Lines - UsefulLines} line(s) without text, reasoning, tool-call, output-item or completion events " +
                "(StreamingNoProgressTimeoutSeconds); raise it or set 0 to remove it.");
            _logger.LogError(ex, "Streaming call made no progress for model {Model}", _model);
        }
        else
        {
            ex = new TimeoutException(
                $"The stream from model '{_model}' sent nothing for {OpenAILlmService.FormatSeconds(InactivityLimit!.Value)} s {phase} " +
                "(StreamingInactivityTimeoutSeconds); raise it or set 0 to remove it.");
            _logger.LogError(ex, "Streaming call stalled for model {Model}", _model);
        }
        return ex;
    }

    /// <summary>Writes the summary of the stream and releases the token.</summary>
    public void Dispose()
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            var outcome = Outcome ?? (_caller.IsCancellationRequested ? "cancelled" : "stopped early");
            var lastProgress = _lastProgressAt is { } at
                ? $"{Seconds(Stopwatch.GetElapsedTime(at))} s ago"
                : "never";
            _logger.LogInformation(
                "Stream from model {Model} {Outcome} after {ElapsedSeconds} s: {Lines} line(s), {UselessLines} without " +
                "useful events; last useful event {LastProgress}",
                _model, outcome, Seconds(Stopwatch.GetElapsedTime(_startedAt)), Lines, Lines - UsefulLines, lastProgress);
        }
        _activity.Dispose();
    }

    private static string Seconds(TimeSpan span) => span.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
}
