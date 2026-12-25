using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.Resilience;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AITaskAgent.Tests;

/// <summary>Runs alone: it measures the process-wide count of active timers.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessTimersCollection
{
    public const string Name = "Process-wide timers";
}

/// <summary>
/// Medio/Bajo rows of the 2026-11-15 audit for Abstractions + Core (execution, steps, hooks, resilience).
/// </summary>
[Collection(ProcessTimersCollection.Name)]
public sealed class CoreExecutionAuditFixesTests
{
    private static readonly IServiceProvider NoServices = new ServiceCollection().BuildServiceProvider();

    private static IStepResult Start => new StepResult<string>(new EmptyStep(), "start");

    /// <summary>Returns "{name}-out" and, optionally, schedules next steps.</summary>
    private sealed class EchoStep(string name, Func<IStep[]>? next = null) : StepBase(name, typeof(IStepResult), typeof(IStepResult))
    {
        public IServiceProvider? SeenServices { get; private set; }

        protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        {
            SeenServices = context.ServiceProvider;
            var result = new StepResult<string>(this, $"{Name}-out");
            if (next != null)
            {
                result.NextSteps.AddRange(next());
            }

            return Task.FromResult<IStepResult>(result);
        }
    }

    // ── Pipeline.cs: timeoutCts disposed ────────────────────────────────

    [Fact]
    public async Task A_finished_run_leaves_no_pipeline_timeout_timer_behind()
    {
        const int runs = 200;
        var pipeline = new Pipeline(defaultPipelineTimeout: TimeSpan.FromHours(1), defaultStepTimeout: TimeSpan.FromHours(1));
        await pipeline.ExecuteAsync("warmup", [new EchoStep("a")], Start, new PipelineContext(null, NoServices));

        long before = Timer.ActiveCount;
        for (int i = 0; i < runs; i++)
        {
            await pipeline.ExecuteAsync("timers", [new EchoStep("a")], Start, new PipelineContext(null, NoServices));
        }

        // One leaked timer per run before the fix (the 1-hour pipeline timeout).
        Assert.True(Timer.ActiveCount - before < runs / 2, $"Active timers grew by {Timer.ActiveCount - before} over {runs} runs.");
    }

    // ── Pipeline.cs / PipelineContextFactory: the provider's own factory ─

    private sealed record Marker(string Name);

    private static ServiceProvider BuildProvider(string marker)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
        services.AddLogging();
        services.AddAITaskAgentCore();
        services.AddSingleton(new Marker(marker));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task A_pipeline_from_DI_builds_its_default_context_with_its_own_provider()
    {
        await using ServiceProvider a = BuildProvider("A");
        var pipelineA = a.GetRequiredService<IPipeline>();

        // Built later: the static PipelineContextFactory.Create now points at B's factory.
        await using ServiceProvider b = BuildProvider("B");
        _ = b.GetRequiredService<PipelineContextFactory>();

        var step = new EchoStep("probe");
        await pipelineA.ExecuteAsync("own-provider", [step], Start);

        Assert.Equal("A", step.SeenServices!.GetRequiredService<Marker>().Name);
    }

    // ── StepValidation / Pipeline: unique names in switch cases and NextSteps ─

    [Fact]
    public void Two_steps_with_the_same_name_in_one_switch_case_fail_validation()
    {
        var route = new DeclarativeSwitchStep
        {
            On = "input",
            Cases = { ["a"] = [new EchoStep("x"), new EchoStep("x")] }
        };

        var error = Assert.Throws<InvalidOperationException>(() => StepValidation.ValidateUniqueStepNames([route], "p"));
        Assert.Contains("'x'", error.Message);
    }

    [Fact]
    public void The_same_name_in_two_different_switch_cases_or_outside_the_switch_is_allowed()
    {
        var route = new DeclarativeSwitchStep
        {
            On = "input",
            Cases = { ["a"] = [new EchoStep("x")], ["b"] = [new EchoStep("x")] },
            Default = [new EchoStep("x")]
        };

        StepValidation.ValidateUniqueStepNames([new EchoStep("x2"), route], "p");
    }

    [Fact]
    public async Task Next_steps_with_a_repeated_name_end_the_run_with_an_error_instead_of_skipping_one()
    {
        var second = new EchoStep("dup");
        var parent = new EchoStep("parent", () => [new EchoStep("dup"), second]);

        var result = await new Pipeline().ExecuteAsync("dups", [parent], Start, new PipelineContext(null, NoServices));

        Assert.True(result.HasError);
        Assert.Contains("'dup'", result.Error!.Message);
    }

    // ── ActionStep / DelegatedStep: the step's token ────────────────────

    [Fact]
    public async Task A_delegated_step_with_a_token_is_cut_by_the_step_timeout()
    {
        var step = new DelegatedStep<IStepResult, StepResult<string>>("slow",
            async (self, input, context, attempt, last, cancellationToken) =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return new StepResult<string>(self, "never");
            })
        {
            Timeout = TimeSpan.FromMilliseconds(100),
            MaxRetries = 1
        };

