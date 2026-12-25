using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Observability;

namespace AITaskAgent.Core.Execution;

/// <summary>
/// Contract for pipeline execution.
/// Registered as singleton in DI to enable testability and remove static state.
/// </summary>
public interface IPipeline
{
    /// <summary>
    /// Default timeout for the entire pipeline execution.
    /// </summary>
    TimeSpan? DefaultPipelineTimeout { get; }

    /// <summary>
    /// Default timeout for individual steps.
    /// </summary>
    TimeSpan? DefaultStepTimeout { get; }

    /// <summary>
    /// Executes a pipeline of steps sequentially with middleware composition.
    /// </summary>
    /// <typeparam name="T">Type of the pipeline input.</typeparam>
    /// <param name="name">Pipeline name, used in events, telemetry and step paths.</param>
    /// <param name="steps">Steps to execute, in order.</param>
    /// <param name="input">Value handed to the first step; when <paramref name="context"/> holds a suspended run, the answer to the suspension.</param>
    /// <param name="context">Existing context to run within. A new one is created when omitted.</param>
    /// <param name="pipelineTimeout">Overrides <see cref="DefaultPipelineTimeout"/> for this run.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <param name="subscribers">
    /// Optional event handlers for this specific execution, used only when <paramref name="context"/> is null:
    /// the new context then gets a local EventChannel with these handlers, disposed when the execution finishes
    /// (success or error). With a context supplied they are ignored (with a warning in the log) and the context's own channel is used.
    /// </param>
    /// <returns>The result of the last step executed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="steps"/> or <paramref name="input"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="steps"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Two steps share a name, a step requires a context type that
    /// <paramref name="context"/> is not, or no context was supplied and none can be created.</exception>
    Task<IStepResult> ExecuteAsync<T>(
        string name,
        IReadOnlyList<IStep> steps,
        T input,
        PipelineContext? context = null,
        TimeSpan? pipelineTimeout = null,
        CancellationToken cancellationToken = default,
        IEnumerable<Func<IProgressEvent, CancellationToken, Task>>? subscribers = null);
}
