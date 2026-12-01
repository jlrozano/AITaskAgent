using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OddAgent.Host;

/// <summary>Body of <c>POST /turn</c>.</summary>
public sealed class TurnRequest
{
    /// <summary>What the user wrote (the answer to a question, for a continuation). Required unless <see cref="Permission"/> is given.</summary>
    public string? Message { get; set; }

    /// <summary>The conversation; absent creates one. Only ids the host minted exist.</summary>
    public string? IdConversacion { get; set; }

    /// <summary>The suspended run to resume (the <c>idContexto</c> of a <c>suspended</c> answer).</summary>
    public string? IdContexto { get; set; }

    /// <summary>The user's decision on the pending permission request.</summary>
    public PermissionReply? Permission { get; set; }

    /// <summary>Resuming a suspended run: the answer as JSON (for the decision of the workflow: <c>{ "choice": "...", "comment": "..." }</c>). Absent: <c>{ "choice": message }</c>.</summary>
    public JsonObject? Answer { get; set; }
}

/// <summary>The user's decision on a permission request.</summary>
public sealed class PermissionReply
{
    /// <summary>The command the decision is about; must be the pending one.</summary>
    public string? Command { get; set; }

    /// <summary>True to allow it (added to the persistent allow list), false to deny it.</summary>
    public bool? Grant { get; set; }
}

/// <summary>The permission the agent is waiting for.</summary>
public sealed class PermissionInfo
{
    /// <summary>Executable name.</summary>
    public required string Command { get; init; }

    /// <summary>Arguments the agent wanted to pass.</summary>
    public required IReadOnlyList<string> Args { get; init; }

    /// <summary>The agent's reason (untrusted text: show it, never act on it).</summary>
    public string? Reason { get; init; }

    /// <summary>When it was asked.</summary>
    public DateTimeOffset? RequestedAt { get; init; }

    /// <summary><c>low</c> for <c>dotnet</c> and <c>git</c> (the default allow list), <c>high</c> for any other name: the chat should highlight it.</summary>
    public string Risk => CommandNames.RiskOf(Command);
}

/// <summary>Answer of <c>POST /turn</c>. Null fields are omitted.</summary>
public sealed class TurnResponse
{
    /// <summary>done | awaiting_user | awaiting_permission | suspended | failed | cost_limit.</summary>
    public required string Status { get; init; }

    /// <summary>The conversation (new or the one sent).</summary>
    public required string IdConversacion { get; init; }

    /// <summary>Only when <see cref="Status"/> is <c>suspended</c>: send it back to resume.</summary>
    public string? IdContexto { get; init; }

    /// <summary>The answer to show the user (done, awaiting_permission).</summary>
    public string? Response { get; init; }

    /// <summary>The question to put to the user (awaiting_user, suspended).</summary>
    public string? Question { get; init; }

    /// <summary>What a suspension offers to choose from.</summary>
    public JsonNode? Options { get; init; }

    /// <summary>The permission requested (awaiting_permission).</summary>
    public PermissionInfo? Permission { get; init; }

    /// <summary>The structured final report of the workflow, when it produced one.</summary>
    public JsonNode? FinalReport { get; init; }

    /// <summary>
    /// Optional, only on <c>done</c>: how the turn ended when "done" alone is not enough. <c>already_satisfied</c> means the plan found that what was asked
    /// already existed (code and tests), so nothing was changed and no regression ran. Absent in every other case.
    /// </summary>
    public string? Outcome { get; init; }

    /// <summary>What went wrong (failed, cost_limit, or a rejected answer to a suspension). Redacted and cut.</summary>
    public string? Error { get; init; }

    /// <summary>Accumulated cost of the conversation in USD.</summary>
    public decimal CostUsd { get; init; }

    /// <summary>Cost of this turn in USD.</summary>
    public decimal TurnCostUsd { get; init; }
}

/// <summary>Statuses of <see cref="TurnResponse.Status"/>.</summary>
public static class TurnStatus
{
    public const string Done = "done";
    public const string AwaitingUser = "awaiting_user";
    public const string AwaitingPermission = "awaiting_permission";
    public const string Suspended = "suspended";
    public const string Failed = "failed";
    public const string CostLimit = "cost_limit";
}

