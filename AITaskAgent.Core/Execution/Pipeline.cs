using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Base;
using AITaskAgent.Core.Execution.Middlewares;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;

namespace AITaskAgent.Core.Execution;

/// <summary>
/// Pipeline executor with middleware composition.
/// Execution order: User middlewares → Observability → Timeout → Retry → Step.
/// Timeout wraps Retry, so the step timeout is GLOBAL across all retry attempts (not per-attempt).
/// Internal middlewares (Observability, Timeout, Retry) are ALWAYS present; user middlewares come from the
/// process-wide <see cref="PipelineMiddlewareRegistry"/>.
/// <c>AddAITaskAgentCore</c> registers it as a singleton <see cref="IPipeline"/>.
/// </summary>
public sealed class Pipeline : PipelineRuntimeBase, IPipeline
{
    private readonly ILogger<Pipeline> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly PipelineOptions _options;
    private readonly PipelineContextFactory? _contextFactory;

    /// <summary>
    /// Default timeout for the entire pipeline execution.
    /// </summary>
    public TimeSpan? DefaultPipelineTimeout { get; }

    /// <summary>
    /// Default timeout for individual steps.
    /// Individual steps can override this via IStep.Timeout.
    /// </summary>
    public TimeSpan? DefaultStepTimeout { get; }

    /// <summary>
    /// Constructor with simplified parameters, independent of DI.
    /// </summary>
    /// <param name="defaultPipelineTimeout">Timeout of a run when the caller passes none.</param>
    /// <param name="defaultStepTimeout">Timeout of a step that declares none.</param>
    /// <param name="loggerFactory">Logger factory; none means no logging.</param>
    /// <param name="contextFactory">
    /// Builds the context of a run started without one. <c>AddAITaskAgent</c> passes the factory of the
    /// same service provider; without it the pipeline uses <see cref="PipelineContextFactory.Create"/>,
    /// the last factory built in the process, which with two service providers may belong to the other one.
    /// </param>
    public Pipeline(
        TimeSpan? defaultPipelineTimeout = null,
        TimeSpan? defaultStepTimeout = null,
        ILoggerFactory? loggerFactory = null,
        PipelineContextFactory? contextFactory = null)
        : base(loggerFactory)
    {
        _contextFactory = contextFactory;
        _loggerFactory = LoggerFactory;
        _logger = _loggerFactory.CreateLogger<Pipeline>();
        _options = new PipelineOptions();

        DefaultPipelineTimeout = defaultPipelineTimeout ?? _options.DefaultPipelineTimeout;
        DefaultStepTimeout = defaultStepTimeout ?? _options.DefaultStepTimeout;
    }

    /// <summary>
    /// Delegate for step execution through middleware chain.
    /// Now includes CancellationToken as parameter to allow timeout middleware to modify it.
    /// </summary>
    private delegate Task<IStepResult> StepExecutor(IStep step, IStepResult input, PipelineContext context, CancellationToken cancellationToken);

    // The suspend/resume keys (pending input, saved state, suspended path, response) live in
    // PipelineResume, so hosts and steps can ask about a suspension without knowing them.
    private static string PendingResumeKey(PipelineContext context) => PipelineResume.PendingResumeKey(context);

    private static string ResumeStateKey(PipelineContext context) => PipelineResume.ResumeStateKey(context);

    // A second, shorter ExecuteAsync overload used to sit here. Because every parameter past the
    // third had a default, the two were ambiguous for any ordinary call, making the short one
    // unreachable - and the long one, which is the IPipeline member everyone actually resolves,
    // never applied DefaultPipelineTimeout. Merged into one: the default is resolved below.

    /// <inheritdoc/>
    public async Task<IStepResult> ExecuteAsync<T>(
        string name,
        IReadOnlyList<IStep> steps,
        T input,
        PipelineContext? context = null,
        TimeSpan? pipelineTimeout = null,
        CancellationToken cancellationToken = default,
        IEnumerable<Func<IProgressEvent, CancellationToken, Task>>? subscribers = null)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(input);
        if (steps.Count == 0)
        {
            throw new ArgumentException("Pipeline must contain at least one step.", nameof(steps));
        }

        StepValidation.ValidateUniqueStepNames(steps, name);

        var isResume = context != null && context.Metadata.ContainsKey(ResumeStateKey(context));

