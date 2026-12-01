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

    new protected TOut CreateResult(object? value = null, IStepError? error = null)
    {
        return (TOut)_activatorInfo.Value.CreateInstance(this, value, error);
    }

    new protected TOut CreateErrorResult(string message, Exception? exception = null)
    {
        return CreateResult(error: new StepError()
        {
            Message = message,
            OriginalException = exception
        });
    }

    protected abstract Task<TOut> ExecuteAsync(TIn input, PipelineContext context, int Attempt, TOut? LastStepResult, CancellationToken cancellationToken);

    Task<TOut> IStep<TIn, TOut>.ExecuteAsync(TIn input, PipelineContext context, int Attempt, TOut? lastStepResult, CancellationToken cancellationToken) =>
        ExecuteAsync(input, context, Attempt, lastStepResult, cancellationToken);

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
