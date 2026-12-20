using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Skills;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.LLM.Steps;

/// <summary>
/// How an LLM step answers a <see cref="SuspensionRequest"/> made while its turn runs (by a tool, a
/// tag handler, a hook): it cuts the tool loop, saves the turn as plain data in the context and
/// returns an <see cref="AwaitingInputResult"/>; when the pipeline resumes it with the answer, it
/// rebuilds the turn, adds the answer as a user message and carries on with the loop.
/// </summary>
/// <remarks>
/// The turn is saved in <see cref="PipelineContext.Metadata"/> as JSON, keyed by correlation id and
/// step path, never in fields of the step: one step object serves concurrent runs, and the
/// <c>IResume</c> hooks get no context to tell them apart. JSON is also what lets the turn survive a
/// persistent context storage and a restart. What is saved is what the loop needs to go on: where
/// the turn started in the conversation (bookmarks are not persisted), the turn's messages (all of
/// them when the step talks on a conversation of its own, which the context does not persist), the
/// user message of the turn (the final compaction writes it), the fallback engine in use and the
/// request (for its schema). Per-turn counters (tool iterations, the repeat detector) start again.
/// </remarks>
public abstract partial class BaseLlmStep
{
    /// <summary>Where the tool loop stopped to suspend: what the conversation already holds of that response.</summary>
    private enum SuspendPoint
    {
        /// <summary>Not suspending.</summary>
        None,

        /// <summary>After a response's tags ran: the response itself is not in the conversation yet.</summary>
        AfterResponse,

        /// <summary>After a batch of tool calls: the calls and their results are already in the conversation.</summary>
        AfterToolCalls
    }

    private static readonly JsonSerializer TurnSerializer = JsonSerializer.Create(new JsonSerializerSettings
    {
        TypeNameHandling = TypeNameHandling.None,
        DateParseHandling = DateParseHandling.None
    });

    /// <summary>Cache path of this step as the pipeline keys it (container path plus name).</summary>
    private string StepPath(PipelineContext context) =>
        string.IsNullOrEmpty(context.CurrentStepPath) ? Name : $"{context.CurrentStepPath}/{Name}";

    private string SuspendedTurnKey(PipelineContext context) =>
        $"__llm_suspended_turn_{context.CorrelationId}_{StepPath(context)}__";

    /// <summary>
    /// Called by the tool loop at the two points where a request may have appeared (a response's tags
    /// ran, a batch of tools ran): takes the request, if this step may answer it, and remembers where
    /// the loop stopped.
    /// </summary>
    private bool TryTakeSuspension(PipelineContext context, SuspendPoint point)
    {
        if (!PipelineSuspension.ShouldSuspend(context) || !PipelineSuspension.TryTakeRequest(context, out var request))
        {
            return false;
        }

        var state = GetState(context);
        state.SuspendAt = point;
        state.PendingSuspension = request;
        Logger.LogInformation("Step {StepName} suspends its turn: input requested by {RequestedBy}",
            Name, request!.RequestedBy ?? "(unknown)");
        return true;
    }

    /// <summary>Ends the turn as a suspension: saves it in the context and returns the suspended result.</summary>
    private IStepResult SuspendTurn(LlmResult llmResult, PipelineContext context, InvocationState state)
    {
        var request = state.PendingSuspension!;
        var point = state.SuspendAt;
        state.SuspendAt = SuspendPoint.None;
        state.PendingSuspension = null;

        var conversation = state.Conversation!;
        if (point == SuspendPoint.AfterResponse && llmResult.Candidates.FirstOrDefault() is { } candidate)
        {
            if (candidate.ToolCalls is { Count: > 0 })
            {
                // The same response asked for input and for tools: the input wins, and the calls are
                // dropped rather than left unanswered in the history (providers reject that).
                Logger.LogWarning("Step {StepName}: the response that asked for input also called {Count} tool(s); the calls are dropped",
                    Name, candidate.ToolCalls.Count);
            }

            conversation.AddAssistantMessage(candidate.Content ?? string.Empty);
        }

        var ownConversation = !ReferenceEquals(conversation, context.AsLlmContext(Name).Conversation);
        var position = state.InitialBookmark is { } bookmark
                       && conversation.History.Bookmarks.TryGetValue(bookmark, out var index)
            ? index
            : 0;
        var messages = conversation.History.Messages.Skip(ownConversation ? 0 : position).ToList();

        JObject turn = new()
        {
            ["ownConversation"] = ownConversation,
            ["position"] = position,
            ["messages"] = SerializeMessages(messages),
            ["message"] = state.Message,
            ["fallbackIndex"] = state.FallbackIndex,
            ["request"] = JToken.FromObject(request, TurnSerializer)
        };

        if (state.ActiveSkills.Count > 0)
        {
            // The skills activated for the turn go on with it when it resumes.
            turn["activeSkills"] = SkillActivation.ToJson(state.ActiveSkills);
        }

        if (ownConversation)
        {
            // Only a conversation of the step's own needs its identity saved; the context's is
            // persisted by the context itself.
            turn["conversationId"] = conversation.ConversationId;
            turn["maxTokens"] = conversation.History.MaxTokens;
            turn["metadata"] = SerializeMetadata(conversation.Metadata);
        }

        context.Metadata[SuspendedTurnKey(context)] = turn;
        return AwaitingInputResult.FromRequest(this, request);
    }

