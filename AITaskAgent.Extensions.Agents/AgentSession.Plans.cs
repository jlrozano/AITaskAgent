using AITaskAgent.Agents.Events;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Conversation.Context;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;

namespace AITaskAgent.Agents;

/// <content>
/// Plans of the principal (<see cref="AgentToolNames.RunPlan"/>) and workflows (<see cref="AgentCoordinatorOptions.WorkflowsDirectory"/>):
/// steps of agents in sequence and in parallel, run by the coordinator itself on the framework's engine.
/// </content>
/// <remarks>
/// <para>
/// <b>A plan is a process.</b> It has an id of its own (<c>p-N</c>), is listed, read, presented, passed as an input and
/// cancelled like any process, and its end wakes the principal once, with the plan's result: that of its last step
/// (several when it ends with a parallel block). It takes no worker slot. Each agent step is a full process of its own
/// (<c>p-N.M</c>, M its place among the agent steps of the plan) that asks the user or the coordinator, takes messages
/// while it runs and has its events, as any other; its end does not wake the principal, it goes on to the next step.
/// </para>
/// <para>
/// <b>Engine.</b> The plan runs as a real <see cref="GroupStep"/> whose children are <see cref="GroupStep"/>s,
/// <see cref="ParallelStep"/>s and agent steps (<see cref="PlanAgentStep"/>), through the pipeline runtime, on a branch
/// of the coordinator's context with a path of its own. The framework hands the output of each step to the next one: an
/// agent step returns the id of its process, a parallel block the ids of all its branches, and the next agent step is
/// launched with those processes as its <c>inputs</c> (verbatim, within <see cref="AgentCoordinatorOptions.MaxInputCharacters"/>).
/// </para>
/// <para>
/// <b>Failure and cancel.</b> The first step that does not complete (it fails, is cancelled, or cannot start) stops the
/// plan: the steps still running or waiting are cancelled with that reason, and the plan fails naming the step. Cancelling
/// the plan cancels its live steps.
/// </para>
/// <para>
/// <b>Rest and drain.</b> A plan whose live steps all wait (for an answer, or held in the queue while draining) does not
/// keep the coordinator from resting or closing: the plan is saved with the flow and, when the flow is restored, it runs
/// again on the engine and every step finds its process (finished, or waiting) by its id, so only what had not started
/// starts. Between two steps, while the engine moves on, the plan counts as working.
/// </para>
/// </remarks>
public sealed partial class AgentSession
{
    private const int OutlineTaskLength = 160;

    // Under _gate: plans the user confirmed and the coordinator's loop has not started yet.
    private readonly List<ApprovedPlan> _approvedPlans = [];

    /// <summary>A plan the user confirmed, with the question that asked and the answer, until the loop starts it.</summary>
    private sealed record ApprovedPlan(AgentPlanInfo Plan, PrincipalQuestion Question, string Answer);

