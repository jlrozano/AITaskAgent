using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Hooks;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.Observability.Events;

namespace AITaskAgent.Tests;

/// <summary>
/// The timeout hook (<see cref="ITimeoutAware"/>, <see cref="StepHooks.OnTimeout"/>): when the limit of a step expires the
/// middleware calls it first, with the step's token still alive, and cancels afterwards, unless the hook answers that the step
/// ends by itself. Without a hook nothing changes.
/// </summary>
public class StepTimeoutHookTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StepLimit = TimeSpan.FromMilliseconds(250);

    /// <summary>A step that works until it is told what to return (null: its ordinary result) or its token is cancelled.</summary>
    private sealed class PatientStep : StepBase
    {
        public PatientStep(TimeSpan limit, int failFirst = 0) : base("Patient", typeof(IStepResult), typeof(IStepResult))
        {
            Timeout = limit;
            MaxRetries = failFirst + 1;
            FailFirst = failFirst;
        }

        public int FailFirst { get; }

        public TaskCompletionSource<IStepResult?> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finalized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The token of the attempt that waits.</summary>
        public CancellationToken Token { get; private set; }

        public int Saves;

        protected override async Task<IStepResult> ExecuteAsync(
            IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        {
            if (attempt <= FailFirst)
            {
                return ErrorStepResult.FromMessage(this, "recoverable");
            }

            Token = cancellationToken;
            return await Finish.Task.WaitAsync(cancellationToken) ?? new StepResult<string>(this, "done");
        }

        protected override Task FinalizeAsync(IStepResult result, PipelineContext context, CancellationToken cancellationToken)
        {
            Finalized.TrySetResult();
            return Task.CompletedTask;
        }

        protected override Task<object?> SaveStateAsync()
        {
            Interlocked.Increment(ref Saves);
            return Task.FromResult<object?>("patient-state");
        }
    }

    private static StepResult<string> Seed() => new(new EmptyStep("Seed"), "seed");

    private static Task<IStepResult> Run(PatientStep step, PipelineContext context, TimeSpan? pipelineTimeout = null) =>
        new Pipeline().ExecuteAsync("Test", [step], Seed(), context, pipelineTimeout: pipelineTimeout).WaitAsync(Limit);

    private static void AssertTimedOut(IStepResult result, CapturingChannel channel)
    {
        Assert.True(result.HasError);
        Assert.Equal("Step Patient exceeded its limit of 0 s", result.Error!.Message);
        Assert.IsType<TimeoutException>(result.Error.OriginalException);
        StepTimeoutEvent timedOut = Assert.Single(channel.Events.OfType<StepTimeoutEvent>());
        Assert.Equal(("Patient", StepLimit), (timedOut.StepName, timedOut.ConfiguredTimeout));
    }

    // a --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_step_without_a_hook_is_cut_at_its_limit_and_reported_as_timed_out()
    {
        var channel = new CapturingChannel();
        var step = new PatientStep(StepLimit);

        var result = await Run(step, new PipelineContext(channel));

        AssertTimedOut(result, channel);
        Assert.True(step.Token.IsCancellationRequested);
    }

    // b --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_hook_that_answers_false_is_called_once_with_the_step_token_alive_and_then_the_step_is_cut()
    {
        var channel = new CapturingChannel();
        var context = new PipelineContext(channel);
        var calls = 0;
        bool? stepAlive = null;
        TimeoutArgs? seen = null;

        // The limit covers every attempt: the first one fails and is retried, and the hook is called for the step, once.
        var step = new PatientStep(StepLimit, failFirst: 1);
        step.Hooks = new StepHooks
        {
            OnTimeout = args =>
            {
                Interlocked.Increment(ref calls);
                stepAlive = !step.Token.IsCancellationRequested;
                seen = args;
                return Task.FromResult(false);
            }
        };

        var result = await Run(step, context);

        Assert.Equal(1, calls);
        Assert.True(stepAlive);
        Assert.Same(step, seen!.Step);
        Assert.Same(context, seen.Context);
        Assert.Equal(StepLimit, seen.Timeout);
        Assert.NotEqual(step.Token, seen.CancellationToken);
        Assert.False(seen.CancellationToken.IsCancellationRequested);
        Assert.True(step.Token.IsCancellationRequested);
        AssertTimedOut(result, channel);
    }

    // c --------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_step_that_ends_by_itself_while_the_hook_runs_returns_its_result_whatever_the_hook_answers(bool answer)
    {
        var channel = new CapturingChannel();
        var step = new PatientStep(StepLimit);
        step.Hooks = new StepHooks
        {
            OnTimeout = async args =>
            {
                // A controlled end: the step is told to finish, and the hook returns once it has.
                step.Finish.TrySetResult(null);
                await step.Finalized.Task.WaitAsync(args.CancellationToken);
                return answer;
            }
        };

        var result = await Run(step, new PipelineContext(channel));

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal("done", result.Value);
        Assert.Empty(channel.Events.OfType<StepTimeoutEvent>());
        if (answer)
        {
            Assert.False(step.Token.IsCancellationRequested);
        }
    }

    // d --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_hook_that_answers_true_and_makes_the_step_suspend_leaves_the_run_suspended_with_its_state_saved()
    {
        var channel = new CapturingChannel();
        var context = new PipelineContext(channel);
        var step = new PatientStep(StepLimit);
        step.Hooks = new StepHooks
        {
            OnTimeout = _ =>
            {
                step.Finish.TrySetResult(new AwaitingInputResult(step, "out of time") { SuspendInfo = "patient-out-of-time" });
                return Task.FromResult(true);
            }
        };

        var result = await Run(step, context);

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal("patient-out-of-time", result.SuspendInfo);
        Assert.False(step.Token.IsCancellationRequested);
        Assert.Empty(channel.Events.OfType<StepTimeoutEvent>());

        // The pipeline treated it as any suspension: the step's state was asked for and the run is registered as suspended there.
        Assert.Equal(1, step.Saves);
        Assert.True(PipelineResume.IsSuspended(context));
        Assert.Equal("Patient", PipelineResume.GetSuspendedStepPath(context));
        Assert.Single(channel.Events.OfType<PipelineSuspendedEvent>());
    }

    // e --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_run_timing_out_while_the_hook_runs_cuts_the_hook_and_the_step_as_a_cancellation_of_the_run()
    {
        var channel = new CapturingChannel();
        var step = new PatientStep(StepLimit);
        var hookCut = false;
        step.Hooks = new StepHooks
        {
            OnTimeout = async args =>
            {
                // The hook puts the step's limit off for as long as it runs, but not the run's.
                try
                {
                    await Task.Delay(System.Threading.Timeout.Infinite, args.CancellationToken);
                }
                catch (OperationCanceledException)
                {
                    hookCut = true;
                    throw;
                }

                return true;
            }
        };

        var result = await Run(step, new PipelineContext(channel), pipelineTimeout: StepLimit * 3);

        Assert.True(hookCut);
        Assert.True(step.Token.IsCancellationRequested);
        Assert.True(result.HasError);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Error!.OriginalException);
        Assert.DoesNotContain("exceeded its limit", result.Error.Message, StringComparison.Ordinal);
        Assert.Empty(channel.Events.OfType<StepTimeoutEvent>());
    }

    // f --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_hook_that_throws_counts_as_false_and_the_step_is_cut_as_usual()
    {
        var channel = new CapturingChannel();
        var calls = 0;
        var step = new PatientStep(StepLimit);
        step.Hooks = new StepHooks
        {
            OnTimeout = _ =>
            {
                Interlocked.Increment(ref calls);
                throw new InvalidOperationException("broken hook");
            }
        };

        var result = await Run(step, new PipelineContext(channel));

        Assert.Equal(1, calls);
        Assert.True(step.Token.IsCancellationRequested);
        AssertTimedOut(result, channel);
    }
}
