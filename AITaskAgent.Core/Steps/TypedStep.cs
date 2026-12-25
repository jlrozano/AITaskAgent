using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;

namespace AITaskAgent.Core.Steps;

/// <summary>
/// Generic base class for type-safe steps.
/// </summary>
public abstract class TypedStep<TIn, TOut>(string name) : StepBase(name, typeof(TIn), typeof(TOut)), IStep<TIn, TOut>
    where TIn : IStepResult
    where TOut : IStepResult
{
    private readonly Lazy<StepResultFactory.StepActivatorInfo> _activatorInfo =
        new(() => StepResultFactory.GetStepActivatorInfo(typeof(TOut)));

    /// <summary>Creates a result of <typeparamref name="TOut"/> carrying the value or the error.</summary>
    /// <param name="value">Value of the result, or null.</param>
    /// <param name="error">Error of the result, or null.</param>
    /// <returns>The new result.</returns>
    new protected TOut CreateResult(object? value = null, IStepError? error = null)
    {
        return (TOut)_activatorInfo.Value.CreateInstance(this, value, error);
    }

    /// <summary>Creates a failed <typeparamref name="TOut"/> with the given message.</summary>
    /// <param name="message">Error message.</param>
    /// <param name="exception">Exception to keep on the error, or null.</param>
    /// <returns>The failed result.</returns>
    new protected TOut CreateErrorResult(string message, Exception? exception = null)
    {
        return CreateResult(error: new StepError()
        {
            Message = message,
            OriginalException = exception
        });
    }

    /// <summary>Runs the step on a typed input.</summary>
    /// <param name="input">Input of the step.</param>
    /// <param name="context">Pipeline context.</param>
    /// <param name="Attempt">Attempt number.</param>
    /// <param name="LastStepResult">Result of the previous attempt, or null.</param>
    /// <param name="cancellationToken">Token of the step.</param>
    /// <returns>The result of the step.</returns>
    protected abstract Task<TOut> ExecuteAsync(TIn input, PipelineContext context, int Attempt, TOut? LastStepResult, CancellationToken cancellationToken);

    Task<TOut> IStep<TIn, TOut>.ExecuteAsync(TIn input, PipelineContext context, int Attempt, TOut? lastStepResult, CancellationToken cancellationToken) =>
        ExecuteAsync(input, context, Attempt, lastStepResult, cancellationToken);

    /// <summary>Runs the step on an untyped input, converting it to <typeparamref name="TIn"/> first.</summary>
    /// <param name="input">Input of the step.</param>
    /// <param name="context">Pipeline context.</param>
    /// <param name="attempt">Attempt number.</param>
    /// <param name="lastStepResult">Result of the previous attempt, or null.</param>
    /// <param name="cancellationToken">Token of the step.</param>
    /// <returns>The result of the step.</returns>
    /// <exception cref="InvalidOperationException">The input cannot be converted to <typeparamref name="TIn"/>, or
    /// <paramref name="lastStepResult"/> is not a <typeparamref name="TOut"/>.</exception>
    protected async override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
    {

        if (input.GetType().IsAssignableTo(typeof(TIn))) //&& (lastStepResult?.GetType().IsAssignableTo(typeof(TOut)) ?? true)))
        {
            return await ExecuteAsync((TIn)input, context, attempt, CastLastResult(lastStepResult), cancellationToken);
        }

        // Only the conversion of the input is guarded: the step itself runs outside any try, so its
        // own exceptions (HTTP failures, cancellation, bugs) reach the caller untouched instead of
        // being disguised as an input-type error.
        TIn newInput;
        try
        {
            newInput = StepResultFactory.CreateStepResult<TIn>(this, input.Value);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Step '{Name}' expected input type '{FormatTypeName(typeof(TIn))}' but received '{FormatTypeName(input.GetType())}'.", ex);
        }

        return await ExecuteAsync(newInput, context, attempt, CastLastResult(lastStepResult), cancellationToken);
    }

    private TOut? CastLastResult(IStepResult? lastStepResult) => lastStepResult switch
    {
        null => default,
        TOut typed => typed,
        _ => throw new InvalidOperationException(
            $"Step '{Name}' received a previous result of type '{FormatTypeName(lastStepResult.GetType())}' that is not the expected output type '{FormatTypeName(typeof(TOut))}' (the input is not the problem).")
    };

    /// <summary>Readable type name: <c>StepResult&lt;String&gt;</c> instead of <c>StepResult`1</c>.</summary>
    private static string FormatTypeName(Type type)
    {
        if (!type.IsGenericType)
        {
            return type.Name;
        }

        string name = type.Name;
        int tick = name.IndexOf('`');
        if (tick >= 0)
        {
            name = name[..tick];
        }

        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(FormatTypeName))}>";
    }
}
