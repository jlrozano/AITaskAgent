using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode;

/// <summary>Token usage of one call, as Claude Code reports it. <see cref="Input"/> is only the part not served from the cache.</summary>
/// <param name="Input">Tokens that were not served from the cache.</param>
/// <param name="CacheCreation">Tokens written to the cache.</param>
/// <param name="CacheRead">Tokens read from the cache.</param>
/// <param name="Output">Output tokens.</param>
public sealed record ClaudeCodeUsage(int Input, int CacheCreation, int CacheRead, int Output)
{
    /// <summary>The framework's prompt tokens: everything sent to the model, cached or not.</summary>
    public int Prompt => Input + CacheCreation + CacheRead;

    /// <summary>All the tokens of the call: prompt plus output.</summary>
    public int Total => Prompt + Output;

    /// <summary>A usage with every count at zero: the start of a sum.</summary>
    public static ClaudeCodeUsage Zero { get; } = new(0, 0, 0, 0);

    /// <summary>Adds two usages, field by field.</summary>
    /// <param name="a">The first usage.</param>
    /// <param name="b">The second usage.</param>
    /// <returns>The sum.</returns>
    public static ClaudeCodeUsage operator +(ClaudeCodeUsage a, ClaudeCodeUsage b) =>
        new(a.Input + b.Input, a.CacheCreation + b.CacheCreation, a.CacheRead + b.CacheRead, a.Output + b.Output);
}

/// <summary>The kinds of failure of a call, written at the head of the message of the <c>LlmProviderException</c> as <c>[claude-code:kind]</c>.</summary>
public enum ClaudeCodeErrorKind
{
    /// <summary>The Claude Code executable was not found.</summary>
    CliNotFound,
    /// <summary>The process could not be started, or its temporary files could not be written.</summary>
    StartFailed,
    /// <summary>A configured MCP server did not connect, so the call was stopped.</summary>
    McpUnavailable,
    /// <summary>The settings of the provider are not valid.</summary>
    InvalidSettings,
    /// <summary>The request uses an option that this provider does not support.</summary>
    NotSupported,
    /// <summary>The call ran past its time limit.</summary>
    Timeout,
    /// <summary>The process exited with an error and no more specific kind applies.</summary>
    ExitCode,
    /// <summary>The output had no usable result object.</summary>
    InvalidOutput,
    /// <summary>The subscription's usage limit or credit is exhausted; not retriable.</summary>
    QuotaExhausted,
    /// <summary>The login or API key is missing or was refused.</summary>
    AuthRequired,
    /// <summary>A temporary failure (overload, network, rate limit); retriable.</summary>
    Transient,
    /// <summary>The call stopped at its turn limit.</summary>
    MaxTurns,
    /// <summary>The call stopped at its budget limit in USD.</summary>
    BudgetExceeded,
    /// <summary>Claude Code failed while it was executing the call.</summary>
    ExecutionError,
    /// <summary>Any other failure.</summary>
    Error,

    /// <summary>The call had hooks and Claude Code did not register them (<c>initialize</c> refused, <c>hooks_applied: false</c> or no answer).</summary>
    HooksNotApplied
}

