using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WorkflowDesigner.Core.Documents;

/// <summary>
/// The <c>timeout</c> of a step. The framework's property is a <c>TimeSpan</c> and the YAML must carry a duration it converts
/// (<c>hh:mm:ss</c>, <c>d.hh:mm:ss</c>: the invariant <c>TimeSpan.ToString("c")</c>); a plain integer does not convert. The
/// designer edits it in whole seconds: the document (<see cref="StepNode.Properties"/>) holds an integer number of seconds,
/// <see cref="YamlEmitter"/> writes the duration and <see cref="YamlReader"/> turns it back into seconds.
/// </summary>
public static class StepTimeout
{
    /// <summary>The YAML key and the property name.</summary>
    public const string Key = "timeout";

    /// <summary>Largest value accepted, in seconds (what a <see cref="TimeSpan"/> can hold).</summary>
    public const long MaxSeconds = long.MaxValue / TimeSpan.TicksPerSecond;

    /// <summary>True when <paramref name="node"/> is a whole number of seconds in 1..<see cref="MaxSeconds"/>.</summary>
    public static bool TryGetSeconds(JsonNode? node, out long seconds)
    {
        seconds = 0;
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        // A value built in code holds its own CLR type (an int is not a long to TryGetValue); one parsed from JSON converts to any.
        if (value.TryGetValue(out long whole))
        {
            seconds = whole;
        }
        else if (value.TryGetValue(out int small))
        {
            seconds = small;
        }
        else if (value.TryGetValue(out double number) && number == Math.Floor(number) && number is >= 1 and <= MaxSeconds)
        {
            seconds = (long)number;
        }

        return seconds is >= 1 and <= MaxSeconds;
    }

    /// <summary>The duration the framework understands for <paramref name="seconds"/> (<c>00:53:20</c>).</summary>
    public static string Format(long seconds) => TimeSpan.FromSeconds(seconds).ToString("c", CultureInfo.InvariantCulture);

    /// <summary>
    /// Whole seconds of a duration written as <c>[d.]hh:mm:ss</c>. Text without a colon (a bare number would mean days to the
    /// framework), fractions of a second, zero and negative durations are not accepted.
    /// </summary>
    public static bool TryParseDuration(string? text, out long seconds)
    {
        seconds = 0;
        if (text == null || !text.Contains(':') || !TimeSpan.TryParseExact(text.Trim(), "c", CultureInfo.InvariantCulture, out TimeSpan span))
        {
            return false;
        }

        if (span.Ticks % TimeSpan.TicksPerSecond != 0 || span <= TimeSpan.Zero)
        {
            return false;
        }

        seconds = span.Ticks / TimeSpan.TicksPerSecond;
        return true;
    }
}