    /// <summary>
    /// At the start of a resumed run of this step (the pipeline re-runs it with the answer, and a
    /// turn of it is saved): rebuilds the turn and adds the answer as a user message. Returns whether
    /// the turn was resumed, or the suspended result to return when the answer does not match the
    /// request's schema (the turn stays saved, so the next answer resumes it).
    /// </summary>
    private async Task<(bool Resumed, IStepResult? Rejected)> TryResumeTurnAsync(
        IStepResult input, PipelineContext context, InvocationState state, CancellationToken cancellationToken)
    {
        if (!PipelineResume.TryGetResumeResponse(context, out var response) || response is null
            || !context.Metadata.TryGetValue(SuspendedTurnKey(context), out var stored) || stored is not JObject turn)
        {
            return (false, null);
        }

        var request = turn["request"]?.ToObject<SuspensionRequest>(TurnSerializer) ?? new SuspensionRequest();
        if (await PipelineSuspension.GetRejectionReasonAsync(request, response.Value, Logger) is { } rejection)
        {
            Logger.LogInformation("Step {StepName}: the response does not match the requested schema; suspending again", Name);
            return (true, AwaitingInputResult.FromRequest(this, request, rejection));
        }

        var position = turn.Value<int?>("position") ?? 0;
        var messages = turn["messages"]?.ToObject<List<Message>>(TurnSerializer) ?? [];
        var history = context.AsLlmContext(Name).Conversation;
        ConversationContext conversation;

        if (turn.Value<bool?>("ownConversation") == true)
        {
            conversation = new ConversationContext(turn.Value<int?>("maxTokens") ?? history.History.MaxTokens, history.History.TokenCounter)
            {
                ConversationId = turn.Value<string>("conversationId") ?? Guid.NewGuid().ToString(),
                Metadata = turn["metadata"] is JObject metadata
                    // Primitives come back as themselves (a provider reads its own string state with
                    // `is string`); objects and arrays stay JSON.
                    ? metadata.Properties().ToDictionary(p => p.Name, p => p.Value is JValue primitive ? primitive.Value : (object?)p.Value)
                    : []
            };
            conversation.History.AddMessages(messages);
        }
        else
        {
            // Back to where the turn started, then the turn as it was when it suspended: the context's
            // conversation may still hold it (in-memory storage) or have been rewound (a fallback
            // switch rewinds to the turn's bookmark), and either way ends up the same.
            conversation = history;
            conversation.RestoreBookmark(conversation.History.CreateBookmarkAt(position));
            conversation.History.AddMessages(messages);
        }

        state.Conversation = conversation;
        state.InitialBookmark = conversation.History.CreateBookmarkAt(position);
        state.Message = turn.Value<string>("message") ?? "";
        // A fallback switch made after the resume keeps the engine it switched to.
        state.FallbackIndex = Math.Max(state.FallbackIndex, turn.Value<int?>("fallbackIndex") ?? 0);
        ResetToolCallRepeatTracking(state);

        foreach (var skill in SkillActivation.FromJson(turn["activeSkills"], EffectiveSkills, context.ServiceProvider))
        {
            if (!state.ActiveSkills.Any(s => s.Name == skill.Name))
            {
                state.ActiveSkills.Add(skill);
            }
        }

        AdoptActivatedSkills(context, state);

        state.Request = await BuildLlmRequestAsync(input, context, conversation, cancellationToken);
        conversation.AddUserMessage(ResponseText(response.Value));

        Logger.LogInformation("Step {StepName} resumes its turn with the response as a user message", Name);
        return (true, null);
    }

    /// <summary>The answer as the model reads it: text as is, JSON as JSON text.</summary>
    private static string ResponseText(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        JValue { Type: JTokenType.String } text => (string?)text ?? string.Empty,
        JToken token => token.ToString(Formatting.Indented),
        _ => JsonConvert.SerializeObject(value, Formatting.Indented)
    };

    private JToken SerializeMessages(List<Message> messages)
    {
        try
        {
            return JToken.FromObject(messages, TurnSerializer);
        }
        catch (Exception ex)
        {
            // The provider-specific extras are what can fail; the conversation itself is text.
            Logger.LogWarning(ex, "Step {StepName}: the turn's messages carry data that cannot be saved; their metadata and native objects are dropped", Name);
            return JToken.FromObject(messages.Select(m => m with { Native = null, Metadata = [] }).ToList(), TurnSerializer);
        }
    }

    private JObject SerializeMetadata(Dictionary<string, object?> metadata)
    {
        JObject saved = [];
        foreach (var (key, value) in metadata)
        {
            try
            {
                saved[key] = value is null ? JValue.CreateNull() : JToken.FromObject(value, TurnSerializer);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Step {StepName}: conversation metadata '{Key}' is not JSON and is not saved with the suspended turn", Name, key);
            }
        }

        return saved;
    }
}