/// <summary>The result object of <c>claude -p --output-format json</c>.</summary>
internal sealed record ClaudeCodeReply(
    string Text,
    string? Subtype,
    bool IsError,
    int? NumTurns,
    string? SessionId,
    decimal? CostUsd,
    ClaudeCodeUsage Usage,
    string? Model,
    long? DurationMs,
    long? DurationApiMs,
    string? StopReason,
    int PermissionDenials,
    int? ApiErrorStatus,
    int? ContextWindow,
    JObject Raw)
{
    /// <summary>Parses the stdout of the CLI. Accepts the object, an array of messages (the <c>result</c> one is used) or a stream with the object on its last line.</summary>
    /// <exception cref="FormatException">There is no result object in the output.</exception>
    public static ClaudeCodeReply Parse(string stdout)
    {
        var obj = FindResult(stdout) ?? throw new FormatException(
            "Claude Code did not return a JSON result object" + (string.IsNullOrWhiteSpace(stdout) ? " (empty output)." : $" (output starts with: {Shorten(stdout, 160)})."));

        var usage = ReadUsage(obj["usage"] as JObject);
        string? model = null;
        int? contextWindow = null;
        if (obj["modelUsage"] is JObject modelUsage && modelUsage.Properties().ToList() is { Count: > 0 } models)
        {
            // The main model is the one with the most output; helper calls (a small model for tool summaries) come second.
            var main = models.OrderByDescending(m => (m.Value["outputTokens"]?.Value<long>() ?? 0)).First();
            model = main.Name;
            contextWindow = main.Value["contextWindow"]?.Value<int>();
            if (usage.Total == 0)
                usage = models.Select(m => ReadModelUsage((JObject)m.Value)).Aggregate(ClaudeCodeUsage.Zero, (a, b) => a + b);
        }

        return new ClaudeCodeReply(
            Text: obj["result"]?.Type == JTokenType.String ? obj["result"]!.Value<string>()! : "",
            Subtype: obj["subtype"]?.Value<string>(),
            IsError: obj["is_error"]?.Value<bool>() ?? false,
            NumTurns: obj["num_turns"]?.Value<int>(),
            SessionId: obj["session_id"]?.Value<string>(),
            CostUsd: obj["total_cost_usd"] is { Type: JTokenType.Float or JTokenType.Integer } c ? c.Value<decimal>() : null,
            Usage: usage,
            Model: model,
            DurationMs: obj["duration_ms"]?.Value<long>(),
            DurationApiMs: obj["duration_api_ms"]?.Value<long>(),
            StopReason: obj["stop_reason"]?.Value<string>(),
            PermissionDenials: obj["permission_denials"] is JArray denials ? denials.Count : 0,
            ApiErrorStatus: obj["api_error_status"] is { Type: JTokenType.Integer } status ? status.Value<int>() : null,
            ContextWindow: contextWindow,
            Raw: obj);
    }

    private static JObject? FindResult(string stdout)
    {
        var text = stdout.Trim();
        if (text.Length == 0)
            return null;

        try
        {
            switch (JToken.Parse(text))
            {
                case JObject single when single["type"]?.Value<string>() is null or "result":
                    return single;
                case JArray array:
                    return array.OfType<JObject>().LastOrDefault(o => o["type"]?.Value<string>() == "result");
            }
        }
        catch (JsonReaderException)
        {
            // not one document: a stream of lines, the result is the last object
        }

        foreach (var line in text.Split('\n').Reverse())
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] != '{')
                continue;
            try
            {
                if (JObject.Parse(trimmed) is { } candidate && candidate["type"]?.Value<string>() == "result")
                    return candidate;
            }
            catch (JsonReaderException)
            {
                // skip a broken line
            }
        }

        return null;
    }

    internal static ClaudeCodeUsage ReadUsage(JObject? usage) => usage == null
        ? ClaudeCodeUsage.Zero
        : new ClaudeCodeUsage(
            Int(usage["input_tokens"]), Int(usage["cache_creation_input_tokens"]),
            Int(usage["cache_read_input_tokens"]), Int(usage["output_tokens"]));

    private static ClaudeCodeUsage ReadModelUsage(JObject usage) => new(
        Int(usage["inputTokens"]), Int(usage["cacheCreationInputTokens"]), Int(usage["cacheReadInputTokens"]), Int(usage["outputTokens"]));

    private static int Int(JToken? token) => token is { Type: JTokenType.Integer or JTokenType.Float } ? (int)Math.Min(token.Value<long>(), int.MaxValue) : 0;

    internal static string Shorten(string text, int max)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length <= max ? flat : flat[..max] + "...";
    }
}

