using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.Resilience;
using AITaskAgent.Support.JSON;
using AITaskAgent.YAML.Schemas;

namespace AITaskAgent.Tests;

/// <summary>Bugs of Core and Yaml fixed for 0.1.0; each test failed before its fix.</summary>
public sealed class CoreReleaseFixesTests
{
    private static StepResult<string> Seed() => new(new EmptyStep("Seed"), "seed");

    private sealed class CountingStep(string name) : StepBase(name, typeof(IStepResult), typeof(StepResult<string>))
    {
        public int Executions;

        protected override Task<IStepResult> ExecuteAsync(
            IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Executions);
            return Task.FromResult<IStepResult>(new StepResult<string>(this, "after"));
        }
    }

    /// <summary>
    /// A BreakStep only took effect as the last step of an iteration: the steps after it ran, replaced its result and
    /// the loop went on to MaxIterations.
    /// </summary>
    [Fact]
    public async Task A_break_in_the_middle_of_a_loop_ends_the_iteration_there()
    {
        CountingStep after = new("After");
        LoopStep loop = new("Loop", [new BreakStep("Stop"), after], maxIterations: 3);

        IStepResult result = await new Pipeline().ExecuteAsync("Test", [loop], Seed(), new PipelineContext());

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal(0, after.Executions);
        Assert.Equal("seed", result.Value);
    }

    /// <summary>Outside a loop a BreakStepResult is an ordinary result: the next step still runs.</summary>
    [Fact]
    public async Task A_break_outside_a_loop_does_not_stop_the_pipeline()
    {
        CountingStep after = new("After");

        IStepResult result = await new Pipeline().ExecuteAsync("Test", [new BreakStep("Stop"), after], Seed(), new PipelineContext());

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal(1, after.Executions);
    }

    /// <summary>Per-run subscribers passed with a context were dropped without a word; now a warning says so.</summary>
    [Fact]
    public async Task Subscribers_ignored_because_of_a_context_are_reported()
    {
        WarningLoggerFactory loggers = new();
        Pipeline pipeline = new(loggerFactory: loggers);

        await pipeline.ExecuteAsync("Test", [new CountingStep("One")], Seed(), new PipelineContext(),
            subscribers: [(_, _) => Task.CompletedTask]);

        Assert.Contains(loggers.Warnings, w => w.Contains("subscribers are ignored", StringComparison.Ordinal));
    }

    /// <summary>A caller's cancellation counted as a failure of the protected call and could open the circuit.</summary>
    [Fact]
    public async Task A_cancellation_does_not_count_as_a_circuit_failure()
    {
        CircuitBreaker breaker = new(failureThreshold: 1, openDuration: TimeSpan.FromMinutes(1));

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => breaker.ExecuteAsync<int>(() => throw new OperationCanceledException()));

        Assert.Equal(CircuitState.Closed, breaker.State);
        Assert.Equal(1, await breaker.ExecuteAsync(() => Task.FromResult(1)));
    }

    /// <summary>A timeout surfaced as a cancellation (as HttpClient does) still counts.</summary>
    [Fact]
    public async Task A_timeout_surfaced_as_a_cancellation_still_counts()
    {
        CircuitBreaker breaker = new(failureThreshold: 1, openDuration: TimeSpan.FromMinutes(1));

        await Assert.ThrowsAsync<TaskCanceledException>(
            () => breaker.ExecuteAsync<int>(() => throw new TaskCanceledException("timeout", new TimeoutException())));

        Assert.Equal(CircuitState.Open, breaker.State);
    }

    /// <summary>Valid JSON whose root is not an object threw from TryGetProperty instead of failing the check.</summary>
    [Theory]
    [InlineData("[1,2]")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    public void Required_properties_on_a_non_object_root_fail_without_throwing(string json)
    {
        (bool valid, string? error) = JsonSchemaValidator.ValidateRequiredProperties(json, "name");

        Assert.False(valid);
        Assert.Contains("not an object", error);
    }

    /// <summary>A blank name with invalid JSON reported the JSON instead of the name.</summary>
    [Fact]
    public async Task A_blank_schema_name_is_rejected_before_the_json_is_parsed()
    {
        SchemaRegistry schemas = new();

        await Assert.ThrowsAsync<ArgumentException>(() => schemas.AddAsync(" ", "{ not json"));
    }
    private sealed class AskingStep(string name) : StepBase(name, typeof(IStepResult), typeof(IStepResult))
    {
        protected override Task<IStepResult> ExecuteAsync(
            IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
            => Task.FromResult<IStepResult>(new AwaitingInputResult(this, "question") { SuspendInfo = "question" });
    }

    /// <summary>
    /// A suspension inside a ParallelStep branch does not stop the run (documented limitation), but the pipeline still
    /// wrote the resume state into the shared metadata: after the run had finished, the context looked suspended and
    /// the next ExecuteAsync on it was taken for a resume.
    /// </summary>
    [Fact]
    public async Task A_suspension_inside_a_parallel_branch_leaves_no_resume_state()
    {
        WarningLoggerFactory loggers = new();
        PipelineContext context = new();
        ParallelStep parallel = new("Fan", new AskingStep("Ask"), new CountingStep("Other"));

        IStepResult result = await new Pipeline(loggerFactory: loggers).ExecuteAsync("Test", [parallel], Seed(), context);

        Assert.Null(result.SuspendInfo);
        Assert.False(AITaskAgent.Core.Execution.PipelineResume.IsSuspended(context));
        Assert.Contains(loggers.Warnings, w => w.Contains("parallel branch", StringComparison.Ordinal));
    }
}