        var currentResult = isResume
            ? (IStepResult)input
            : input is IStepResult stepResult && steps[0].InputType.IsAssignableFrom(input.GetType())
                ? stepResult
                : StepResultFactory.CreateStepResult(steps[0].InputType, new EmptyStep(), input);

        if (context != null && subscribers != null && subscribers.Any())
        {
            // Documented: per-run subscribers only apply to a context the pipeline creates. Say so instead of
            // dropping them silently, since the caller clearly expected them to receive events.
            _logger.LogWarning(
                "Pipeline {PipelineName}: the per-execution subscribers are ignored because a context was passed; " +
                "subscribe to that context's event channel instead.", name);
        }

        context ??= _contextFactory?.NewContext(subscribers) ?? PipelineContextFactory.Create(subscribers: subscribers);

        // Before anything runs: an LLM step handed a base context would otherwise fail halfway
        // through the run, after the steps before it have done their work.
        StepValidation.ValidateRequiredContext(steps, context, name);

        // Attach the engine to the context it is about to run. Composite steps and step loggers
        // reach it from here instead of resolving it from the container.
        context.Runtime = this;

        var logger = _logger;

        // A run that paused between two steps (a SuspensionRequest no step answered itself) has no
        // suspended step to re-run: the input is the answer for whatever comes next, not for a step.
        var isPauseResume = isResume && context.Metadata.ContainsKey(PipelineSuspension.PausedRequestKey(context));

        if (isResume && !isPauseResume)
        {
            context.Metadata[PendingResumeKey(context)] = input;
        }

        List<IPipelineMiddleware> middlewares = new([.. PipelineMiddlewareRegistry.GetMiddlewares(), .. CreateInternalMiddlewares()]);
        var middlewareChain = BuildMiddlewareChain(middlewares);

        // Falling back to the configured default here is what makes DefaultPipelineTimeout mean
        // anything: callers reach this through IPipeline and rarely pass a timeout per run.
        // DefaultPipelineTimeout is never null: the only constructor falls back to PipelineOptions,
        // whose value is a non-nullable TimeSpan.
        var effectiveTimeout = (pipelineTimeout ?? DefaultPipelineTimeout)!.Value;