    // ═══════════════════════════════════════════════════════════════════════════
    // RUN_PLAN
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// <see cref="AgentToolNames.RunPlan"/>: reads and checks the plan (or the workflow), then either proposes it to the
    /// user (true: the text ends the principal's turn, as its question) or starts it and returns what started (false).
    /// An error text (false) when anything is not valid: nothing is started.
    /// </summary>
    internal async Task<(bool EndsTurn, string Text)> RunPlanFromToolAsync(JObject args)
    {
        string? workflowName = Text(args, "workflow");
        AgentPlanStep? root;
        string? title = Text(args, "title");
        if (workflowName != null && args["steps"] is { Type: not JTokenType.Null })
        {
            return (false, "Error: give either 'steps' or 'workflow', not both.");
        }

        if (workflowName != null)
        {
            IReadOnlyList<AgentWorkflow> workflows = _coordinator.GetWorkflows(_logger);
            if (workflows.FirstOrDefault(w => string.Equals(w.Name, workflowName, StringComparison.OrdinalIgnoreCase)) is not { } workflow)
            {
                return (false, $"Error: there is no workflow '{workflowName}'."
                    + (workflows.Count == 0 ? " No workflow is available." : " Workflows: " + string.Join(", ", workflows.Select(w => w.Name)) + "."));
            }

            root = workflow.Root;
            title ??= workflow.Description.Length > 0 ? workflow.Description : workflow.Name;
            workflowName = workflow.Name;
        }
        else if (!AgentPlanParser.TryParseSteps(args["steps"], out root, out string? error))
        {
            return (false, $"Error: the plan is not valid: {error} Nothing was started.");
        }

        List<AgentPlanStep> agentSteps = [.. root!.AgentSteps()];
        title ??= $"{agentSteps.Count} agent step(s)";

        // Every agent must exist now: a plan that would fail at its third step is refused before its first.
        Dictionary<string, string> names = new(StringComparer.Ordinal);
        List<string> unknown = [];
        foreach (string agent in agentSteps.Select(s => s.Agent!).Distinct(StringComparer.Ordinal))
        {
            (AgentCatalogEntry? definition, string? problem) = await ResolvePlanAgentAsync(agent);
            if (definition == null)
            {
                unknown.Add($"'{agent}' ({problem!.Replace("Error: ", string.Empty, StringComparison.Ordinal).TrimEnd('.')})");
            }
            else
            {
                names[agent] = definition.Name;
            }
        }

        if (unknown.Count > 0)
        {
            return (false, $"Error: the plan names agents that cannot run: {string.Join("; ", unknown)}. Nothing was started. "
                + $"The agents are: {string.Join(", ", _coordinator.Agents.Where(a => !ReferenceEquals(a, _coordinator.Creator) && !a.DisableModelInvocation).Select(a => a.Name))}"
                + (_factory != null ? $", and those {AgentToolNames.ListAgents} lists as created." : "."));
        }

        root = Canonical(root, names);
        List<string> inputs = [.. Ids(args["inputs"])];
        Dictionary<string, AgentResultRecord> stored = await ReadStoredAsync(NotLocal(inputs));
        lock (_gate)
        {
            if (PlanRefusalLocked(agentSteps.Count) is { } refused)
            {
                return (false, refused);
            }

            if (!ComposeInputsLocked(string.Empty, inputs, stored, out _, out string? inputError))
            {
                return (false, inputError!.Replace("Launch without it", "Run the plan without it", StringComparison.Ordinal)
                    .Replace("Nothing was launched", "Nothing was started", StringComparison.Ordinal));
            }
        }

        string? reserved = await ReserveProcessIdAsync();
        AgentPlanInfo plan;
        bool confirm;
        lock (_gate)
        {
            if (PlanRefusalLocked(agentSteps.Count) is { } refused)
            {
                return (false, refused);
            }

            string planId = TakeProcessIdLocked(reserved);
            plan = new AgentPlanInfo(planId, title, AgentPlanParser.WithProcessIds(root, planId))
            {
                Workflow = workflowName,
                Brief = Text(args, "brief"),
                Inputs = inputs
            };
            confirm = _coordinator.PlanConfirmationFor(agentSteps.Count);
            if (!confirm)
            {
                StartPlanLocked(plan, confirmed: false);
            }
        }

        if (confirm)
        {
            AgentPromptProvider prompts = _coordinator.Prompts;
            string question = prompts.Render(AgentPromptNames.PlanConfirmQuestion, new AgentPromptModels.PlanQuestion(title, Outline(plan.Root)));
            (bool asked, string text) = await AskUserAsync(question, [prompts.Get(AgentPromptNames.PlanOptionRun), prompts.Get(AgentPromptNames.PlanOptionChange)], plan);
            return (asked, text);
        }

        Signal();
        JObject started = new()
        {
            ["processId"] = plan.ProcessId,
            ["kind"] = "plan",
            ["status"] = "running",
            ["steps"] = StepsJson(plan, null),
            ["note"] = "The coordinator runs the steps in order, each with the results of the step before it. End your turn: you are told once, when the whole plan has finished."
        };
        if (plan.Inputs.Count > 0)
        {
            started["inputs"] = new JArray(plan.Inputs.Select(i => (JToken)i));
        }

        return (false, started.ToString(Formatting.None));

        static string? Text(JObject args, string name) =>
            args[name] is { Type: JTokenType.String } token && !string.IsNullOrWhiteSpace(token.ToString()) ? token.ToString().Trim() : null;

        static IEnumerable<string> Ids(JToken? token) => token switch
        {
            JArray array => array.Select(t => t.ToString().Trim()).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal),
            JValue single when !string.IsNullOrWhiteSpace(single.ToString()) => [single.ToString().Trim()],
            _ => []
        };
    }

    /// <summary>The plan with each agent named as the catalog names it (a plan may write it in another case, or as its launch tool).</summary>
    private static AgentPlanStep Canonical(AgentPlanStep step, Dictionary<string, string> names) => step.Kind == AgentPlanStepKind.Agent
        ? step with { Agent = names.GetValueOrDefault(step.Agent!, step.Agent!) }
        : step with { Steps = [.. step.Steps.Select(s => Canonical(s, names))] };

    /// <summary>
    /// The agent of a plan step: an agent of the catalog by its name or its launch tool (ignoring case), else one of the
    /// conversation or of the library, as <see cref="AgentToolNames.LaunchAgent"/> finds it.
    /// </summary>
    private async Task<(AgentCatalogEntry? Agent, string? Error)> ResolvePlanAgentAsync(string name)
    {
        if (_coordinator.Agents.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(a.ToolName, name, StringComparison.OrdinalIgnoreCase)) is { } catalog)
        {
            return catalog.DisableModelInvocation ? (null, ModelRefusal(catalog.Name, catalog.UserInvocable)) : (catalog, null);
        }

        return await ResolveAgentAsync(name);
    }

    /// <summary>Under the lock: why a plan of <paramref name="agentSteps"/> agent steps cannot start now, or null.</summary>
    private string? PlanRefusalLocked(int agentSteps)
    {
        if (_closed || _principalStopped)
        {
            return "Error: the coordinator is closing; no plan can run.";
        }

        if (_draining)
        {
            return "Error: the time limit of this run is up and the coordinator is closing it; no plan can start now. "
                + "End your turn: the flow keeps its state and goes on when it is resumed.";
        }

        int limit = _coordinator.Options.MaxTotalAgents;
        int launched = _order.Count(p => p.CommandId == null && p.LaunchCommandId == null && p.Plan == null);
        return launched + agentSteps > limit
            ? $"Error: the plan has {agentSteps} agent steps and this flow can launch {Math.Max(0, limit - launched)} more agents (its limit is {limit}). Nothing was started: make the plan smaller."
            : null;
    }

    /// <summary>The plan as the user reads it in the question that asks to confirm it: one line per agent step.</summary>
    private string Outline(AgentPlanStep root)
    {
        AgentPromptProvider prompts = _coordinator.Prompts;
        List<string> lines = [];
        Walk(root, string.Empty, parallel: false);
        return string.Join("\n", lines);

        void Walk(AgentPlanStep step, string number, bool parallel)
        {
            switch (step.Kind)
            {
                case AgentPlanStepKind.Agent:
                    lines.Add(prompts.Render(AgentPromptNames.PlanOutlineItem, new AgentPromptModels.PlanOutlineItem(
                        number, step.Agent!, parallel ? prompts.Get(AgentPromptNames.PlanOutlineParallel) : string.Empty, Flat(step.Task!, OutlineTaskLength))));
                    break;
                case AgentPlanStepKind.Group:
                    for (int i = 0; i < step.Steps.Count; i++)
                    {
                        string place = (i + 1).ToString(CultureInfo.InvariantCulture);
                        Walk(step.Steps[i], number.Length == 0 ? place : number + "." + place, parallel: false);
                    }

                    break;
                default:
                    for (int i = 0; i < step.Steps.Count; i++)
                    {
                        string letter = i < 26 ? ((char)('a' + i)).ToString() : "-" + (i + 1).ToString(CultureInfo.InvariantCulture);
                        Walk(step.Steps[i], (number.Length == 0 ? "1" : number) + letter, parallel: true);
                    }

                    break;
            }
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // CONFIRMATION
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Under the lock, for the answer to a question that proposed a plan: the run option starts it (true: the message
    /// is not for the principal); anything else leaves a note for the principal, which receives the message (false).
    /// </summary>
    private bool TryApprovePlanLocked(PrincipalQuestion question, string answer)
    {
        AgentPlanInfo plan = question.Plan!;
        if (IsRunAnswer(answer))
        {
            _approvedPlans.Add(new ApprovedPlan(plan, question, answer));
            return true;
        }

        _principalNotes.Add(_coordinator.Prompts.Render(AgentPromptNames.NotePlanDeclined,
            new AgentPromptModels.PlanNote(plan.ProcessId, plan.Title, AgentToolNames.RunPlan)));
        return false;
    }

    /// <summary>Whether an answer is the run option: the same text, ignoring case, spaces and the punctuation around it.</summary>
    private bool IsRunAnswer(string answer)
    {
        static string Plain(string text) => text.Trim().Trim('.', '!', '¡', '…', '"', '\'', '«', '»', ' ').ToLowerInvariant();
        return Plain(answer) == Plain(_coordinator.Prompts.Get(AgentPromptNames.PlanOptionRun));
    }

    /// <summary>Under the lock: the plans the user confirmed that the loop has to start (empty once the session is closing).</summary>
    private List<ApprovedPlan> ApprovedPlansLocked() => _closed ? [] : [.. _approvedPlans];

    /// <summary>
    /// The coordinator's loop starts the plans the user confirmed: for each, the event of the answer (the question is
    /// closed by it, and the principal is not woken), then the plan, with a note the principal reads when it is next woken.
    /// </summary>
    private async Task StartApprovedPlansAsync(List<ApprovedPlan> approved, CancellationToken token)
    {
        // What the storage holds for the question that was just closed goes first.
        await SyncSavedQuestionAsync(token);
        foreach (ApprovedPlan item in approved)
        {
            _logger.LogInformation("Coordinator {Step}: the user confirmed the plan of question {QuestionId} (flow {FlowId}).",
                CoordinatorName, item.Question.QuestionId, FlowId);
            _logger.LogTrace("Answer to question {QuestionId}: {Answer}", item.Question.QuestionId, item.Answer);
            await _context.SendEventAsync(new CoordinatorAnsweredEvent
            {
                StepName = CoordinatorName,
                CorrelationId = FlowId,
                StepPath = PrincipalPath(item.Question.Activation),
                QuestionId = item.Question.QuestionId,
                Answer = item.Answer
            }, CancellationToken.None);

            lock (_gate)
            {
                _approvedPlans.Remove(item);
                if (_closed)
                {
                    continue;
                }

                StartPlanLocked(item.Plan, confirmed: true);
                _principalNotes.Add(_coordinator.Prompts.Render(AgentPromptNames.NotePlanApproved,
                    new AgentPromptModels.PlanNote(item.Plan.ProcessId, item.Plan.Title, AgentToolNames.RunPlan)));
            }

            _logger.LogInformation("Coordinator {Step}: the user confirmed plan {ProcessId}; it starts (flow {FlowId}).", CoordinatorName, item.Plan.ProcessId, FlowId);
        }

        Signal();
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // RUNNING A PLAN
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Under the lock: registers the plan's process and starts its task.</summary>
    private AgentProcess StartPlanLocked(AgentPlanInfo info, bool confirmed)
    {
        AgentProcess plan = new(info.ProcessId, _coordinator.PlanEntry, info.Title, NewConversation(), _cancellation.Token)
        {
            Plan = new PlanRun(info),
            Inputs = info.Inputs,
            TraceParent = AgentTelemetry.LaunchContext(_traceContext)
        };
        plan.Activations = 1;
        _processes[plan.ProcessId] = plan;
        _order.Add(plan);
        SaveRecordLocked(plan);
        TrackLocked(Task.Run(() => RunPlanAsync(plan, confirmed, restarted: false)));
        return plan;
    }

    /// <summary>
    /// The task of a plan: its steps on the framework's engine, then its end (completed with the result of its last step,
    /// failed naming the step that did not complete, or cancelled). Never throws. A flow closed keeping its state
    /// (<see cref="TryClose"/>) leaves the plan as it was saved: the restored flow runs it again.
    /// </summary>
    private async Task RunPlanAsync(AgentProcess plan, bool confirmed, bool restarted)
    {
        PlanRun run = plan.Plan!;
        IStepResult? result = null;
        Exception? thrown = null;
        string? prefix = null;
        try
        {
            if (!restarted)
            {
                _logger.LogInformation("Coordinator {Step}: plan {ProcessId} started (confirmed by the user: {Confirmed}, flow {FlowId}).",
                    CoordinatorName, plan.ProcessId, confirmed, FlowId);
                await _context.SendEventAsync(new AgentStartedEvent
                {
                    StepName = CoordinatorName,
                    CorrelationId = FlowId,
                    StepPath = ActivationPath(plan, 1),
                    ProcessId = plan.ProcessId,
                    AgentName = AgentPlanEvents.PlanAgentName,
                    Task = plan.Task,
                    Activation = 1,
                    Inputs = plan.Inputs
                }, CancellationToken.None);
                await _context.SendEventAsync(new AgentPlanStartedEvent
                {
                    StepName = CoordinatorName,
                    CorrelationId = FlowId,
                    StepPath = ActivationPath(plan, 1),
                    ProcessId = plan.ProcessId,
                    AgentName = AgentPlanEvents.PlanAgentName,
                    Plan = run.Info,
                    Confirmed = confirmed
                }, CancellationToken.None);
            }
            else
            {
                _logger.LogInformation("Coordinator {Step}: plan {ProcessId} runs again after the flow was restored; its finished steps keep their results (flow {FlowId}).",
                    CoordinatorName, plan.ProcessId, FlowId);
            }

            // A branch of the coordinator's context, as a worker's: its own conversation and path (with this execution's
            // id, so a restored flow never finds the cached steps of the one that saved it), and a suspension request
            // of a step does not suspend it.
            LlmPipelineContext context = _workerTemplate.CloneForBranch() with { Conversation = NewConversation() };
            context.BranchName = $"{CoordinatorName}/{plan.ProcessId}";
            context.AddPathPart($"{CoordinatorName}/{_runId}/{plan.ProcessId}");
            prefix = context.CurrentStepPath + "/";
            result = await _runtime.ExecuteStepsWithNextStepsAsync(
                [BuildPlanStep(plan, run.Info.Root)],
                new StepResult<string>(_coordinator, string.Join("\n", run.Info.Inputs)),
                context,
                CoordinatorName,
                plan.Cancellation.Token,
                isBranchScope: true);
        }
        catch (Exception ex)
        {
            thrown = ex;
        }
        finally
        {
            // The engine caches each step it ran in the run's results; nothing reads them again (a restored flow runs
            // under another path), so they do not stay in the context a storage would keep.
            if (prefix != null)
            {
                foreach (string key in _context.StepResults.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                {
                    _context.StepResults.TryRemove(key, out _);
                }
            }
        }

        try
        {
            await SettlePlanAsync(plan, result, thrown);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Coordinator {Step}: plan {ProcessId} could not be settled (flow {FlowId}).", CoordinatorName, plan.ProcessId, FlowId);
        }
    }

    /// <summary>A plan step as a step of the framework: an agent step, or a group or parallel block of them.</summary>
    private IStep BuildPlanStep(AgentProcess plan, AgentPlanStep step) => step.Kind switch
    {
        AgentPlanStepKind.Agent => new PlanAgentStep(this, plan, step),
        AgentPlanStepKind.Group => new GroupStep(PlanRun.StepName(step), [.. step.Steps.Select(s => BuildPlanStep(plan, s))])
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        },
        _ => new ParallelStep(PlanRun.StepName(step), [.. step.Steps.Select(s => BuildPlanStep(plan, s))])
        {
            // Its branches wait for their processes, which may wait for the user.
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        }
    };

    /// <summary>The end of a plan, decided under the lock on what happened: who cancelled it, which step failed, or its result.</summary>
    private async Task SettlePlanAsync(AgentProcess plan, IStepResult? result, Exception? thrown)
    {
        PlanRun run = plan.Plan!;
        AgentProcessState state;
        string? error = null;
        string? text = null;
        List<AgentProcess> leftovers;
        lock (_gate)
        {
            if (_closedState != null || plan.IsFinal)
            {
                return;
            }

            leftovers = [.. _order.Where(c => c.PlanId == plan.ProcessId && !c.IsFinal)];
            if (plan.CancelReason != null || plan.CancelledByPrincipal)
            {
                state = AgentProcessState.Cancelled;
                error = plan.CancelReason ?? "cancelled by the coordinator";
            }
            else if (run.Failure is { } failure)
            {
                state = AgentProcessState.Failed;
                error = FailureText(failure);
            }
            else if (_closed || _cancellation.IsCancellationRequested)
            {
                state = AgentProcessState.Cancelled;
                error = "cancelled: the coordinator ended";
            }
            else if (thrown != null || result is null || result.HasError)
            {
                state = AgentProcessState.Failed;
                error = "the plan failed: " + (thrown?.Message ?? result?.Error?.Message ?? "the engine returned no result");
            }
            else
            {
                state = AgentProcessState.Completed;
                text = PlanResultLocked(run, result);
            }
        }

        foreach (AgentProcess child in leftovers)
        {
            await CancelPlanChildAsync(child, $"cancelled: plan {plan.ProcessId} ended");
        }

        lock (_gate)
        {
            if (_closedState != null || plan.IsFinal)
            {
                return;
            }

            EndLocked(plan, state, error, text);
        }

        Signal();
        await SendCompletedEventAsync(plan);
    }

    /// <summary>Under the lock: the result of a plan, from what its last step produced (each result verbatim; several with a header each).</summary>
    private string PlanResultLocked(PlanRun run, IStepResult result)
    {
        List<AgentProcess> last = [.. run.InputIds(result).Select(id => _processes.GetValueOrDefault(id)).OfType<AgentProcess>()];
        if (last.Count == 1)
        {
            return last[0].Result ?? string.Empty;
        }

        return string.Join("\n\n", last.Select(p => _coordinator.Prompts.Render(AgentPromptNames.PlanResultItem,
            new AgentPromptModels.PlanResultItem(p.PlanStepId ?? p.ProcessId, p.ProcessId, p.Definition.Name, (p.Result ?? string.Empty).TrimEnd()))));
    }

    private static string FailureText((string StepId, string? ProcessId, string Reason) failure) =>
        $"step '{failure.StepId}'" + (failure.ProcessId != null ? $" (process {failure.ProcessId})" : string.Empty)
        + $" did not complete: {failure.Reason}. The rest of the plan was cancelled; the steps that completed keep their results.";

    /// <summary>
    /// One agent step of a plan, called by the framework (<see cref="PlanAgentStep"/>): starts its process with the
    /// results of the step before as inputs (or finds it, when the plan runs again after a restore), waits until it ends
    /// and returns its id. A step that does not complete records the failure of the plan and stops it.
    /// </summary>
    internal async Task<IStepResult> RunPlanStepAsync(AgentProcess plan, AgentPlanStep step, IStep frameworkStep, IStepResult input, CancellationToken cancellationToken)
    {
        PlanRun run = plan.Plan!;
        string processId = step.ProcessId!;
        AgentProcess? child;
        lock (_gate)
        {
            child = _processes.GetValueOrDefault(processId);
        }

        if (child == null)
        {
            List<string> ids = run.InputIds(input);
            (AgentCatalogEntry? definition, string? problem) = await ResolvePlanAgentAsync(step.Agent!);
            Dictionary<string, AgentResultRecord> stored = await ReadStoredAsync(NotLocal(ids));
            string task = run.Info.Brief is { } brief
                ? _coordinator.Prompts.Render(AgentPromptNames.PlanBrief, new AgentPromptModels.PlanBrief(brief, step.Task!))
                : step.Task!;
            string? failure = null;
            lock (_gate)
            {
                if (_closedState != null)
                {
                    // Closed keeping its state: the restored flow starts this step.
                    throw new OperationCanceledException(cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (_closed)
                {
                    failure = "the coordinator is closing";
                }
                else if (definition == null)
                {
                    failure = problem!.Replace("Error: ", string.Empty, StringComparison.Ordinal);
                }
                else
                {
                    task = AgentFactory.PlainToolNames(task, definition.Step);
                    if (!ComposeInputsLocked(task, ids, stored, out string message, out string? inputError))
                    {
                        failure = inputError!.Replace("Error: ", string.Empty, StringComparison.Ordinal);
                    }
                    else
                    {
                        child = new AgentProcess(processId, definition, task, NewConversation(), _cancellation.Token)
                        {
                            Inputs = ids,
                            PlanId = plan.ProcessId,
                            PlanStepId = step.Id,

                            // Under what launched the plan, not under the step whose end brings this one.
                            TraceParent = plan.TraceParent
                        };
                        _processes[processId] = child;
                        _order.Add(child);

                        // A slot or the queue, as any re-activation: the limit of concurrent agents holds for plans too,
                        // and while draining the step waits in the queue the state of the close keeps.
                        StartOrQueueLocked(child, new Activation(message, null, null, false));
                        SaveRecordLocked(child);
                    }
                }

                if (failure != null)
                {
                    run.Failure ??= (step.Id, null, $"it could not start ({failure.TrimEnd('.')})");
                }
            }

            Signal();
            if (failure != null)
            {
                StopPlan(plan);
                return ErrorStepResult.FromMessage(frameworkStep, $"Step '{step.Id}' of plan {plan.ProcessId} could not start: {failure}");
            }
        }

        bool final;
        lock (_gate)
        {
            final = child!.IsFinal;
        }

        if (!final)
        {
            try
            {
                await child!.Finished.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                string reason;
                lock (_gate)
                {
                    if (_closedState != null)
                    {
                        // Closed keeping its state: the step stays as it was saved.
                        throw;
                    }

                    reason = run.Failure is { } failed
                        ? $"cancelled: plan {plan.ProcessId} stopped because step '{failed.StepId}' did not complete"
                        : plan.CancelReason != null || plan.CancelledByPrincipal
                            ? $"cancelled: plan {plan.ProcessId} was cancelled"
                            : "cancelled: the coordinator ended";
                }

                await CancelPlanChildAsync(child!, reason);
                throw;
            }
        }

        AgentProcessState state;
        string? error;
        lock (_gate)
        {
            state = child!.State;
            error = child.Error;
            if (state != AgentProcessState.Completed)
            {
                run.Failure ??= (step.Id, child.ProcessId, $"agent '{child.Definition.Name}' ended {StatusText(state)}" + (error != null ? $" ({error})" : string.Empty));
            }
        }

        if (state == AgentProcessState.Completed)
        {
            return new StepResult<string>(frameworkStep, child!.ProcessId);
        }

        StopPlan(plan);
        return ErrorStepResult.FromMessage(frameworkStep, $"Step '{step.Id}' of plan {plan.ProcessId} ({child!.ProcessId}) ended {StatusText(state)}: {error}");
    }

    /// <summary>Stops the other steps of a plan whose step did not complete (its failure is already recorded).</summary>
    private void StopPlan(AgentProcess plan)
    {
        try
        {
            plan.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The session has already been closed.
        }
    }

    /// <summary>
    /// Cancels a live step of a plan that stopped: one that waits or is queued ends at once, one that runs has its token
    /// cancelled and is awaited, so its end comes before the plan's. Nothing changes in a flow closed keeping its state.
    /// </summary>
    private async Task CancelPlanChildAsync(AgentProcess child, string reason)
    {
        AgentProcess? ended = null;
        CancellationTokenSource? running = null;
        lock (_gate)
        {
            if (child.IsFinal || _closedState != null)
            {
                return;
            }

            child.CancelReason ??= reason;
            if (child.IsWaiting || child.State == AgentProcessState.Queued)
            {
                EndLocked(child, AgentProcessState.Cancelled, child.CancelReason);
                ended = child;
            }
            else
            {
                running = child.Cancellation;
            }
        }

        if (ended != null)
        {
            Signal();
            await SendCompletedEventAsync(ended);
            return;
        }

        try
        {
            running!.Cancel();
            await child.Finished.Task.WaitAsync(_cancellation.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The session is closing: the worker ends with it.
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // WHAT A LIVE PLAN MEANS FOR THE FLOW
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Under the lock: a plan is alive (or confirmed and about to start): the flow does not end.</summary>
    private bool LivePlansLocked() => _approvedPlans.Count > 0 || _order.Exists(p => p.Plan != null && !p.IsFinal);

    /// <summary>
    /// Under the lock: a plan is working, so the coordinator is neither at rest nor drained: one is about to start, or
    /// a live one has no live step that waits (for an answer, or in the queue): it is running a step, or moving between two.
    /// </summary>
    private bool PlanBusyLocked() =>
        _approvedPlans.Count > 0 || _order.Exists(p => p.Plan != null && !p.IsFinal && !PlanSettledLocked(p));

    private bool PlanSettledLocked(AgentProcess plan)
    {
        List<AgentProcess> live = [.. _order.Where(c => c.PlanId == plan.ProcessId && !c.IsFinal)];
        return live.Count > 0 && live.TrueForAll(c => c.IsWaiting || c.State == AgentProcessState.Queued);
    }

    /// <summary>Under the lock: the agent steps of a plan with the state of the process of each one (not started yet: <c>pending</c>).</summary>
    private JArray StepsJson(AgentPlanInfo plan, AgentProcess? process) => new(plan.Root.AgentSteps().Select(s =>
    {
        AgentProcess? child = _processes.GetValueOrDefault(s.ProcessId!);
        return new JObject
        {
            ["step"] = s.Id,
            ["agent"] = s.Agent,
            ["processId"] = s.ProcessId,
            ["status"] = child != null ? StatusText(child.State) : process?.IsFinal == true ? "not_run" : "pending"
        };
    }));
}
