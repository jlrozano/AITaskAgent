using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using Newtonsoft.Json;
using System.Diagnostics;

namespace OddAgent.Sim;

/// <summary>
/// Tells the bridge which step a model call belongs to (the path of nested step names is ambient for everything a step starts) and records every
/// step that ends in <c>trace.jsonl</c>, with the output of the deterministic steps (scripts, commands) cut short.
/// </summary>
/// <remarks>
/// <c>PipelineMiddlewareRegistry</c> is process-wide and has no unregister: <see cref="Deactivate"/> turns the instance into a pass-through once its
/// bridge is over, so a later run in the same process (a test host) is not touched.
/// </remarks>
public sealed class StepTraceMiddleware(TraceLog trace) : IPipelineMiddleware
{
    private static readonly AsyncLocal<string[]?> CurrentPath = new();
    private volatile bool _active = true;

    /// <summary>The names of the steps that enclose the code running now, outermost first (empty outside a step).</summary>
    public static IReadOnlyList<string> Path => CurrentPath.Value ?? [];

    /// <summary>Makes this instance a pass-through.</summary>
    public void Deactivate() => _active = false;

    /// <inheritdoc/>
    public async Task<IStepResult> InvokeAsync(IStep step, IStepResult input, PipelineContext context, Func<CancellationToken, Task<IStepResult>> next, CancellationToken cancellationToken)
    {
        if (!_active)
        {
            return await next(cancellationToken);
        }

        string[] parent = CurrentPath.Value ?? [];
        CurrentPath.Value = [.. parent, step.Name];
        Stopwatch watch = Stopwatch.StartNew();
        IStepResult? result = null;
        string? failure = null;
        try
        {
            result = await next(cancellationToken);
            return result;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            failure = e.GetType().Name + ": " + e.Message;
            throw;
        }
        finally
        {
            CurrentPath.Value = parent;
            Record(step, result, failure, [.. parent, step.Name], watch.ElapsedMilliseconds);
        }
    }

    private void Record(IStep step, IStepResult? result, string? failure, string[] path, long milliseconds)
    {
        string type = step.GetType().Name;
        bool deterministic = type.Contains("Exec", StringComparison.Ordinal) || type.Contains("Script", StringComparison.Ordinal);
        string? error = failure ?? (result is { HasError: true } ? result.Error?.Message : null);
        string? output = null;
        if (deterministic && result?.Value is { } value)
        {
            try
            {
                output = TraceLog.Clip(value as string ?? JsonConvert.SerializeObject(value), 1500);
            }
            catch (JsonException)
            {
                output = TraceLog.Clip(value.ToString(), 1500);
            }
        }

        trace.Add(
            "step",
            ("name", step.Name),
            ("path", string.Join(" > ", path)),
            ("stepType", type),
            ("ok", error is null),
            ("ms", milliseconds),
            ("error", error is null ? null : TraceLog.Clip(error, 1500)),
            ("output", output));
    }
}
