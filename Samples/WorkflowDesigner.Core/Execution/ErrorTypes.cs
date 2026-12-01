using AITaskAgent.Core.Abstractions;
using AITaskAgent.LLM.Models;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;

namespace WorkflowDesigner.Core.Execution;

/// <summary>
/// The kind of a failure as a short machine-readable text (<c>errorType</c> of <c>step.completed</c>, <c>run.failed</c> and
/// <see cref="RunInfo"/>). It comes from the exception the framework keeps in <c>IStepResult.Error.OriginalException</c>;
/// nothing is parsed from the message except the HTTP status of a provider error, which the OpenAI service only writes there.
/// </summary>
/// <remarks>
/// Values: <c>Timeout</c> (a step exceeded its limit), <c>WorkflowTimeout</c> (the run exceeded its limit), <c>Cancelled</c>,
/// <c>LlmHttp&lt;status&gt;</c> (the provider answered with that HTTP status, e.g. <c>LlmHttp401</c>), <c>LlmProvider</c> (a provider
/// failure without a status), <c>ToolIterationLimit</c>, <c>Validation</c> (an error without exception: the output or input did
/// not pass validation, or the step returned a plain error message) and <c>Exception:&lt;TypeName&gt;</c> for anything else.
/// </remarks>
public static partial class ErrorTypes
{
    public const string Timeout = "Timeout";
    public const string WorkflowTimeout = "WorkflowTimeout";
    public const string Cancelled = "Cancelled";
    public const string LlmProvider = "LlmProvider";
    public const string ToolIterationLimit = "ToolIterationLimit";
    public const string Validation = "Validation";

    /// <summary>The type of a step's error; null when there is no error.</summary>
    public static string? Of(IStepError? error)
        => error == null ? null : error.OriginalException is { } exception ? Of(exception) : Validation;

    /// <summary>The type of an exception (its inner exceptions count: a provider failure wraps the HTTP one).</summary>
    public static string Of(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        List<Exception> chain = [];
        for (Exception? current = exception; current != null && chain.Count < 10; current = current.InnerException)
        {
            chain.Add(current);
        }

        if (chain.Any(e => e is TimeoutException))
        {
            return Timeout;
        }

        if (chain.Any(e => e is OperationCanceledException))
        {
            return Cancelled;
        }

        if (chain.Any(e => e is ToolIterationLimitExceededException))
        {
            return ToolIterationLimit;
        }

        if (HttpStatusOf(chain) is { } status)
        {
            return $"LlmHttp{status}";
        }

        if (chain.Any(e => e is LlmProviderException))
        {
            return LlmProvider;
        }

        return $"Exception:{exception.GetType().Name}";
    }

    private static int? HttpStatusOf(List<Exception> chain)
    {
        foreach (Exception exception in chain)
        {
            if (exception is HttpRequestException { StatusCode: { } code })
            {
                return (int)code;
            }

            // Other provider clients (Gemini) carry the status in a StatusCode property.
            if (exception.GetType().GetProperty("StatusCode", BindingFlags.Public | BindingFlags.Instance) is { } property
                && property.GetValue(exception) is { } value
                && value is int or HttpStatusCode
                && Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture) is >= 400 and <= 599 and var number)
            {
                return number;
            }

            if (exception is HttpRequestException && HttpMessage().Match(exception.Message) is { Success: true } match)
            {
                return int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    [GeneratedRegex(@"^HTTP (\d{3})\b")]
    private static partial Regex HttpMessage();
}