/// <summary>Turns what a failed call left (the result object, stderr, the exit code) into a kind and a retry decision.</summary>
internal static partial class ClaudeCodeErrors
{
    // The subscription's usage limit and exhausted credit: waiting a few seconds changes nothing.
    [GeneratedRegex(@"usage limit|limit reached|hit your (usage |session |weekly |monthly )?limit|out of (extra )?usage|credit balance|exceeded your (current )?(quota|usage)|quota (exceeded|exhausted)|monthly (message )?limit|plan limit|reached your .{0,30}limit", RegexOptions.IgnoreCase)]
    private static partial Regex QuotaPattern();

    [GeneratedRegex(@"not logged in|please run /login|/login|invalid api key|authentication (failed|error|required)|oauth token (has )?expired|unauthorized|401", RegexOptions.IgnoreCase)]
    private static partial Regex AuthPattern();

    [GeneratedRegex(@"overloaded|529|503|502|500|temporarily|try again|timed? ?out|ETIMEDOUT|ECONNRESET|ECONNREFUSED|ENOTFOUND|socket hang up|network|rate.?limit|429|too many requests|connection (error|reset|closed)", RegexOptions.IgnoreCase)]
    private static partial Regex TransientPattern();

    public static (ClaudeCodeErrorKind Kind, bool Retriable) Classify(string text, string? subtype = null, int? apiErrorStatus = null)
    {
        if (subtype == "error_max_turns")
            return (ClaudeCodeErrorKind.MaxTurns, false);
        if (subtype == "error_max_budget_usd")
            return (ClaudeCodeErrorKind.BudgetExceeded, false);
        if (QuotaPattern().IsMatch(text))
            return (ClaudeCodeErrorKind.QuotaExhausted, false);
        if (AuthPattern().IsMatch(text) || apiErrorStatus is 401 or 403)
            return (ClaudeCodeErrorKind.AuthRequired, false);
        if (apiErrorStatus is 429 or 500 or 502 or 503 or 504 or 529)
            return (ClaudeCodeErrorKind.Transient, true);
        if (TransientPattern().IsMatch(text))
            return (ClaudeCodeErrorKind.Transient, true);
        return (subtype == "error_during_execution" ? ClaudeCodeErrorKind.ExecutionError : ClaudeCodeErrorKind.Error, false);
    }

    /// <summary>
    /// The lines of stdout that can explain a failed run: everything but the stream messages of the conversation (<c>user</c>, <c>assistant</c>,
    /// <c>stream_event</c>, which carry the content of files and tool results), <c>rate_limit_event</c> (whose text names the rate limit even when
    /// it is fine), the control lines of <see cref="ToolMode.InProcess"/> and <c>system/init</c>.
    /// </summary>
    public static string PertinentOutput(string stdout)
    {
        if (string.IsNullOrEmpty(stdout))
            return "";
        var kept = new System.Text.StringBuilder();
        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Length == 0)
                continue;
            if (trimmed[0] == '{')
            {
                try
                {
                    var message = JObject.Parse(trimmed);
                    var type = message["type"]?.Type == JTokenType.String ? message["type"]!.Value<string>() : null;
                    if (type is "user" or "assistant" or "stream_event" or "rate_limit_event" or "control_request" or "control_response" or "control_cancel_request"
                        || (type == "system" && message["subtype"]?.Type == JTokenType.String && message["subtype"]!.Value<string>() == "init"))
                        continue;
                }
                catch (JsonReaderException)
                {
                    // not a message: kept as text
                }
            }

            kept.Append(trimmed).Append('\n');
        }

        return kept.ToString();
    }

    public static Exception ToException(ClaudeCodeErrorKind kind, string detail, bool retriable, Exception? inner = null)
    {
        var message = $"[claude-code:{kind}] {detail}";
        var exception = new AITaskAgent.LLM.Models.LlmProviderException(message, inner, retriable);
        exception.Data["ClaudeCodeErrorKind"] = kind.ToString();
        return exception;
    }
}
