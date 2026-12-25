using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;

namespace AITaskAgent.Tests;

/// <summary>
/// A1: TypedStep only guards the conversion of the input; the step's own exceptions are not disguised
/// as an input-type error. A2: MaxRetries is the total number of attempts and values &lt;= 0 count as 1.
/// </summary>
public class TypedStepInputAndRetryTests
{
    private sealed class ProbeStep(Func<int, StepResult<string>> body) : TypedStep<StepResult<string>, StepResult<string>>("Probe")
    {
        public int Executions { get; private set; }

        protected override Task<StepResult<string>> ExecuteAsync(
            StepResult<string> input, PipelineContext context, int attempt,
            StepResult<string>? lastStepResult, CancellationToken cancellationToken)
        {
            Executions++;
            return Task.FromResult(body(Executions));
        }
    }

    private sealed class ThrowingStep(Exception toThrow) : TypedStep<StepResult<string>, StepResult<string>>("Thrower")
    {
        protected override Task<StepResult<string>> ExecuteAsync(
            StepResult<string> input, PipelineContext context, int attempt,
            StepResult<string>? lastStepResult, CancellationToken cancellationToken)
            => throw toThrow;
    }

    private static Task<IStepResult> Run(IStep step, IStepResult input, IStepResult? last = null) =>
        step.ExecuteAsync(input, new PipelineContext(), 1, last, CancellationToken.None);

    // StepResult<object> is not a StepResult<string>, but its string value converts.
    private static StepResult<object> ConvertibleInput() => new(new EmptyStep("Seed"), "hello");

    [Fact]
    public async Task Step_exception_after_input_conversion_propagates_unchanged()
    {
        var step = new ThrowingStep(new HttpRequestException("boom"));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Run(step, ConvertibleInput()));
        Assert.Equal("boom", ex.Message);
    }

    [Fact]
    public async Task Cancellation_after_input_conversion_propagates_unchanged()
    {
        var step = new ThrowingStep(new OperationCanceledException("cancelled"));

        await Assert.ThrowsAsync<OperationCanceledException>(() => Run(step, ConvertibleInput()));
    }

    [Fact]
    public async Task Convertible_input_still_runs_the_step()
    {
        var step = new ProbeStep(_ => new StepResult<string>(new EmptyStep("x"), "ok"));

        var result = await Run(step, ConvertibleInput());

        Assert.Equal("ok", result.Value);
        Assert.Equal(1, step.Executions);
    }

    [Fact]
    public async Task Non_convertible_input_reports_a_type_error_with_inner_exception_and_readable_names()
    {
        var step = new ProbeStep(_ => new StepResult<string>(new EmptyStep("x"), "ok"));
        // An int value cannot be assigned to StepResult<string>.Value.
        var input = new StepResult<int>(new EmptyStep("Seed"), 5);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(step, input));

        Assert.NotNull(ex.InnerException);
        Assert.Contains("StepResult<String>", ex.Message);
        Assert.Contains("StepResult<Int32>", ex.Message);
        Assert.DoesNotContain("`1", ex.Message);
        Assert.Equal(0, step.Executions);
    }

    [Fact]
    public async Task Unexpected_previous_result_is_reported_as_such_not_as_an_input_problem()
    {
        var step = new ProbeStep(_ => new StepResult<string>(new EmptyStep("x"), "ok"));
        var input = new StepResult<string>(new EmptyStep("Seed"), "in");
        var wrongLast = new StepResult<int>(new EmptyStep("Seed"), 1);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(step, input, wrongLast));

        Assert.Contains("previous result", ex.Message);
        Assert.Contains("' that is not", ex.Message); // the type name and the rest of the sentence used to run together
        Assert.DoesNotContain("expected input type", ex.Message);
        Assert.Equal(0, step.Executions);
    }

    [Fact]
    public async Task MaxRetries_zero_runs_the_step_exactly_once_and_returns_its_success()
    {
        var step = new ProbeStep(_ => new StepResult<string>(new EmptyStep("x"), "ok")) { MaxRetries = 0 };

        var result = await new Pipeline().ExecuteAsync(
            "Test", [step], new StepResult<string>(new EmptyStep("Seed"), "seed"), new PipelineContext());

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal("ok", result.Value);
        Assert.Equal(1, step.Executions);
    }
}