        CancellationTokenSource timeoutCts = new(effectiveTimeout);
        CancellationTokenSource? linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);
        var pipelineCancellationToken = linkedCts.Token;
        logger.LogDebug("Pipeline {Name} timeout set to {Timeout}", name, effectiveTimeout);

        using var pipelineActivity = Telemetry.StartActivity(
            $"Pipeline.{name}",
            ActivityKind.Internal);
        pipelineActivity?.SetTag(AITaskAgentConstants.TelemetryTags.PipelineName, name);
        pipelineActivity?.SetTag(AITaskAgentConstants.TelemetryTags.CorrelationId, context.CorrelationId);
        pipelineActivity?.SetTag(AITaskAgentConstants.TelemetryTags.PipelineStepCount, steps.Count);
        pipelineActivity?.SetTag(AITaskAgentConstants.TelemetryTags.PipelineTimeoutMs, pipelineTimeout?.TotalMilliseconds ?? DefaultPipelineTimeout?.TotalMilliseconds);

        logger.LogInformation("Pipeline {Name} starting execution with {StepCount} steps, CorrelationId: {CorrelationId}",
            name, steps.Count, context.CorrelationId);

        PipelineRunHooks? runHooks = null;
        try
        {
            // Once-per-run preparations named by the steps (IPipelineRunHook), released in the finally below
            // whatever the outcome. A hook that throws fails the run before any step runs.
            runHooks = await PipelineRunHooks.StartAsync(steps, context, logger, pipelineCancellationToken);

            await context.SendEventAsync(new PipelineStartedEvent
            {
                StepName = name,
                PipelineName = name,
                TotalSteps = steps.Count,
                CorrelationId = context.CorrelationId,
                SchemaVersion = "1.0"
            }, pipelineCancellationToken);

            if (isResume)
            {
                // Read before anything consumes the suspension (ResumePauseAsync, the fast-forward).
                var suspendedPath = PipelineResume.GetSuspendedStepPath(context);
                await context.SendEventAsync(new PipelineResumingEvent
                {
                    StepName = LastSegment(suspendedPath),
                    StepPath = suspendedPath,
                    TargetStepPath = isPauseResume ? null : suspendedPath,
                    CorrelationId = context.CorrelationId,
                    SchemaVersion = "1.0"
                }, pipelineCancellationToken);
            }

            if (Metrics.Enabled)
            {
                Metrics.PipelineExecutions.Add(1,
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.PipelineName, name));
            }

            Stopwatch pipelineStopwatch = Stopwatch.StartNew();

            // An answer that does not match the paused request's schema suspends the run again
            // without running anything: every step up to the pause is finished and cached anyway.
            var rejectedPause = isPauseResume
                ? await ResumePauseAsync(context, (IStepResult)input, logger, pipelineCancellationToken)
                : null;

            currentResult = rejectedPause ?? await ExecuteStepsWithNextStepsAsync(
                steps, currentResult, context, middlewareChain, name, logger, pipelineActivity, pipelineCancellationToken, isBranchScope: false);

            pipelineStopwatch.Stop();
            pipelineActivity?.SetStatus(currentResult.HasError ? ActivityStatusCode.Error : ActivityStatusCode.Ok);

            var isSuspended = currentResult.SuspendInfo != null;
            var success = !currentResult.HasError && !isSuspended;

            if (Metrics.Enabled)
            {
                Metrics.PipelineDuration.Record(pipelineStopwatch.Elapsed.TotalMilliseconds,
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.PipelineName, name),
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.StepSuccess, success));
            }

            logger.LogInformation("Pipeline {Name} completed with status: {Status}, duration: {Duration}ms",
                name, currentResult.HasError ? "Error" : isSuspended ? "Suspended" : "Success", pipelineStopwatch.ElapsedMilliseconds);

            if (isSuspended)
            {
                // Persisting a suspended run is the pipeline's job, not the host's: without it a resume
                // has nothing to load. Before the completion event so "Suspended" is only announced for a
                // run that can be resumed; a failure propagates (a suspension that cannot be saved is lost).
                await PersistSuspendedAsync(context, logger, pipelineCancellationToken);
            }
            else if (isResume && !currentResult.HasError)
            {
                // The resumed run completed: its saved context is no longer needed. A failed run keeps it.
                await DeleteCompletedAsync(context, pipelineCancellationToken);
            }

            await context.SendEventAsync(new PipelineCompletedEvent
            {
                StepName = name,
                PipelineName = name,
                Success = success,
                Duration = pipelineStopwatch.Elapsed,
                ErrorMessage = currentResult.HasError
                    ? currentResult.Error?.Message
                    : isSuspended
                        ? "Suspended awaiting input"
                        : null,
                CorrelationId = context.CorrelationId,
                SchemaVersion = "1.0"
            }, pipelineCancellationToken);

            return currentResult;
        }
        finally
        {
            if (runHooks != null)
            {
                await runHooks.DisposeAsync();
            }

            linkedCts?.Dispose();

            // Its timer stays registered until it fires (the whole pipeline timeout: 60 minutes by default,
            // with or without AddAITaskAgentCore) unless the source is disposed:
            // one live timer per finished run.
            timeoutCts.Dispose();

            // Complete the local channel if it was created specifically for this execution (different from the DI singleton)
            if (context?.EventChannel is IAsyncDisposable asyncDisposable)
            {
                var globalChannel = (IEventChannel?)context.ServiceProvider.GetService(typeof(IEventChannel));
                if (context.EventChannel != globalChannel)
                {
                    await asyncDisposable.DisposeAsync();
                }
            }
        }
    }


    /// <summary>
    /// Saves the context of a suspended run in the registered <see cref="IPipelineContextStorage"/>, keyed by
    /// its correlation id. Without a registered storage (a pipeline built outside DI) it only warns.
    /// Storage exceptions propagate.
    /// </summary>
    private static async Task PersistSuspendedAsync(PipelineContext context, ILogger logger, CancellationToken cancellationToken)
    {
        var storage = context.ServiceProvider.GetService(typeof(IPipelineContextStorage)) as IPipelineContextStorage;
        if (storage is null)
        {
            logger.LogWarning(
                "Pipeline suspended (CorrelationId: {CorrelationId}) but no IPipelineContextStorage is registered; the run cannot be resumed from storage",
                context.CorrelationId);
            return;
        }

        await storage.SaveAsync(context.CorrelationId, context, cancellationToken);
    }

    /// <summary>Removes the saved context of a resumed run that has completed (no-op without a registered storage).</summary>
    private static async Task DeleteCompletedAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        if (context.ServiceProvider.GetService(typeof(IPipelineContextStorage)) is IPipelineContextStorage storage)
        {
            await storage.DeleteAsync(context.CorrelationId, cancellationToken);
        }
    }

    /// <summary>
    /// Pauses the run after <paramref name="step"/> (already cached as completed) because a
    /// <see cref="SuspensionRequest"/> is pending and no step answered it by suspending. The run is
    /// registered as suspended like any other (so <see cref="PipelineResume.IsSuspended"/>, the
    /// storage and the event behave the same), but with no state to restore: the paused request
    /// marks it, and its path is the step after which the run stopped.
    /// </summary>
    private static async Task<IStepResult> PauseAsync(
        IStep step, string stepKey, SuspensionRequest request, PipelineContext context,
        string pipelineName, ILogger logger, CancellationToken cancellationToken)
    {
        PipelineSuspension.ClearOnSuspension(context);
        context.Metadata[ResumeStateKey(context)] = null;
        context.Metadata[PipelineSuspension.PausedRequestKey(context)] = request;
        context.Metadata[PipelineResume.SuspendedStepPathKey(context)] = stepKey;

        logger.LogInformation(
            "Pipeline {Name} paused after step {StepName}: suspension requested by {RequestedBy}.",
            pipelineName, step.Name, request.RequestedBy ?? "(unknown)");
        await SendSuspendedEventAsync(context, step.Name, stepKey, cancellationToken);

        return AwaitingInputResult.FromRequest(step, request);
    }

    /// <summary>
    /// Resuming a run that paused between two steps: checks the answer against the paused request's
    /// schema and, when it matches, makes it the run's answer (<see cref="PipelineSuspension.TryGetResponse"/>)
    /// and clears the suspension, so the run fast-forwards past the cached steps and carries on with
    /// the next one. When it does not match, returns the suspended result to end the run with again.
    /// </summary>
    private static async Task<IStepResult?> ResumePauseAsync(
        PipelineContext context, IStepResult response, ILogger logger, CancellationToken cancellationToken)
    {
        var request = PipelineSuspension.GetPausedRequest(context);
        var path = PipelineResume.GetSuspendedStepPath(context) ?? "";
        var rejection = request is null ? null : await PipelineSuspension.GetRejectionReasonAsync(request, response.Value, logger);

        var stepName = LastSegment(path);
        if (rejection is not null)
        {
            logger.LogInformation("Pipeline paused after {Path}: the response does not match the requested schema; suspending again.", path);
            await SendSuspendedEventAsync(context, stepName, path, cancellationToken);
            return AwaitingInputResult.FromRequest(new EmptyStep(stepName), request!, rejection);
        }

        context.Metadata.TryRemove(PipelineSuspension.PausedRequestKey(context), out _);
        context.Metadata.TryRemove(ResumeStateKey(context), out _);
        context.Metadata.TryRemove(PipelineResume.SuspendedStepPathKey(context), out _);
        context.Metadata[PipelineSuspension.ResponseKey(context)] = response;
        logger.LogDebug("Resuming the run paused after {Path} with the response visible through PipelineSuspension.TryGetResponse", path);

        // No single step takes the answer of a pause: whichever runs next reads it, hence no TargetStepPath.
        await context.SendEventAsync(new PipelineResumedEvent
        {
            StepName = stepName,
            StepPath = path,
            TargetStepPath = null,
            CorrelationId = context.CorrelationId,
            SchemaVersion = "1.0"
        }, cancellationToken);
        return null;
    }

    /// <summary>The last segment of a step path (the step's name); empty for a null path.</summary>
    private static string LastSegment(string? path) =>
        path is null ? "" : path.Contains('/') ? path[(path.LastIndexOf('/') + 1)..] : path;

    private static Task SendSuspendedEventAsync(PipelineContext context, string stepName, string stepKey, CancellationToken cancellationToken) =>
        context.SendEventAsync(new PipelineSuspendedEvent
        {
            StepName = stepName,
            CorrelationId = context.CorrelationId,
            Timestamp = DateTimeOffset.UtcNow,
            TargetStepPath = stepKey,
            IsBranchSuspension = false,
            BranchName = null,
            SchemaVersion = "1.0"
        }, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>
    /// Builds the middleware chain on every call, from the middlewares registered in
    /// <see cref="PipelineMiddlewareRegistry"/> at that moment plus the internal ones. Unlike
    /// <see cref="ExecuteAsync{T}"/>, it applies no pipeline timeout of its own: only the caller's token.
    /// </remarks>
    public override Task<IStepResult> ExecuteStepsWithNextStepsAsync(
        IReadOnlyList<IStep> steps,
        IStepResult currentResult,
        PipelineContext context,
        string pipelineName,
        CancellationToken cancellationToken,
        bool isBranchScope = false)
    {
        List<IPipelineMiddleware> middlewares = new([.. PipelineMiddlewareRegistry.GetMiddlewares(), .. CreateInternalMiddlewares()]);
        var chain = BuildMiddlewareChain(middlewares);
        return ExecuteStepsWithNextStepsAsync(steps, currentResult, context, chain, pipelineName, _logger, null, cancellationToken, isBranchScope);
    }

    private static async Task<IStepResult> ExecuteStepsWithNextStepsAsync(
        IReadOnlyList<IStep> steps,
        IStepResult currentResult,
        PipelineContext context,
        StepExecutor middlewareChain,
        string pipelineName,
        ILogger logger,
        Activity? pipelineActivity,
        CancellationToken cancellationToken,
        bool isBranchScope)
    {
        foreach (var step in steps)
        {
            // Create logging scope for this step
            using (logger.BeginScope(new { Path = context.CurrentStepPath, Step = step.Name, context.CorrelationId }))
            {
                var stepKey = $"{(string.IsNullOrWhiteSpace(context.CurrentStepPath) ? "" : $"{context.CurrentStepPath}/")}{step.Name}";

                // 1. Execute the current step (or fetch from Cache/RAW). The context check repeats
                //    the up-front one for steps it could not see (NextSteps, SwitchStep targets).
                var contextError = StepValidation.GetRequiredContextError(step, context, pipelineName);
                currentResult = contextError is not null
                    ? ErrorStepResult.FromException(new EmptyStep(), new InvalidOperationException(contextError))
                    : await ExecuteStepAsync(
                        step,
                        currentResult,
                        context,
                        middlewareChain,
                        logger,
                        cancellationToken);

                // 2. If it errored or suspended natively, PAUSE execution & BUBBLE up
                //    Notice we DO NOT cache it yet!
                if (currentResult.HasError)
                {
                    pipelineActivity?.SetStatus(ActivityStatusCode.Error, currentResult.Error?.Message);
                    if (currentResult.Error?.OriginalException is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    {
                        // Cancelled on request: not a failure worth an error with its stack.
                        logger.LogInformation("Pipeline {Name} stopped at step {StepName}: cancelled.", pipelineName, step.Name);
                    }
                    else
                    {
                        logger.LogError(currentResult.Error?.OriginalException,
                            "Pipeline {Name} stopped at step {StepName}: {Error}",
                            pipelineName, step.Name, currentResult.Error?.Message);
                    }

                    // A request left by the failed step must not suspend whatever runs next on
                    // this context (a host retrying the run, say).
                    PipelineSuspension.DiscardPendingRequest(context, logger);
                    return currentResult;
                }

                if (currentResult.SuspendInfo != null)
                {
                    // A step that runs its children itself (LoopStep) hands back the suspension a
                    // child already registered. Registering it again here would overwrite the
                    // child's saved state with the container's and cache the container as the
                    // suspended step, so the resume would restore the container and leave the
                    // child waiting forever. The container stays uncached and re-runs on resume.
                    if (PipelineResume.GetSuspendedStepPath(context) is { } registeredPath
                        && registeredPath.StartsWith(stepKey + "/", StringComparison.Ordinal))
                    {
                        return currentResult;
                    }

                    if (step.Resume == null)
                    {
                        throw new InvalidOperationException(
                            $"Step '{step.Name}' returned SuspendInfo but does not implement IResume. " +
                            $"Either implement IResume on the step or remove the SuspendInfo from its result.");
                    }

                    if (isBranchScope)
                    {
                        // ParallelStep does not carry a branch's suspension into its result, so the run will not
                        // stop here (a documented limitation). Recording the resume state in the run's shared
                        // metadata anyway left the context looking suspended after the run had finished, so the
                        // next ExecuteAsync on it was taken for a resume. Only the event is sent, with a warning.
                        logger.LogWarning(
                            "Pipeline {Name}: step {StepName} suspended inside parallel branch {Branch}; suspending inside a " +
                            "ParallelStep branch is not supported, so the run does not stop and the branch ends with the suspended result.",
                            pipelineName, step.Name, context.BranchName);
                    }
                    else
                    {
                        // The state is stored separately in metadata and NOT written to baseResult.Value,
                        // which preserves whatever partial value the step computed.
                        var state = await step.Resume.SaveStateAsync(step);
                        PipelineSuspension.ClearOnSuspension(context);
                        context.Metadata[ResumeStateKey(context)] = state;
                        context.Metadata[PipelineResume.SuspendedStepPathKey(context)] = stepKey;

                        logger.LogInformation("Pipeline {Name} suspended at step {StepName} awaiting human input.", pipelineName, step.Name);
                    }

                    await context.SendEventAsync(new PipelineSuspendedEvent
                    {
                        StepName = step.Name,
                        CorrelationId = context.CorrelationId,
                        Timestamp = DateTimeOffset.UtcNow,
                        TargetStepPath = stepKey,
                        IsBranchSuspension = isBranchScope,
                        // Explicit, not derived from the path: branch paths keep the parent's
                        // prefix, so their first segment is no longer the branch name.
                        BranchName = isBranchScope ? context.BranchName : null,
                        SchemaVersion = "1.0"
                    }, cancellationToken);
                    if (!isBranchScope)
                    {
                        context.StepResults[stepKey] = currentResult;
                    }

                    return currentResult;
                }

                // 3. Process dynamic children (NextSteps)
                if (currentResult.NextSteps.Count > 0)
                {
                    context.AddPathPart(step.Name);

                    // Copy NextSteps and CLEAR them immediately to prevent re-execution on next run cache hits
                    List<IStep> stepsToExecute = currentResult.NextSteps.ToList();
                    currentResult.NextSteps.Clear();

                    // Children decided at run time are not seen by the up-front name check: two with the
                    // same name would share a cache key and the second would get the first one's result
                    // without running.
                    var duplicate = stepsToExecute.GroupBy(s => s.Name).FirstOrDefault(g => g.Count() > 1);
                    if (duplicate is not null)
                    {
                        context.RemovePathPart();
                        var duplicateError = ErrorStepResult.FromException(new EmptyStep(), new InvalidOperationException(
                            $"Pipeline '{pipelineName}': step '{step.Name}' scheduled two steps named '{duplicate.Key}' as its next steps; step names must be unique among them."));
                        pipelineActivity?.SetStatus(ActivityStatusCode.Error, duplicateError.Error?.Message);
                        logger.LogError("{Error}", duplicateError.Error?.Message);
                        return duplicateError;
                    }

                    var childrenResult = await ExecuteStepsWithNextStepsAsync(
                        stepsToExecute.AsReadOnly(),
                        currentResult,
                        context,
                        middlewareChain,
                        pipelineName,
                        logger,
                        pipelineActivity,
                        cancellationToken,
                        isBranchScope);

                    context.RemovePathPart();

                    if (childrenResult.HasError || childrenResult.SuspendInfo != null)
                    {
                        return childrenResult;
                    }

                    // Otherwise, adopt the last child's result to continue standard linear flow
                    currentResult = childrenResult;
                }

                // 4. CACHEO DIFERIDO (DEFERRED CACHE):
                // We reached here ONLY because the step and all its recursive NextSteps finished successfully.
                // We are now safe to commit the step to the DB cache.
                context.StepResults[stepKey] = currentResult;

                // 5. A step that knew nothing about it left a SuspensionRequest (a tool, a hook):
                //    the step is finished and cached, so the run pauses before the next one and the
                //    resume carries on from there. Not inside a parallel branch (TryTakeRequest
                //    refuses there): the request waits for the parallel step to finish.
                if (PipelineSuspension.TryTakeRequest(context, out var request))
                {
                    return await PauseAsync(step, stepKey, request!, context, pipelineName, logger, cancellationToken);
                }

                // 6. Inside a loop, a break ends the iteration here: the steps after it do not run and the
                //    LoopStep sees the BreakStepResult. Outside a loop it is an ordinary result.
                if (context.LoopDepth > 0 && currentResult is BreakStepResult)
                {
                    return currentResult;
                }
            }
        }

        return currentResult;
    }

    /// <summary>
    /// Executes a single step through the pre-built middleware chain.
    /// Acts as a volatile dispatcher: does NOT cache the execution result itself.
    /// </summary>
    private static async Task<IStepResult> ExecuteStepAsync(
        IStep step,
        IStepResult input,
        PipelineContext context,
        StepExecutor middlewareChain,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var key = $"{(string.IsNullOrWhiteSpace(context.CurrentStepPath) ? "" : $"{context.CurrentStepPath}/")}{step.Name}";

            // Check if the step completed (or was suspended) in a prior run
            if (context.StepResults.TryGetValue(key, out var value))
            {
                logger.LogDebug("Using stored result for step {StepName} with key {Key}", step.Name, key);

                if (value.SuspendInfo != null)
                {
                    if (context.Metadata.TryRemove(PendingResumeKey(context), out var pending)
                        && (pending is IStepResult pendingResume)
                        && context.Metadata.TryRemove(ResumeStateKey(context), out var state))
                    {
                        logger.LogDebug("Resuming suspended step {StepName} with IResumeResponse.", step.Name);
                        context.Metadata.TryRemove(PipelineResume.SuspendedStepPathKey(context), out _);
                        if (step.Resume != null)
                        {
                            await step.Resume.RestoreStateAsync(step, state, pendingResume.Value);
                        }

                        // The suspended step has its input and runs again from here.
                        await context.SendEventAsync(new PipelineResumedEvent
                        {
                            StepName = step.Name,
                            StepPath = key,
                            TargetStepPath = key,
                            CorrelationId = context.CorrelationId,
                            SchemaVersion = "1.0"
                        }, cancellationToken);

                        // The response is also visible through the context while the step runs
                        // again (PipelineResume.TryGetResumeResponse): RestoreStateAsync gets no
                        // context, so a step shared by concurrent runs cannot keep it in a field.
                        string responseKey = PipelineResume.ResumeResponseKey(context);
                        context.Metadata[responseKey] = pendingResume;
                        try
                        {
                            return await middlewareChain(step, input, context, cancellationToken);
                        }
                        finally
                        {
                            context.Metadata.TryRemove(responseKey, out _);
                        }
                    }
                    else
                    {
                        return value;
                    }
                }
                else
                {
                    // Completed in a prior run. Results are cached only once the step AND its
                    // NextSteps have all succeeded, so the children already ran - returning them
                    // still attached would run them a second time on resume.
                    value.NextSteps.Clear();
                    return value;
                }
            }

            // Execute the step (either fresh or resumed)
            var result = await middlewareChain(step, input, context, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Step {Step} failed with exception", step.Name);
            return ErrorStepResult.FromException(new EmptyStep(), ex);
        }
    }

    /// <summary>
    /// Builds the middleware chain ONCE. The terminal delegate executes the step.
    /// </summary>
    private static StepExecutor BuildMiddlewareChain(List<IPipelineMiddleware> middlewares)
    {
        // Build chain in reverse order
        StepExecutor chain = (step, input, ctx, ct) => step.ExecuteAsync(input, ctx, 1, null, ct);
        foreach (var middleware in middlewares.AsEnumerable().Reverse())
        {
            var next = chain;
            chain = (step, input, ctx, ct) => middleware.InvokeAsync(
                step,
                input,
                ctx,
                (tokenFromMiddleware) => next(step, input, ctx, tokenFromMiddleware), ct);
        }

        return chain;
    }

    /// <summary>
    /// Creates internal middlewares that are ALWAYS present.
    /// Order: Observability → Timeout → Retry
    /// - Observability: traces/metrics for the entire operation including retries
    /// - Timeout: global timeout for ALL retry attempts
    /// - Retry: terminal middleware, executes step.ExecuteAsync directly (doesn't call next)
    /// </summary>
    private List<IPipelineMiddleware> CreateInternalMiddlewares() =>
    [
        new ObservabilityMiddleware(),
        new TimeoutMiddleware(_loggerFactory.CreateLogger<TimeoutMiddleware>(), DefaultStepTimeout),
        new RetryMiddleware(_loggerFactory.CreateLogger<RetryMiddleware>())
    ];
}