        var run = new Pipeline().ExecuteAsync("timeout", [step], Start, new PipelineContext(null, NoServices));
        var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20)));

        Assert.Same(run, finished);
        Assert.True((await run).HasError);
    }

    [Fact]
    public async Task An_action_step_with_a_token_receives_the_step_token()
    {
        CancellationToken seen = default;
        var step = new ActionStep<IStepResult>("act", (input, context, attempt, last, cancellationToken) =>
        {
            seen = cancellationToken;
            return Task.CompletedTask;
        })
        {
            Timeout = TimeSpan.FromMinutes(5)
        };

        var result = await new Pipeline().ExecuteAsync("act", [step], Start, new PipelineContext(null, NoServices));

        Assert.False(result.HasError, result.Error?.Message);
        Assert.True(seen.CanBeCanceled);
    }

    // ── DefaultStepActivator: a throwing constructor runs once ──────────

    private sealed class ThrowingCtorStep : StepBase
    {
        public static int Calls;

        public ThrowingCtorStep(Marker marker) : base("throwing", typeof(IStepResult), typeof(IStepResult))
        {
            Interlocked.Increment(ref Calls);
            throw new ArgumentException("bad ctor " + marker.Name);
        }

        protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    [Fact]
    public void A_constructor_that_throws_runs_once_and_its_own_exception_propagates()
    {
        var services = new ServiceCollection().AddSingleton(new Marker("m")).BuildServiceProvider();
        ThrowingCtorStep.Calls = 0;

        var error = Assert.Throws<ArgumentException>(() => new DefaultStepActivator().Create(typeof(ThrowingCtorStep), services));

        Assert.Equal("bad ctor m", error.Message);
        Assert.Equal(1, ThrowingCtorStep.Calls);
    }

    private sealed class InvalidOpCtorStep : StepBase
    {
        public static int Calls;

        public InvalidOpCtorStep(Marker marker) : base("invalid-op", typeof(IStepResult), typeof(IStepResult))
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("bad state " + marker.Name);
        }

        protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// An InvalidOperationException from the constructor itself was taken for a resolution failure of
    /// ActivatorUtilities, so the constructor ran a second time in the fallback loop.
    /// </summary>
    [Fact]
    public void A_constructor_that_throws_InvalidOperationException_also_runs_once()
    {
        var services = new ServiceCollection().AddSingleton(new Marker("m")).BuildServiceProvider();
        InvalidOpCtorStep.Calls = 0;

        var error = Assert.Throws<InvalidOperationException>(() => new DefaultStepActivator().Create(typeof(InvalidOpCtorStep), services));

        Assert.Equal("bad state m", error.Message);
        Assert.Equal(1, InvalidOpCtorStep.Calls);
    }

    // ── PipelineMiddlewareRegistry: snapshot ────────────────────────────

    private sealed class PassThroughMiddleware : IPipelineMiddleware
    {
        public Task<IStepResult> InvokeAsync(IStep step, IStepResult input, PipelineContext context,
            Func<CancellationToken, Task<IStepResult>> next, CancellationToken cancellationToken) => next(cancellationToken);
    }

    [Fact]
    public void The_middleware_list_returned_is_a_snapshot()
    {
        var returned = PipelineMiddlewareRegistry.GetMiddlewares();
        int count = returned.Count;

        PipelineMiddlewareRegistry.Register(new PassThroughMiddleware());

        Assert.Equal(count, returned.Count);
    }

    // ── Bajo: GroupStep null, RetryPolicy MaxAttempts <= 0, IStep<,> message ─

    [Fact]
    public void A_group_step_with_a_null_list_throws_ArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new GroupStep("g", null!));
    }

    [Fact]
    public async Task A_retry_policy_with_zero_attempts_runs_the_action_once()
    {
        int calls = 0;
        var policy = new RetryPolicy { MaxAttempts = 0, InitialDelay = TimeSpan.Zero };

        int value = await policy.ExecuteAsync(_ => { calls++; return Task.FromResult(7); });

        Assert.Equal(7, value);
        Assert.Equal(1, calls);
    }

    private sealed class TypedOnly(string name) : IStep<StepResult<string>, StepResult<int>>
    {
        public string Name => name;
        public IResume? Resume => null;
        public Type InputType => typeof(StepResult<string>);
        public Type OutputType => typeof(StepResult<int>);

        public Task<StepResult<int>> ExecuteAsync(StepResult<string> input, PipelineContext context, int Attempt, StepResult<int>? lastStepResult, CancellationToken cancellationToken)
            => Task.FromResult(new StepResult<int>(this, 1));
    }

    [Fact]
    public async Task A_previous_result_of_the_wrong_type_is_not_reported_as_a_wrong_input()
    {
        IStep step = new TypedOnly("typed");
        var input = new StepResult<string>(new EmptyStep(), "ok");
        var wrongLast = new StepResult<string>(new EmptyStep(), "not an int result");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => step.ExecuteAsync(input, new PipelineContext(null, NoServices), 2, wrongLast, CancellationToken.None));

        Assert.Contains("previous result", error.Message);
    }
}