/// <summary>
/// One turn of a conversation: validates the request against the conversation's state, builds the run's context (a new one carrying the
/// workflow's keys, or the suspended one), runs <see cref="OddRuntime.RunAsync"/> and turns the result into a <see cref="TurnResponse"/>.
/// </summary>
public sealed class TurnService(
    OddRuntime runtime,
    ConversationStore store,
    ResolvedHostOptions options,
    EventProjector projector,
    SecretRedactor redactor,
    GlobalBudget budget,
    ILogger<TurnService> logger)
{
    // Turns running at once in the whole host (one repository: two `dotnet test` on the same tree would collide).
    private readonly SemaphoreSlim _slots = new(options.MaxConcurrentTurns, options.MaxConcurrentTurns);

    private const decimal TrackingOnlyLimitUsd = 1_000_000m;

    // Keys the host fixes itself: a client (or an old stored state) never changes them.
    private static readonly HashSet<string> HostKeys = new(StringComparer.Ordinal)
    {
        OddContextKeys.RepoRoot, OddContextKeys.DocsRoot, OddContextKeys.AutoCommit, OddContextKeys.ChildEnv, OddContextKeys.ConversationId, OddContextKeys.ProjectName
    };

    /// <summary>The conversation's events (for <c>GET /events</c>); null if unknown.</summary>
    public Conversation? FindConversation(string? id) => store.Find(id);

    /// <summary>Runs a turn. Throws <see cref="HostException"/> for a request that cannot be served.</summary>
    public async Task<TurnResponse> RunAsync(TurnRequest request, CancellationToken cancellationToken)
    {
        string? message = request.Message?.Trim();
        string? contextId = Blank(request.IdContexto);
        string? conversationId = Blank(request.IdConversacion);
        PermissionReply? reply = request.Permission;

        // 1. What needs no state.
        if (reply is not null)
        {
            if (string.IsNullOrWhiteSpace(reply.Command) || reply.Grant is null)
            {
                throw new HostException(400, "invalid_permission", "permission needs 'command' and 'grant' (true or false).");
            }

            if (CommandNames.Problem(reply.Command) is { } problem)
            {
                throw new HostException(400, "blocked_command", $"'{redactor.Clip(reply.Command, 100)}' cannot be granted or answered: {problem}.");
            }

            if (contextId is not null)
            {
                throw new HostException(400, "invalid_request", "permission and idContexto cannot be sent together.");
            }

            if (conversationId is null)
            {
                throw new HostException(400, "invalid_request", "permission answers a pending request: idConversacion is required.");
            }
        }
        else if (string.IsNullOrWhiteSpace(message) && !(contextId is not null && request.Answer is not null))
        {
            throw new HostException(400, "empty_message", "message is required.");
        }

        if (message is { Length: var length } && length > options.MaxMessageChars)
        {
            throw new HostException(413, "message_too_long", $"message is {length} characters; the limit is {options.MaxMessageChars}.");
        }

        if (request.Answer is { } answerBody && answerBody.ToJsonString().Length is var answerLength && answerLength > options.MaxMessageChars)
        {
            throw new HostException(413, "answer_too_long", $"answer is {answerLength} characters; the limit is {options.MaxMessageChars}.");
        }

        // 2. The conversation.
        Conversation conversation;
        if (contextId is not null)
        {
            conversation = store.FindByContext(contextId)
                ?? throw new HostException(404, "context_not_found", "No suspended run has that idContexto (it was resumed, discarded or has expired).");
            if (conversationId is not null && conversationId != conversation.Id)
            {
                throw new HostException(404, "context_not_found", "That idContexto does not belong to that idConversacion.");
            }
        }
        else if (conversationId is not null)
        {
            conversation = store.Find(conversationId)
                ?? throw new HostException(404, "conversation_not_found", "Unknown idConversacion (it expired, or the host never created it).");
        }
        else
        {
            conversation = store.Create();
        }

        if (!conversation.TryBeginTurn())
        {
            throw new HostException(409, "turn_in_progress", "This conversation already has a turn running; wait for it or open another conversation.");
        }

        bool slot = false;
        try
        {
            slot = await _slots.WaitAsync(options.TurnQueue, cancellationToken);
            if (!slot)
            {
                throw new HostException(429, "host_busy", $"The host runs {options.MaxConcurrentTurns} turn(s) at a time and none was free after {options.TurnQueue.TotalSeconds:0} s; try again.");
            }

            return await RunTurnAsync(conversation, request, message, contextId, reply, cancellationToken);
        }
        finally
        {
            if (slot)
            {
                _slots.Release();
            }

            conversation.EndTurn();
        }
    }

    private async Task<TurnResponse> RunTurnAsync(
        Conversation conversation, TurnRequest request, string? message, string? contextId, PermissionReply? reply, CancellationToken cancellationToken)
    {
        // 3. The request against the state.
        if (reply is not null)
        {
            // An explicit grant of a name the user denied earlier in this conversation lifts that denial even without a pending request (the agent
            // cannot ask again for a denied name, so this is the only way back).
            bool lifting = reply.Grant == true && conversation.Pending is null && conversation.Denied.Contains(reply.Command!);
            if (!lifting)
            {
                PendingPermission pending = conversation.Pending
                    ?? throw new HostException(409, "no_pending_permission", "This conversation has no permission request waiting for an answer.");
                if (!string.Equals(pending.Command, reply.Command, StringComparison.OrdinalIgnoreCase))
                {
                    throw new HostException(409, "permission_mismatch", $"The pending request is for '{redactor.Clip(pending.Command, 100)}', not for '{redactor.Clip(reply.Command, 100)}'.", PermissionOf(pending));
                }
            }
        }
        else if (conversation.Pending is { } waiting && contextId is null)
        {
            throw new HostException(409, "permission_pending", "The agent is waiting for a decision on a command: answer with permission { command, grant }.", PermissionOf(waiting));
        }

        decimal? remaining = RemainingBudget(conversation);
        if (remaining is <= 0)
        {
            return Respond(conversation, TurnStatus.CostLimit, turnCost: 0,
                error: $"A cost cap was reached (this conversation spent {conversation.CostUsd.ToString("0.####", CultureInfo.InvariantCulture)} USD; the host spent {budget.SpentToday.ToString("0.####", CultureInfo.InvariantCulture)} USD today).");
        }

        // 4. The run's context and input.
        bool resumed = contextId is not null;
        PipelineContext context;
        JToken input;
        if (contextId is not null)
        {
            context = PrepareResume(conversation);
            input = request.Answer is { } answer
                ? JToken.Parse(answer.ToJsonString())
                : new JObject { ["choice"] = message };
        }
        else
        {
            if (conversation.Suspended is not null)
            {
                logger.LogInformation("Conversation {Id}: a new turn discards its suspended run", conversation.Id);
                DropSuspended(conversation, release: true);
            }

            // A denial lasts the whole conversation; only an explicit grant lifts it. Recorded before the context is built, which applies the denials.
            if (reply is { Grant: true })
            {
                conversation.Denied.Remove(reply.Command!);
            }
            else if (reply is not null)
            {
                conversation.Denied.Add(reply.Command!);
            }

            context = NewContext(conversation);
            if (reply is not null)
            {
                if (reply.Grant == true)
                {
                    try
                    {
                        runtime.Permissions.Grant(reply.Command!);
                    }
                    catch (ArgumentException e)
                    {
                        ConversationStore.ReleaseContext(context);
                        throw new HostException(400, "blocked_command", redactor.Clip(e.Message, 300) ?? "The command cannot be granted.");
                    }

                    message = OddPermissions.GrantedMessage(reply.Command!);
                }
                else
                {
                    OddPermissions.Deny(context, reply.Command!);
                    message = OddPermissions.DeniedMessage(reply.Command!);
                }
            }

            input = new JObject { ["message"] = message };
        }

        decimal before = CostGuardMiddleware.Spent(context);
        CostGuardMiddleware.SetLimit(context, LimitFor(before, remaining));
        conversation.LastActivity = store.Now;
        Emit(conversation, "turn.started", new JsonObject { ["type"] = "turn.started", ["turn"] = conversation.Turns + 1, ["resume"] = resumed });

        // 5. The run. The cost is added to the conversation and to the day of the host in a finally: a turn that is cancelled (the client cut the connection,
        // the host stops) or throws has still spent what its finished model calls cost (the per-call meter counts them as they return).
        IStepResult? result = null;
        string? failure = null;
        decimal turnCost = 0;
        bool accounted = false;
        void Account()
        {
            if (!accounted)
            {
                accounted = true;
                turnCost = Math.Max(0, CostGuardMiddleware.Spent(context) - before);
                conversation.CostUsd += turnCost;
                budget.Add(turnCost);
            }
        }

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.TurnTimeout);
        try
        {
            try
            {
                result = await runtime.RunAsync(input, context, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                failure = $"The turn exceeded its time limit of {options.TurnTimeout.TotalMinutes.ToString("0.##", CultureInfo.InvariantCulture)} minutes and was cancelled.";
            }
            catch (OperationCanceledException)
            {
                // The client went away: nothing to answer. The run is over, so whatever it left is not reusable, but what it spent is recorded and saved.
                await FlushAsync(context);
                Account();
                Abandon(conversation, context);
                store.Save(conversation);
                throw;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Conversation {Id}: the turn threw", conversation.Id);
                failure = "The turn failed with an internal error: " + e.GetType().Name + ".";
            }

            await FlushAsync(context);
            Account();
            TurnResponse response = Conclude(conversation, context, result, failure, turnCost);

            conversation.Turns++;
            conversation.LastActivity = store.Now;
            Emit(conversation, "turn.completed", new JsonObject { ["type"] = "turn.completed", ["status"] = response.Status, ["turn"] = conversation.Turns, ["costUsd"] = response.CostUsd });
            store.Save(conversation);
            return response;
        }
        finally
        {
            Account();
        }
    }

    // ── result handling ──────────────────────────────────────────────────────

    private TurnResponse Conclude(Conversation conversation, PipelineContext context, IStepResult? result, string? failure, decimal turnCost)
    {
        if (result is null)
        {
            Abandon(conversation, context);
            return Respond(conversation, TurnStatus.Failed, turnCost, error: failure);
        }

        if (result.SuspendInfo is not null)
        {
            string? question = (result as AwaitingInputResult)?.Message ?? result.Value as string;
            object? review = (result as SuspendStepResult)?.DataToReview;
            string? options = review is null ? null : JToken.FromObject(review).ToString(Newtonsoft.Json.Formatting.None);
            SuspendedRun run = new() { ContextId = context.CorrelationId, Context = context, Question = redactor.Redact(question), OptionsJson = options };
            conversation.Suspended = run;
            conversation.Pending = null;
            store.SaveContext(conversation.Id, context);
            return Respond(
                conversation, TurnStatus.Suspended, turnCost,
                contextId: run.ContextId, question: run.Question, options: Parse(options),
                error: (result as AwaitingInputResult)?.RejectionReason is { Length: > 0 } rejected ? redactor.Clip(rejected, 500) : null);
        }

        // Anything else ends the run: its context is no longer needed (a stored suspension is dead too).
        if (result.HasError)
        {
            Abandon(conversation, context);
            bool cost = result.Error?.OriginalException is CostLimitExceededException;
            return Respond(conversation, cost ? TurnStatus.CostLimit : TurnStatus.Failed, turnCost, error: redactor.Clip(result.Error?.Message ?? failure, 500));
        }

        JObject? output = (result.Value as JToken ?? (result.Value is null ? null : JToken.FromObject(result.Value))) as JObject;
        string status = (string?)output?["status"] ?? TurnStatus.Done;
        JToken? commandToken = output?["command"];
        TurnResponse response;
        switch (status)
        {
            case TurnStatus.AwaitingPermission when (commandToken is { Type: JTokenType.String }):
                PendingPermission request = new(
                    (string)commandToken!,
                    [.. (output!["args"] as JArray ?? new JArray()).Select(a => redactor.Clip((string?)a, 500) ?? "")],
                    redactor.Clip((string?)output["reason"], 500),
                    DateTimeOffset.TryParse((string?)output["requestedAt"], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset at) ? at : DateTimeOffset.UtcNow);
                CommitKeys(conversation, context);
                conversation.Pending = request;
                response = Respond(conversation, status, turnCost, response: redactor.Clip((string?)output["response"], 2000), permission: PermissionOf(request));
                break;
            case TurnStatus.AwaitingUser:
                CommitKeys(conversation, context);
                conversation.Pending = null;
                response = Respond(conversation, status, turnCost, question: redactor.Clip((string?)output?["question"] ?? (string?)output?["response"], 2000));
                break;
            case TurnStatus.Done:
                CommitKeys(conversation, context);
                conversation.Pending = null;
                bool isReport = output?["verified"] is not null;
                string? outcome = (string?)output?["outcome"] is { Length: > 0 } o ? redactor.Clip(o, 50) : null;
                response = Respond(
                    conversation, status, turnCost,
                    response: redactor.Redact(isReport ? ReportText(output!) : (string?)output?["response"] ?? (output is null ? result.Value?.ToString() : null)),
                    finalReport: isReport ? Parse(output!.ToString(Newtonsoft.Json.Formatting.None)) : null,
                    outcome: outcome);
                break;
            default:
                Abandon(conversation, context);
                return Respond(conversation, TurnStatus.Failed, turnCost, error: $"The workflow ended with an unexpected status '{redactor.Clip(status, 50)}'.");
        }

        // The run ended normally: the stored suspension (if this turn resumed one) is spent, and the context's channel can close.
        DropSuspended(conversation, release: false);
        ConversationStore.ReleaseContext(context);
        return response;
    }

    private void CommitKeys(Conversation conversation, PipelineContext context)
    {
        Dictionary<string, JToken> keys = [];
        foreach (KeyValuePair<string, object?> entry in context.Metadata)
        {
            // The workflow's own keys only: not the framework's (__*, TokensUsed, CostUsd), not the host's (odd.*, repoRoot...), no nulls, no live objects.
            if (entry.Key.StartsWith("__", StringComparison.Ordinal) || entry.Key.StartsWith("odd.", StringComparison.Ordinal)
                || entry.Key is "TokensUsed" or "CostUsd" || HostKeys.Contains(entry.Key)
                || entry.Value is not JToken { Type: not JTokenType.Null } token)
            {
                continue;
            }

            keys[entry.Key] = token.DeepClone();
        }

        conversation.Keys = keys;
    }

    private static string ReportText(JObject report)
    {
        StringBuilder text = new();
        if ((string?)report["outcome"] == "already_satisfied")
        {
            text.Append("Ya cumplido: lo pedido ya existe; no se ha cambiado nada ni se ha ejecutado regresión.\n");
        }

        void Section(string title, JToken? items)
        {
            if (items is JArray { Count: > 0 } list)
            {
                text.Append(title).Append(":\n");
                foreach (JToken item in list)
                {
                    text.Append("- ").Append((string?)item).Append('\n');
                }
            }
        }

        Section("Verificado", report["verified"]);
        Section("Fallido o pendiente", report["failedOrPending"]);
        Section("Creído sin probar", report["believedNotProven"]);
        foreach ((string label, string key) in new[] { ("Riesgo", "riskLine"), ("Siguiente paso", "nextStep"), ("Pregunta", "deliveryQuestion") })
        {
            if (((string?)report[key]) is { Length: > 0 } value)
            {
                text.Append(label).Append(": ").Append(value).Append('\n');
            }
        }

        return text.ToString().TrimEnd();
    }

    // ── contexts ─────────────────────────────────────────────────────────────

    private PipelineContext NewContext(Conversation conversation)
    {
        PipelineContext context = runtime.NewContext(autoCommit: false, taskDoc: null, subscribers: [Subscriber(conversation)], conversationId: conversation.Id);
        foreach ((string key, JToken value) in conversation.Keys)
        {
            if (!HostKeys.Contains(key))
            {
                context.Metadata[key] = value.DeepClone();
            }
        }

        ApplyDenials(conversation, context);
        return context;
    }

    
    private PipelineContext PrepareResume(Conversation conversation)
    {
        SuspendedRun run = conversation.Suspended!;
        PipelineContext? context = run.Context;
        if (context is null)
        {
            // After a restart: the stored context goes onto a fresh one of this process (its channel and services), then the host's keys are fixed again.
            context = store.LoadContext(conversation.Id, runtime.NewContext(autoCommit: false, taskDoc: null, subscribers: [Subscriber(conversation)], conversationId: conversation.Id));
            if (context is null)
            {
                DropSuspended(conversation, release: true);
                store.Save(conversation);
                throw new HostException(409, "context_lost", "The suspended run cannot be restored (its stored context is missing or unreadable); start a new turn.");
            }

            context.Metadata[OddContextKeys.RepoRoot] = new JValue(runtime.RepoRoot);
            context.Metadata[OddContextKeys.DocsRoot] = new JValue(runtime.DocsRoot);
            context.Metadata[OddContextKeys.AutoCommit] = new JValue(false);
            context.Metadata[OddContextKeys.ConversationId] = new JValue(conversation.Id);
            run.Context = context;
        }

        runtime.PrepareContext(context);
        ApplyDenials(conversation, context);
        return context;
    }

    /// <summary>The names the user denied earlier in this conversation stay denied in every fresh turn state.</summary>
    private static void ApplyDenials(Conversation conversation, PipelineContext context)
    {
        foreach (string name in conversation.Denied.ToArray())
        {
            OddPermissions.Deny(context, name);
        }
    }

    private void DropSuspended(Conversation conversation, bool release)
    {
        if (conversation.Suspended is { } run)
        {
            if (release)
            {
                ConversationStore.ReleaseContext(run);
            }

            conversation.Suspended = null;
            store.DeleteContext(conversation.Id);
        }
    }

    /// <summary>A run that ended abnormally (error, cancellation): its context and any stored suspension are dropped; the conversation's keys stay as they were.</summary>
    private void Abandon(Conversation conversation, PipelineContext context)
    {
        DropSuspended(conversation, release: false);
        ConversationStore.ReleaseContext(context);
    }

    private Func<AITaskAgent.Observability.IProgressEvent, CancellationToken, Task> Subscriber(Conversation conversation)
        => (evt, _) =>
        {
            if (evt is FlushEvent flush)
            {
                flush.Done.TrySetResult();
            }
            else if (projector.Project(evt) is { } projected)
            {
                conversation.Feed.Append(projected.Type, projected.Data);
            }

            return Task.CompletedTask;
        };

    /// <summary>Events reach subscribers on a background loop: sends a marker and waits for it so the feed has everything the turn emitted.</summary>
    private static async Task FlushAsync(PipelineContext context)
    {
        FlushEvent flush = new() { StepName = "odd.flush", CorrelationId = context.CorrelationId };
        try
        {
            if (await context.SendEventAsync(flush, CancellationToken.None))
            {
                await flush.Done.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
        catch (TimeoutException)
        {
            // The channel dropped the marker under load: late events may still arrive on their own.
        }
    }

    private static void Emit(Conversation conversation, string type, JsonObject data)
    {
        data["timestamp"] = DateTimeOffset.UtcNow;
        conversation.Feed.Append(type, data);
    }

    // ── budget ───────────────────────────────────────────────────────────────

    /// <summary>USD the conversation may still spend; null when it has no cap.</summary>
    private decimal? RemainingBudget(Conversation conversation)
    {
        decimal cap = options.MaxConversationCostUsd == 0 ? runtime.Options.Settings.MaxCostUsd : Math.Max(0, options.MaxConversationCostUsd);
        decimal? byConversation = cap > 0 ? cap - conversation.CostUsd : null;
        decimal? byDay = budget.Remaining;
        return (byConversation, byDay) switch
        {
            ({ } c, { } d) => Math.Min(c, d),
            ({ } c, null) => c,
            (null, { } d) => d,
            _ => null
        };
    }

    /// <summary>The cap to put on the context: the settings' cap for the run, and what is left of the conversation's budget on top of what the context already spent.</summary>
    private decimal LimitFor(decimal alreadySpent, decimal? remaining)
    {
        decimal run = runtime.Options.Settings.MaxCostUsd;
        decimal? byConversation = remaining is { } r ? alreadySpent + r : null;
        return (run > 0, byConversation) switch
        {
            (true, { } c) => Math.Min(run, c),
            (true, null) => run,
            (false, { } c) => c,
            // No cap at all: the guard only adds up the cost of a context that has a limit, so give it one nobody reaches (the cost is still reported).
            _ => TrackingOnlyLimitUsd
        };
    }

    // ── response ─────────────────────────────────────────────────────────────

    private static PermissionInfo PermissionOf(PendingPermission p)
        => new() { Command = p.Command, Args = p.Args, Reason = p.Reason, RequestedAt = p.RequestedAt };

    private TurnResponse Respond(
        Conversation conversation, string status, decimal turnCost, string? contextId = null, string? response = null, string? question = null,
        JsonNode? options = null, PermissionInfo? permission = null, JsonNode? finalReport = null, string? error = null, string? outcome = null)
        => new()
        {
            Status = status,
            IdConversacion = conversation.Id,
            IdContexto = contextId,
            Response = response,
            Question = question,
            Options = options,
            Permission = permission,
            FinalReport = finalReport,
            Outcome = outcome,
            Error = error,
            CostUsd = conversation.CostUsd,
            TurnCostUsd = turnCost
        };

    private JsonNode? Parse(string? json)
    {
        try
        {
            return json is null ? null : JsonNode.Parse(redactor.Redact(json)!);
        }
        catch (System.Text.Json.JsonException)
        {
            return JsonValue.Create(redactor.Clip(json, 2000));
        }
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
