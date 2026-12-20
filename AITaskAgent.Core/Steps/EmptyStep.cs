using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;

namespace AITaskAgent.Core.Steps;

/// <summary>
/// A placeholder step used for error results and similar cases.
/// </summary>
public sealed class EmptyStep : IStep
{
    /// <summary>Name of the step.</summary>
    public string Name { get; }

    /// <summary>Input type: <c>void</c>.</summary>
    public Type InputType => typeof(void);

    /// <summary>Output type: <c>void</c>.</summary>
    public Type OutputType => typeof(void);

    /// <summary>No timeout.</summary>
    public TimeSpan? Timeout => null;

    /// <summary>A single attempt.</summary>
    public int MaxRetries => 1;

    /// <summary>No resumption.</summary>
    public IResume? Resume => null;

    /// <summary>
    /// Creates an EmptyStep with default name.
    /// </summary>
    public EmptyStep() => Name = "EmptyStep";

    /// <summary>
    /// Creates an EmptyStep with custom name.
    /// </summary>
    public EmptyStep(string name) => Name = name;

    /// <summary>Does nothing.</summary>
    /// <param name="result">Result of the step.</param>
    /// <param name="context">Pipeline context.</param>
    /// <param name="cancellationToken">Token of the step.</param>
    public Task FinalizeAsync(IStepResult result, PipelineContext context, CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>Returns the input unchanged.</summary>
    /// <param name="input">Input of the step.</param>
    /// <param name="context">Pipeline context.</param>
    /// <param name="Attempt">Attempt number.</param>
    /// <param name="lastStepResult">Result of the previous attempt, or null.</param>
    /// <param name="cancellationToken">Token of the step.</param>
    /// <returns>The input.</returns>
    public Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int Attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        => Task.FromResult(input);

    /// <summary>Always valid, with no error.</summary>
    /// <param name="result">Result to validate.</param>
    /// <param name="context">Pipeline context.</param>
    /// <param name="cancellationToken">Token of the step.</param>
    public Task<(bool IsValid, string? Error)> ValidateAsync(IStepResult result, PipelineContext context, CancellationToken cancellationToken)
        => Task.FromResult((true, (string?)null));

}
