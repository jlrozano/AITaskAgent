using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Hooks;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;

namespace AITaskAgent.Tests;

/// <summary>
/// A validator implemented directly (not through <see cref="DelegateValidator"/> or <see cref="DelegateResultValidator"/>) that throws
/// an ordinary exception: the step ends in error without retry, and it is still finalized once (onFinalize runs with the error).
/// </summary>
public sealed class ValidatorExceptionTests
{
    private static Task<IStepResult> Run(IStep step)
        => new Pipeline().ExecuteAsync("Test", [step], new StepResult<string>(new EmptyStep("Seed"), "seed"), new PipelineContext());

    private sealed class ThrowingValidator : IStepValidator
    {
        public string Id => "throwing";
        public Task<(bool IsValid, string? Error)> ValidateAsync(IStepResult result, PipelineContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("validator bug");
    }

    private sealed class ThrowingResultValidator : IResultValidator
    {
        public string Id => "throwing-result";
        public Task<(bool IsValid, string? Error)> ValidateAsync(IStepResult result, PipelineContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("result validator bug");
    }

    [Fact]
    public async Task A_custom_validator_that_throws_ends_the_step_once_and_finalizes_it()
    {
        List<bool> finalized = [];
        HookProbeStep step = new() { Hooks = new StepHooks { OnFinalize = a => { finalized.Add(a.Result.HasError); return Task.CompletedTask; } } };
        step.AddValidator(new ThrowingValidator());

        IStepResult result = await Run(step);

        Assert.True(result.HasError);
        Assert.Contains("validator bug", result.Error!.OriginalException?.Message ?? result.Error.Message);
        Assert.Equal(1, step.Executions);
        Assert.Equal([true], finalized);
    }

    [Fact]
    public async Task A_custom_result_validator_that_throws_ends_the_step_once_and_finalizes_it()
    {
        List<bool> finalized = [];
        HookProbeStep step = new() { Hooks = new StepHooks { OnFinalize = a => { finalized.Add(a.Result.HasError); return Task.CompletedTask; } } };
        step.AddResultValidator(new ThrowingResultValidator());

        IStepResult result = await Run(step);

        Assert.True(result.HasError);
        Assert.Contains("result validator bug", result.Error!.OriginalException?.Message ?? result.Error.Message);
        Assert.Equal(1, step.Executions);
        Assert.Equal([true], finalized);
    }
}
