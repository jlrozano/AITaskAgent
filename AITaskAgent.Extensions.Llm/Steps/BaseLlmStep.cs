using AITaskAgent.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Tools.Base;
using RetentionMode = AITaskAgent.Configuration.ToolResultRetention;
using AITaskAgent.Core;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Base;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Hooks;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.Observability.Events;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Streaming;
using AITaskAgent.LLM.Support;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.Support.JSON;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;

namespace AITaskAgent.LLM.Steps;


/// <summary>
/// Non-generic base for ALL LLM steps.
/// Contains the complete execution engine: retry with bookmark, tool loop, telemetry,
/// streaming, JSON response configuration, and parsing.
///
/// Subclasses supply prompts by overriding:
///   - BuildUserMessageAsync  (virtual, default = <see cref="Prompt"/>)
///   - BuildSystemMessageAsync (virtual, default = the agent's system prompt, then the step's <see cref="SystemPrompt"/>)
///
/// Subclasses customise the request via the existing hook:
///   - ConfigureLlmRequest (virtual)
/// </summary>
[HooksType(typeof(LlmStepHooks))]
public abstract partial class BaseLlmStep(
    string name,
    LlmAgent agent,
    Type inputType,
    Type outputType,
    string prompt,
    string? systemPrompt = null
    ) : StepBase(name, inputType, outputType), IFallbackable
{
    /// <summary>
    /// Active agent. Held in a field rather than read from the constructor parameter so that
    /// steps built before their agent is known - <c>YamlLlmStep</c>, created by the step registry
    /// before its profile name is populated - can have it supplied later
    /// via <see cref="SetAgent"/>.
    /// </summary>
    private LlmAgent _agent = agent ?? throw new ArgumentNullException(nameof(agent));

    /// <summary>
    /// The agent the step runs as: its profile (provider, model, inference, fallbacks) and what it brings to every step that
    /// uses it (instructions, tools, skills, inference overrides). See <see cref="LlmAgent"/> for how the step combines it
    /// with what the step brings itself.
    /// </summary>
    public LlmAgent Agent => _agent;

    /// <summary>
    /// Replaces the agent after construction. Intended for deferred resolution (<c>YamlLlmStep</c>) and for a host that
    /// adds common tools to an agent's step (<see cref="LlmAgent.WithCommon"/>). The step's own <see cref="Tools"/>,
    /// <see cref="Skills"/> and <see cref="SystemPrompt"/> are not touched: they are combined with the agent's on every turn.
    /// </summary>
    /// <param name="newAgent">The agent.</param>
    /// <exception cref="ArgumentNullException"><paramref name="newAgent"/> is null.</exception>
    public void SetAgent(LlmAgent newAgent) => _agent = newAgent ?? throw new ArgumentNullException(nameof(newAgent));

    /// <summary>Replaces the agent with the one of <paramref name="newRole"/> (<see cref="SetAgent"/>).</summary>
    /// <param name="newRole">The role.</param>
    [Obsolete("Use SetAgent.", DiagnosticId = "AITASK001")]
#pragma warning disable AITASK001
    protected internal void SetRole(LlmRole newRole) => SetAgent((newRole ?? throw new ArgumentNullException(nameof(newRole))).ToAgent());
#pragma warning restore AITASK001

    /// <summary>
    /// The <c>ILlmService</c> of the provider in use: the profile's, or the current fallback's; a <c>NullLlmService</c>
    /// (which throws when called) when that one has no service.
    /// </summary>
    /// <param name="context">Pipeline context of the run.</param>
    /// <returns>The service that performs the calls.</returns>
    protected ILlmService GetLlmService(PipelineContext context)
    {
        var idx = GetState(context).FallbackIndex;
        var profile = _agent.Profile;
        return (idx == 0 ? profile.Provider.Service :
            profile.Fallbacks.ElementAtOrDefault(idx - 1)?.Provider.Service) ?? new NullLlmService();
    }

    /// <summary>
    /// Model in use: the profile's, or the current fallback's.
    /// </summary>
    /// <param name="context">Pipeline context of the run.</param>
    /// <returns>The model name.</returns>
    /// <exception cref="System.InvalidOperationException">A fallback is in use and it does not exist or has no model.</exception>
    protected string GetModel(PipelineContext context)
    {
        var idx = GetState(context).FallbackIndex;
        return idx == 0 ? _agent.Profile.Model :
            _agent.Profile.Fallbacks.ElementAtOrDefault(idx - 1)?.Model
            ?? throw new InvalidOperationException("Model not set");
    }

    /// <summary>
    /// Provider in use: the profile's, or the current fallback's.
    /// </summary>
    /// <param name="context">Pipeline context of the run.</param>
    /// <returns>The provider.</returns>
    /// <exception cref="System.InvalidOperationException">No provider is set for the fallback in use.</exception>
    protected LlmProvider GetProvider(PipelineContext context)
    {
        var idx = GetState(context).FallbackIndex;
        return idx == 0 ? _agent.Profile.Provider :
            _agent.Profile.Fallbacks.ElementAtOrDefault(idx - 1)?.Provider
            ?? throw new InvalidOperationException("Provider not set");
    }

    /// <summary>
    /// Inference settings in use: the profile's or the current fallback's (with the profile defaults of the configuration
    /// already under them), with the agent's overrides over them (<see cref="LlmAgent.InferenceFor"/>: on a provider that
    /// declares its keys, only those); else the provider's, else empty settings.
    /// </summary>
    /// <param name="context">Pipeline context of the run.</param>
    /// <returns>The inference settings.</returns>
    protected LlmInferenceSettings GetInference(PipelineContext context)
    {
        var idx = GetState(context).FallbackIndex;
        var provider = GetProvider(context);
        var configured = idx == 0 ? _agent.Profile.Inference : _agent.Profile.Fallbacks.ElementAtOrDefault(idx - 1)?.Inference;
        return _agent.InferenceFor(provider, configured) ?? provider.Inference ?? new();
    }

    /// <summary>
    /// Maximum number of tool-call rounds in one turn. 5 by default. Past it the turn ends in an error result whose exception
    /// is a <c>ToolIterationLimitExceededException</c> (nothing is thrown), unless the <c>onToolLimit</c> hook asks for a final answer.
    /// </summary>
    public int MaxToolIterations { get; set; } = 5;

    /// <summary>
    /// The step's own tools. The model is offered these with the agent's and the common ones
    /// (<see cref="EffectiveTools"/>); by name, the step's win.
    /// </summary>
    public virtual IList<ITool> Tools { get; set; } = [];

    /// <summary>
    /// The step's own skills, offered with the agent's and the common ones (<see cref="EffectiveSkills"/>). The auto ones are
    /// listed by name and description in the system prompt (within <see cref="SkillIndexMaxCharacters"/>) and the step adds
    /// the <c>load_skill</c> tool to read them; the explicit ones cost nothing until activated (<see cref="SkillActivation"/>).
    /// See docs/guides/commands-and-skills.md.
    /// </summary>
    public virtual IList<SkillDefinition> Skills { get; set; } = [];

    /// <summary>
    /// The tools the model is offered: the agent's common ones, the agent's and the step's (<see cref="Tools"/>), one per
    /// name, the more specific winning (<see cref="LlmAgent.ComposeTools"/>). <c>load_skill</c> is added on top when skills need it.
    /// </summary>
    public IReadOnlyList<ITool> EffectiveTools => _agent.ComposeTools(Tools);

    /// <summary>The skills of the step: the agent's common ones, the agent's and the step's (<see cref="Skills"/>), one per name (<see cref="LlmAgent.ComposeSkills"/>).</summary>
    public IReadOnlyList<SkillDefinition> EffectiveSkills => _agent.ComposeSkills(Skills);

    /// <summary>
    /// Size of the index of auto skills in the system prompt, in characters (default
    /// <see cref="SkillPrompt.DefaultIndexMaxCharacters"/>); the skills that do not fit are counted, not listed. 0 or less
    /// leaves the index out (<c>load_skill</c> is still offered).
    /// </summary>
    public int SkillIndexMaxCharacters { get; set; } = SkillPrompt.DefaultIndexMaxCharacters;

    /// <summary>
    /// Handlers for in-text action tags (e.g. <c>&lt;write_file&gt;</c>). Their instructions are
    /// injected into the system prompt and every response - streamed or not, reasoning or content -
    /// is scanned for their tags (the primary candidate only).
    /// </summary>
    public virtual List<ITagHandler> TagHandlers { get; init; } = [];

    /// <summary>
    /// What this step keeps of its turn's tool calls and results once the turn ends with the final answer; null (the default)
    /// takes <see cref="ConversationOptions.ToolResultRetention"/> from <c>AITaskAgentOptions.Conversation</c>, and
    /// <see cref="AITaskAgent.Configuration.ToolResultRetention.Discard"/> when none is registered. See docs/guides/conversation.md.
    /// </summary>
    public virtual RetentionMode? ToolResultRetention { get; set; }

    /// <summary>LLM steps run on an <see cref="LlmPipelineContext"/>: it holds the conversation.</summary>
    public override Type? RequiredContext => typeof(LlmPipelineContext);

    /// <summary>
    /// Everything one invocation of this step needs to remember between <see cref="ExecuteAsync"/>
    /// attempts and <see cref="FinalizeAsync"/>. Lives in <see cref="LlmPipelineContext.StepState"/>,
    /// never in an instance field: this same step object is registered once and reused for every
    /// run, and two concurrent runs (or two branches of the same <c>ParallelStep</c>) each get
    /// their own <see cref="PipelineContext"/>, so this is what actually keeps them from
    /// overwriting each other's conversation, bookmark and fallback index mid-flight.
    /// </summary>
    private sealed class InvocationState
    {
        public int FallbackIndex;
        public ConversationContext? Conversation;
        public string? InitialBookmark;
        public string Message = "";
        public LlmRequest? Request;

        /// <summary>Keys of the tool calls of the last iterations of this turn, oldest first (repeat detector).</summary>
        public readonly Queue<HashSet<string>> ToolCallWindow = new();

        /// <summary>Parallel to <see cref="ToolCallWindow"/>: whether that iteration's response executed a tag (progress).</summary>
        public readonly Queue<bool> ToolCallProgressWindow = new();

        /// <summary>How many consecutive iterations of this turn have asked for exactly the same calls.</summary>
        public int ConsecutiveIdenticalToolCalls;

        /// <summary>Tag names executed while processing the most recent LLM response of this invocation.</summary>
        public readonly HashSet<string> TagsExecutedInLastResponse = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The subset of <see cref="TagsExecutedInLastResponse"/> that counts as progress for the repeat detector: a handler
        /// implementing <see cref="ITagProgressAware"/> can declare a run as adding nothing new.
        /// </summary>
        public readonly HashSet<string> ProgressTagsInLastResponse = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Where the tool loop stopped because a suspension was requested (see BaseLlmStep.Suspension.cs).</summary>
        public SuspendPoint SuspendAt;

        /// <summary>The request taken when the loop stopped, until the turn is saved and the suspension returned.</summary>
        public SuspensionRequest? PendingSuspension;

        /// <summary>Skills activated for this turn (<see cref="SkillActivation"/>): their instructions go in its system prompt.</summary>
        public readonly List<SkillDefinition> ActiveSkills = [];

        /// <summary>The tools the turn's request offered (<see cref="EffectiveTools"/> plus <c>load_skill</c> when skills need it); null until built.</summary>
        public IList<ITool>? TurnTools;
    }

    /// <summary>The tools of the turn: what its request offered, or <see cref="EffectiveTools"/> before it is built.</summary>
    private IList<ITool> TurnTools(InvocationState state) => state.TurnTools ?? [.. EffectiveTools];

    /// <summary>Takes the skills activated on the context for this step (<see cref="SkillActivation"/>) into the turn.</summary>
    private void AdoptActivatedSkills(PipelineContext context, InvocationState state)
    {
        foreach (var skill in SkillActivation.Take(context, Name, EffectiveSkills))
        {
            if (!state.ActiveSkills.Any(s => s.Name == skill.Name))
            {
                state.ActiveSkills.Add(skill);
            }
        }

        foreach (var skill in state.ActiveSkills)
        {
            Telemetry.AddEvent(Telemetry.Current, "skill.activated", new() { [AITaskAgentConstants.TelemetryTags.SkillName] = skill.Name });
        }

        if (state.ActiveSkills.Count > 0 && Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation("Step {StepName}: skills active in this turn: {Skills}",
                Name, string.Join(", ", state.ActiveSkills.Select(s => s.Name)));
        }
    }

    /// <summary>
    /// The tools of the turn: <see cref="EffectiveTools"/>, plus <c>load_skill</c> over the auto skills and the active skills with
    /// files, when there are any and the step has no tool of that name already.
    /// </summary>
    private IList<ITool> ComposeTurnTools(InvocationState state)
    {
        IList<ITool> tools = [.. EffectiveTools];
        var loadable = EffectiveSkills.Where(s => s.ListedToModel)
            .Concat(state.ActiveSkills.Where(s => s.Resources != null))
            .DistinctBy(s => s.Name)
            .ToList();

        if (loadable.Count == 0 || tools.Any(t => string.Equals(t.Name, LoadSkillTool.ToolName, StringComparison.OrdinalIgnoreCase)))
        {
            return tools;
        }

        // The skills no model may load on its own are named to the tool only to refuse them with that reason.
        return [.. tools, new LoadSkillTool(loadable, EffectiveSkills.Where(s => s.DisableModelInvocation == true && !loadable.Any(l => l.Name == s.Name)))];
    }

    /// <summary>The system prompt with the index of auto skills and the instructions of the skills active in the turn.</summary>
    private string EnrichSystemPromptWithSkills(string systemPrompt, InvocationState state, IList<ITool> turnTools)
    {
        var index = SkillPrompt.BuildIndex(EffectiveSkills.Where(s => s.ListedToModel), SkillIndexMaxCharacters);
        var canLoad = turnTools.OfType<LoadSkillTool>().FirstOrDefault()?.SkillNames;
        if (index.Length == 0 && state.ActiveSkills.Count == 0)
        {
            return systemPrompt;
        }

        var sb = new StringBuilder(systemPrompt);
        if (sb.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine();
        }

        sb.Append(index);
        foreach (var skill in state.ActiveSkills)
        {
            sb.AppendLine();
            sb.Append(SkillPrompt.BuildActive(skill, canLoad?.Contains(skill.Name) == true));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Identifies this step's slot in <see cref="LlmPipelineContext.StepState"/>: the step's path as the pipeline keys it
    /// (<see cref="PipelineContext.CurrentStepPath"/>, the container's path, plus <see cref="StepBase.Name"/>; the name alone
    /// when the path is empty, at the top level or in a context never attached to a pipeline). It distinguishes concurrent
    /// branches, different levels of a composite pipeline and an LLM step run while another is in flight on the same
    /// context and container (for example from one of its tools); keyed on the container path alone, the inner step took
    /// the outer one's state and its finalization removed it. Two steps of the same name in flight at once on the same
    /// container path still share a slot.
    /// </summary>
    private string StateKey(PipelineContext context) => StepPath(context);

    private InvocationState GetState(PipelineContext context)
    {
        var key = StateKey(context);
        if (context.AsLlmContext(Name).StepState.TryGetValue(key, out var existing) && existing is InvocationState state)
        {
            return state;
        }
        state = new InvocationState();
        context.AsLlmContext(Name).StepState[key] = state;
        return state;
    }

    /// <summary>
    /// The step's own system prompt, as given to the constructor. The model gets the agent's (<see cref="LlmAgent.SystemPrompt"/>)
    /// first and this one after it (<see cref="LlmAgent.ComposeSystemPrompt"/>).
    /// </summary>
    public string? SystemPrompt { get; set; } = systemPrompt;

    /// <summary>
    /// User prompt or template of the step, as given to the constructor; the agent's <see cref="LlmAgent.PromptTemplate"/>
    /// when that one is blank.
    /// </summary>
    public virtual string? Prompt { get; set; } = string.IsNullOrWhiteSpace(prompt) && agent.PromptTemplate is { } template ? template : prompt;

    /// <inheritdoc />
    protected override bool SwitchToNextFallback(IStepResult error, PipelineContext context, int attempt)
    {
        // Only a provider failure is worth another engine. Anything else (a tool loop, a template or
        // parsing bug, a cancellation) would fail the same way on every fallback, so it is left to
        // the caller - a derived step may still handle it before delegating here.
        if (error.Error?.OriginalException is not LlmProviderException)
        {
            return false;
        }

        var state = GetState(context);
        var fallbacks = _agent.Profile.Fallbacks;
        var fallbackCount = fallbacks.Count;
        var nextIndex = state.FallbackIndex + 1;

        if (nextIndex > fallbackCount)
        {
            return false;
        }

        var fallback = fallbacks[nextIndex - 1];

        // Validate BEFORE committing state.FallbackIndex: GetLlmService silently substitutes
        // NullLlmService when Provider.Service is unresolved, so checking it via that method
        // AFTER the switch would never catch a bad fallback - it would just point the step at
        // NullLlmService for the rest of the invocation instead of reporting a clear failure.
        if (string.IsNullOrWhiteSpace(fallback.Model) || fallback.Provider?.Service == null)
        {
            if (Logger.IsEnabled(LogLevel.Warning))
            {
                Logger.LogWarning(
                    "Step {StepName} cannot switch to fallback engine {Index}: model or provider service did not resolve.",
                    Name, nextIndex);
            }
            return false;
        }

        state.FallbackIndex = nextIndex;

        if (Logger.IsEnabled(LogLevel.Warning))
        {
            Logger.LogWarning("Step {StepName} switching to fallback engine {Index}: {Model} ({Provider})",
                Name, state.FallbackIndex, GetModel(context), GetLlmService(context).Name);
        }

        if (state.Conversation != null && state.InitialBookmark != null)
        {
            state.Conversation.RestoreBookmark(state.InitialBookmark);
        }

        // Restoring consumes the bookmark (ClearAfterBookmark removes it). The next round's first attempt takes a new
        // one; until then there is none, so a round that fails before taking it (a hook that throws) finalizes
        // without rewinding to an id that no longer exists - which threw from FinalizeAsync.
        state.InitialBookmark = null;
        return true;
    }

    /// <summary>The LLM hooks of this step (<see cref="StepBase.Hooks"/> when it is an <see cref="LlmStepHooks"/>).</summary>
    protected LlmStepHooks? LlmHooks => Hooks as LlmStepHooks;

    /// <summary>
    /// Runs the <c>buildUserMessage</c> hook, if any, around <paramref name="builtIn"/>. The default
    /// <see cref="BuildUserMessageAsync"/> calls it with <see cref="Prompt"/>; a step that renders its own
    /// message (<c>YamlLlmStep</c>) calls it with that rendering, so the hook's <c>next</c> is always the
    /// step's own behaviour. A hook of the after form runs once that message is in <see cref="BuildMessageArgs.Message"/>
    /// and the step sends what it leaves there.
    /// </summary>
    protected Task<string?> DispatchUserMessageHook(IStepResult input, PipelineContext context, Func<Task<string?>> builtIn)
        => LlmHooks?.BuildUserMessage is { } hook
            ? HookDispatch.AroundAsync(nameof(LlmStepHooks.BuildUserMessage), Name, hook, new BuildMessageArgs(this, input, context), builtIn)
            : builtIn();

    /// <summary>The <c>buildSystemMessage</c> counterpart of <see cref="DispatchUserMessageHook"/>.</summary>
    protected Task<string?> DispatchSystemMessageHook(IStepResult input, PipelineContext context, Func<Task<string?>> builtIn)
        => LlmHooks?.BuildSystemMessage is { } hook
            ? HookDispatch.AroundAsync(nameof(LlmStepHooks.BuildSystemMessage), Name, hook, new BuildMessageArgs(this, input, context), builtIn)
            : builtIn();

    /// <summary>Builds the user message sent to the LLM.</summary>
    protected virtual Task<string?> BuildUserMessageAsync(IStepResult input, PipelineContext context)
        => DispatchUserMessageHook(input, context, () => Task.FromResult(Prompt));

    /// <summary>
    /// Builds the system message: the agent's system prompt, then the step's (<see cref="LlmAgent.ComposeSystemPrompt"/>),
    /// as they are. Return null for no system prompt.
    /// </summary>
    protected virtual Task<string?> BuildSystemMessageAsync(IStepResult input, PipelineContext context)
        => DispatchSystemMessageHook(input, context, () => Task.FromResult(LlmAgent.ComposeSystemPrompt(_agent.SystemPrompt, SystemPrompt)));

    /// <inheritdoc />
    protected override async Task FinalizeAsync(IStepResult result, PipelineContext context, CancellationToken cancellationToken)
    {
        var key = StateKey(context);

        if (result.SuspendInfo != null)
        {
            // The turn is not over, it is waiting: rewinding to the bookmark and compacting now would
            // throw away the tool traffic the resumed turn continues from. The turn is saved in the
            // context (SuspendTurn); only the in-memory slot goes, as at the end of any invocation.
            context.AsLlmContext(Name).StepState.Remove(key);
            await base.FinalizeAsync(result, context, cancellationToken);
            return;
        }

        // The turn ended for good (answer or final error): a saved suspended turn is spent.
        context.Metadata.TryRemove(SuspendedTurnKey(context), out _);

        if (!context.AsLlmContext(Name).StepState.TryGetValue(key, out var stored) || stored is not InvocationState state
            || state.Conversation == null)
        {
            context.AsLlmContext(Name).StepState.Remove(key);
            await base.FinalizeAsync(result, context, cancellationToken);
            return;
        }

        // Tags are processed inline in InvokeLlmAsync for both transports, so by the time this runs
        // AssistantMessage already carries the tag-stripped content. Everything below is the
        // conversation compaction to the canonical [user / assistant] pair - which is why a caller
        // that invokes the step directly, without RetryMiddleware, must call FinalizeAsync itself
        // or the tool traffic of every turn accumulates in the conversation forever.

        if (state.InitialBookmark != null)
        {
            // The tool traffic the turn consumed, read before the rewind, when the step keeps it (ToolResultRetention):
            // only on success, and here - with the final answer - never inside the tool loop, where the model needs the
            // complete results.
            var retention = ResolveToolResultRetention(context);
            var traffic = retention != RetentionMode.Discard && !result.HasError && state.Message != ""
                ? TurnToolTraffic(state.Conversation, state.InitialBookmark)
                : [];

            // Always restore the bookmark first to rewind to the clean pre-turn state, even when
            // the message ended up empty (BuildUserMessageAsync returned nothing) - skipping the
            // restore in that case used to leave every retry's tool traffic in the conversation
            // forever, since nothing else ever rewinds to this bookmark.
            state.Conversation.RestoreBookmark(state.InitialBookmark);

            if (!result.HasError && state.Message != "")
            {
                // Success: write the canonical [user / assistant] pair, with the kept tool traffic between them.
                state.Conversation.AddUserMessage(state.Message);
                WriteToolTraffic(state.Conversation, traffic, retention, TurnTools(state));
                if (result is ILlmStepResult llmFinal)
                {
                    state.Conversation.AddAssistantMessage(llmFinal.AssistantMessage);
                }
                // If result is not ILlmStepResult (e.g. custom subclass), the user message is
                // still recorded so the conversation is not left in an inconsistent state.
            }
            // On error, or when there was no user message to begin with: bookmark already
            // restored — nothing else gets recorded.
        }

        if (result is ILlmStepResult llmRes)
            AddConversationToContext(context, state.Conversation, llmRes);

        // This invocation is done: drop its slot so a later, unrelated invocation of the same
        // step in the same context (e.g. a LoopStep iteration) starts from a clean state.
        context.AsLlmContext(Name).StepState.Remove(key);

        await base.FinalizeAsync(result, context, cancellationToken);
    }

    /// <summary>The retention in force for this step: its own, else the registered conversation options, else Discard.</summary>
    private RetentionMode ResolveToolResultRetention(PipelineContext context) =>
        ToolResultRetention
        ?? (context.ServiceProvider?.GetService(typeof(IOptions<AITaskAgentOptions>)) as IOptions<AITaskAgentOptions>)?.Value.Conversation.ToolResultRetention
        ?? RetentionMode.Discard;

    /// <summary>
    /// The tool calls of the turn that got a result, each assistant message followed by the results of its calls, in the
    /// order they were made: calls without a result and results without a call are left out, so the pairing a provider
    /// needs (every tool_call_id answered right after its call) holds. User messages added inside the turn (retry feedback,
    /// the final-answer prompt) and the intermediate answers are not tool traffic and are not kept.
    /// </summary>
    private static List<Message> TurnToolTraffic(ConversationContext conversation, string bookmark)
    {
        var messages = conversation.History.GetMessagesFromBookmark(bookmark);
        Dictionary<string, Message> results = new(StringComparer.Ordinal);
        foreach (var m in messages)
        {
            if (m.Role == LlmConstants.MessageRoles.Tool && m.ToolCallId is { } id)
            {
                results[id] = m;
            }
        }

        List<Message> traffic = [];
        foreach (var m in messages)
        {
            if (m.Role != LlmConstants.MessageRoles.Assistant || m.ToolCalls is not { Count: > 0 } calls)
            {
                continue;
            }

            var answered = calls.Where(c => results.ContainsKey(c.Id)).ToList();
            if (answered.Count == 0)
            {
                continue;
            }

            traffic.Add(m with { ToolCalls = answered });
            foreach (var call in answered)
            {
                traffic.Add(results[call.Id]);
                results.Remove(call.Id);
            }
        }

        return traffic;
    }

    /// <summary>
    /// Writes the kept tool traffic after the turn's user message; with <see cref="AITaskAgent.Configuration.ToolResultRetention.Summarize"/>
    /// each result is then replaced in place (<see cref="ConversationContext.ReplaceMessage"/>) by the summary of the tool that
    /// produced it: same position, same tool_call_id, bookmarks untouched.
    /// </summary>
    private void WriteToolTraffic(ConversationContext conversation, List<Message> traffic, RetentionMode retention, IList<ITool> tools)
    {
        if (traffic.Count == 0)
        {
            return;
        }

        Dictionary<string, ToolCall> calls = new(StringComparer.Ordinal);
        foreach (var m in traffic)
        {
            conversation.AddMessage(m);
            foreach (var call in m.ToolCalls ?? [])
            {
                calls[call.Id] = call;
            }

            if (retention != RetentionMode.Summarize || m.Role != LlmConstants.MessageRoles.Tool || m.ToolCallId is not { } id
                || !calls.TryGetValue(id, out var made))
            {
                continue;
            }

            var tool = tools.FirstOrDefault(t => string.Equals(t.Name, made.Name, StringComparison.OrdinalIgnoreCase));
            string summary;
            try
            {
                summary = tool is LlmTool llmTool
                    ? llmTool.SummarizeResult(made.Arguments, m.Content ?? string.Empty)
                    : LlmTool.DefaultResultSummary(made.Name, made.Arguments, m.Content);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A summary that throws must not cost the turn its answer: the default one takes its place.
                Logger.LogWarning(ex, "Step {StepName}: the summary of tool {Tool} failed; the default summary is used.", Name, made.Name);
                summary = LlmTool.DefaultResultSummary(made.Name, made.Arguments, m.Content);
            }

            var metadata = new Dictionary<string, object?>(m.Metadata) { [SummarizedToolResultMetadataKey] = true };
            conversation.ReplaceMessage(conversation.History.Messages.Count - 1, m with { Content = summary, Native = null, Metadata = metadata });
        }
    }

    /// <summary>Metadata key set on a tool message whose content is the summary of its result (<see cref="AITaskAgent.Configuration.ToolResultRetention.Summarize"/>).</summary>
    public const string SummarizedToolResultMetadataKey = "toolResultSummarized";

    /// <inheritdoc />
    protected override async Task<IStepResult> ExecuteAsync(
        IStepResult input,
        PipelineContext context,
        int attempt,
        IStepResult? lastStepResult,
        CancellationToken cancellationToken)
    {
        var state = GetState(context);

        // A run resumed after this step suspended its turn: the turn is rebuilt from the context
        // instead of starting a new one. Also on the first attempt of a fallback round, which rewound
        // the conversation: the saved turn puts it back.
        var resumedTurn = false;
        if (attempt == 1)
        {
            (resumedTurn, var rejected) = await TryResumeTurnAsync(input, context, state, cancellationToken);
            if (rejected != null)
            {
                return rejected;
            }
        }

        if (attempt == 1 && !resumedTurn)
        {
            // First attempt ever for this step invocation (or the first attempt of a fresh round
            // right after SwitchToNextFallback, which already set state.FallbackIndex on this
            // same state object - left untouched here).
            // The step's own choice (the virtual), then the selectConversation hook (call site: no override can skip it).
            state.Conversation = await SelectConversationAsync(input, context, attempt, cancellationToken);
            // Create a fresh bookmark at the current (clean) position.
            state.InitialBookmark = state.Conversation!.CreateBookmark();

            // Notification (call site, so no override of GetConversationContext can bypass it).
            if (LlmHooks?.OnConversationCreated is { } onCreated)
            {
                await HookDispatch.NotifyAsync(nameof(LlmStepHooks.OnConversationCreated), Name,
                    () => onCreated(new ConversationCreatedArgs(this, context, state.Conversation, attempt)));

                // The hook may reset the conversation (History.Clear() drops every bookmark) or remove messages: the bookmark
                // is then taken again where the hook left the history, which becomes the turn's starting point. Otherwise
                // finalizing, or a fallback round, rewound to a bookmark that no longer existed and threw.
                if (!state.Conversation.History.Bookmarks.TryGetValue(state.InitialBookmark, out var position)
                    || position > state.Conversation.History.Messages.Count)
                {
                    state.InitialBookmark = state.Conversation.History.CreateBookmarkAt(state.Conversation.History.Messages.Count);
                }
            }

            // The repeat detector compares tool calls within one turn only: a turn that legitimately
            // starts with the same call the previous one ended with must not inherit its count.
            ResetToolCallRepeatTracking(state);

            // Add the user message explicitly here — NOT inside BuildLlmRequestAsync.
            // This keeps BuildLlmRequestAsync free of conversation side-effects and makes
            // the mutation visible and reasoned-about at the call site.
            state.Message = await BuildUserMessageAsync(input, context) ?? "";
            state.Conversation.AddUserMessage(state.Message);

            // Skills activated for this turn (the user wrote /name-of-skill): taken now, kept by retries and fallbacks.
            AdoptActivatedSkills(context, state);

            state.Request = await BuildLlmRequestAsync(input, context, state.Conversation!, cancellationToken);

            // What this step sends, for whoever shows it (observability only: a listener that fails or is absent changes nothing).
            bool clipped = false;
            await context.SendEventAsync(new LlmRequestEvent
            {
                StepName = Name,
                CorrelationId = context.CorrelationId,
                SystemPrompt = LlmRequestEvent.Clip(state.Request.SystemPrompt, ref clipped),
                UserMessage = LlmRequestEvent.Clip(state.Message, ref clipped),
                Model = state.Request.Model,
                Tools = state.Request.Tools?.Select(t => t.Name).ToList() ?? [],
                HistoryMessages = state.Conversation.History.Messages.Count,
                Truncated = clipped
            }, cancellationToken);

            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation("LLM step {StepName} starting, model: {Model}, conversation size: {MessageCount} messages",
                    Name, GetModel(context), state.Conversation.History.Messages.Count);
            }
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("LLM step {StepName} bookmark created: {BookmarkId}", Name, state.InitialBookmark);
            }
            if (Logger.IsEnabled(LogLevel.Trace))
            {
                Logger.LogTrace("LLM step {StepName} user message: {Message}", Name, state.Message);
            }
        }
        else if (attempt > 1)
        {
            // Normal retry: the conversation already contains the user message from attempt 1.
            // Only add the error feedback so the LLM can self-correct.
            var errorFeedback = lastStepResult?.Error?.Message
                ?? $"Your response is invalid for {OutputType.Name}.\nPlease ensure you return valid value";

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("LLM step {StepName} retry {Attempt}, adding error feedback to conversation: {Error}",
                    Name, attempt, errorFeedback);
            }
            state.Conversation!.AddUserMessage(errorFeedback);

            // state.Request.Conversation is a reference to state.Conversation (same object), so
            // the LLM service will see the updated history automatically. The with-expression
            // just makes the intent explicit and future-proofs against record copy scenarios.
            state.Request = state.Request! with { Conversation = state.Conversation };
        }

        var llmResult = await InvokeLlmWithToolsAsync(state.Request!, context, 0, cancellationToken);

        if (state.SuspendAt != SuspendPoint.None)
        {
            // Something asked for input while the loop ran: the turn waits for it (see BaseLlmStep.Suspension.cs).
            return SuspendTurn(llmResult, context, state);
        }

        llmResult = await HandleToolLimitAsync(llmResult, state, context, cancellationToken);

        if (!llmResult.IsSuccess)
        {
            // Any provider-level error (retriable or fatal) must include the exception, typed as
            // LlmProviderException: RetryMiddleware then treats it as an infrastructure error and
            // asks SwitchToNextFallback, which only changes engine for that type. The tool-iteration
            // limit keeps its own type so it is not mistaken for a provider outage.
            var message = llmResult.Error?.Message ?? "Provider error";
            var error = llmResult.Error is ToolIterationLimitExceededException or LlmProviderException
                ? llmResult.Error
                : new LlmProviderException(message, llmResult.Error, llmResult.IsRetriable);
            return CreateErrorResult(message, error);
        }

        var primaryCandidate = llmResult.Candidates.FirstOrDefault();

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            // The prompt/completion split shows the real size of the context sent on EVERY
            // attempt (retries included). If prompt sits at the provider's cap and completion is
            // ~0, the window was truncated (see the warning in OpenAILlmService).
            Logger.LogDebug("LLM step {StepName} received response, tokens: {Tokens} (prompt: {Prompt}, completion: {Completion}), finish reason: {Reason}",
                Name, llmResult.TokensUsed, llmResult.PromptTokens, llmResult.CompletionTokens, primaryCandidate?.FinishReason);
        }
        if (Logger.IsEnabled(LogLevel.Trace))
        {
            Logger.LogTrace("LLM step {StepName} response content: {Content}", Name, primaryCandidate?.Content);
        }

        (var result, var parseError) = await ParseLlmResponseAsync(llmResult, context);

        // Always record the assistant response in the conversation, even when it is empty
        // or malformed. This guarantees proper [user / assistant / user / assistant] role
        // alternation so that any subsequent retry does NOT produce two consecutive [user]
        // messages. Most LLM APIs (Gemini in particular) reject conversations with
        // consecutive same-role messages and return empty/unexpected responses.
        // FinalizeAsync will restore the bookmark and rewrite the tail of the conversation
        // cleanly, so adding here is always safe — it just keeps the mid-retry state valid.
        state.Conversation!.AddAssistantMessage(primaryCandidate?.Content ?? string.Empty);

        if (result == null || parseError != null)
        {
            if (Logger.IsEnabled(LogLevel.Warning))
            {
                Logger.LogWarning(
                    "LLM response parsing failed (attempt {Attempt}/{Max}): {Error}",
                    attempt, MaxRetries, parseError);
            }

            return CreateErrorResult(parseError ?? "Parsing returned null result");
        }

        return result;
    }

    /// <summary>
    /// Conversation this step uses. Subclasses may override it to choose another conversation.
    /// </summary>
    /// <param name="context">Pipeline context of the run.</param>
    /// <returns>The conversation of the step.</returns>
    protected virtual ConversationContext GetConversationContext(PipelineContext context) => context.AsLlmContext(Name).Conversation;

    /// <summary>
    /// The conversation of this round: <see cref="GetConversationContext"/> computes the step's own choice, then the <c>selectConversation</c> hook
    /// (if any) runs with it as <see cref="SelectConversationArgs.UseHistory"/> (true when the virtual returned the context's conversation) and the
    /// final choice is applied: the context's conversation, or a fresh empty one with the history's <c>MaxTokens</c> and token counter (the
    /// construction of <c>YamlLlmStep</c>). When the hook leaves the choice as it was, the virtual's own object is kept (a step that restores a
    /// saved conversation keeps it). Private and called from <see cref="ExecuteAsync"/>: the hook runs for every subclass, whatever its override of
    /// the virtual does.
    /// </summary>
    private async Task<ConversationContext> SelectConversationAsync(IStepResult input, PipelineContext context, int attempt, CancellationToken cancellationToken)
    {
        ConversationContext chosen = GetConversationContext(context);
        if (LlmHooks?.SelectConversation is not { } hook)
        {
            return chosen;
        }

        ConversationContext history = context.AsLlmContext(Name).Conversation;
        bool usesHistory = ReferenceEquals(chosen, history);
        SelectConversationArgs args = new(this, input, context, [.. history.History.Messages], attempt, cancellationToken) { UseHistory = usesHistory };
        await HookDispatch.NotifyAsync(nameof(LlmStepHooks.SelectConversation), Name, () => hook(args));

        if (args.UseHistory == usesHistory)
        {
            return chosen;
        }

        return args.UseHistory ? history : new ConversationContext(history.History.MaxTokens, history.History.TokenCounter);
    }

    /// <summary>
    /// Stores the conversation and the result of the turn in the context. Empty by default; subclasses override it to keep the turn.
    /// </summary>
    /// <param name="context">Pipeline context of the run.</param>
    /// <param name="conversation">Conversation of the turn.</param>
    /// <param name="result">Result of the turn.</param>
    protected virtual void AddConversationToContext(PipelineContext context, ConversationContext conversation, ILlmStepResult result)
    {
    }

    /// <summary>
    /// Builds the LLM request. Override for full control; use ConfigureLlmRequest for minor tweaks.
    /// </summary>
    protected virtual async Task<LlmRequest> BuildLlmRequestAsync(
        IStepResult input,
        PipelineContext context,
        ConversationContext conversation,
        CancellationToken cancellationToken)
    {


        var systemPrompt = await BuildSystemMessageAsync(input, context) ?? "";

        // The turn's tools: the effective ones (common, agent's and step's), plus load_skill when it has auto skills or an active skill has files.
        var state = GetState(context);
        var turnTools = ComposeTurnTools(state);
        state.TurnTools = turnTools;

        if (turnTools.Count > 0)
        {
            systemPrompt = EnrichSystemPromptWithToolGuidelines(systemPrompt, turnTools);
        }

        systemPrompt = EnrichSystemPromptWithSkills(systemPrompt, state, turnTools);

        if (TagHandlers?.Count > 0)
        {
            systemPrompt = EnrichSystemPromptWithTags(systemPrompt, TagHandlers);
        }

        // The sliding window is configured once, under AITaskAgent:Conversation, and every provider
        // honours it (the OpenAI service used to send the whole history regardless). When the step
        // runs outside DI the request keeps LlmRequest's own defaults.
        var conversationOptions = (context.ServiceProvider.GetService(typeof(IOptions<AITaskAgentOptions>)) as IOptions<AITaskAgentOptions>)
            ?.Value.Conversation;

        var toolDefinitions = turnTools.Select(t => t.GetDefinition()).ToList();

        var provider = GetProvider(context);
        var inference = GetInference(context);

        var request = new LlmRequest
        {
            // conversation already contains the user message — added explicitly in ExecuteAsync.
            // Do NOT call AddUserMessage here: BuildLlmRequestAsync must be side-effect-free
            // with respect to conversation state.
            Conversation = conversation,
            SystemPrompt = systemPrompt,
            Model = GetModel(context),
            Temperature = inference?.Temperature ?? provider?.Inference?.Temperature,
            MaxTokens = inference?.MaxTokens ?? provider?.Inference?.MaxTokens,
            // Resolved field by field: the typed bool properties read false when the key is absent, so
            // only the raw nullable option tells "role did not set it" apart from "role set false".
            UseMaxCompletionTokens = inference?.GetOption<bool?>(nameof(LlmInferenceSettings.UseMaxCompletionTokens))
                ?? provider?.Inference?.GetOption<bool?>(nameof(LlmInferenceSettings.UseMaxCompletionTokens))
                ?? false,
            Tools = toolDefinitions,
            UseStreaming = inference?.GetOption<bool?>(nameof(LlmInferenceSettings.UseStreaming))
                ?? provider?.Inference?.GetOption<bool?>(nameof(LlmInferenceSettings.UseStreaming))
                ?? false,
            BaseUrl = provider?.BaseUrl,
            ApiKey = provider?.ApiKey,
            ApiVersion = provider?.ApiVersion,
            UseSlidingWindow = conversationOptions?.UseSlidingWindow ?? true,
            SlidingWindowMaxTokens = conversationOptions?.SlidingWindowMaxTokens ?? 8192,
            // Automatically merges options from both levels
            Options = MergeOptions(
                provider?.Inference?.Options,
                inference?.Options)
        };

        request = ConfigureLlmRequest(request, context);
        // Resolved like UseStreaming: the role's (or fallback's) setting, else the provider's. Only the provider's
        // was read, so a role that declared JsonSupport never got native structured output.
        var jsonSupport = inference?.GetOption<bool?>(nameof(LlmInferenceSettings.JsonSupport))
            ?? provider?.Inference?.GetOption<bool?>(nameof(LlmInferenceSettings.JsonSupport))
            ?? false;
        request = ConfigureJsonResponse(request, jsonSupport);

        return request;
    }

    /// <summary>
    /// Override to tweak request parameters (temperature, max tokens, profile swap, etc.)
    /// without replacing the full BuildLlmRequestAsync.
    /// </summary>
    protected virtual LlmRequest ConfigureLlmRequest(LlmRequest request, PipelineContext context)
        => LlmHooks?.ConfigureRequest is { } hook
            ? HookDispatch.Transform(nameof(LlmStepHooks.ConfigureRequest), Name, () => hook(new ConfigureRequestArgs(this, request, context))) ?? request
            : request;

    private static JObject MergeOptions(params JObject?[] optionsList)
    {
        var result = new JObject();
        foreach (var options in optionsList)
        {
            if (options != null)
            {
                result.Merge(options, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Union });
            }
        }
        return result;
    }

    // ── Response parsing ─────────────────────────────────────────────────────

    /// <summary>
    /// Turns the provider's response into the step's result, through the <c>ParseResponse</c> hook when one is set and the built-in parsing otherwise.
    /// </summary>
    /// <param name="response">The provider's response.</param>
    /// <param name="context">Pipeline context of the run.</param>
    /// <returns>The result, or null with an error message when the response cannot be parsed.</returns>
    protected virtual Task<(IStepResult? Result, string? Error)> ParseLlmResponseAsync(
        LlmResult response,
        PipelineContext context)
        => LlmHooks?.ParseResponse is { } hook
            ? HookDispatch.AroundAsync(nameof(LlmStepHooks.ParseResponse), Name, hook,
                new ParseResponseArgs(this, response, context), () => ParseBuiltInAsync(response))
            : ParseBuiltInAsync(response);

    private Task<(IStepResult? Result, string? Error)> ParseBuiltInAsync(LlmResult response)
    {
        IStepResult? result = null;
        string? errorMsg;

        try
        {
            object? valueObj;
            var content = response.Content;

            if (ValueType == null)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("Response type is string, using content directly");
                }
                valueObj = content;
            }
            else if (!ValueType.IsClass || ValueType.IsPrimitive || ValueType == typeof(string))
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("Response type is {Type}, converting from string", ValueType.Name);
                }
                valueObj = LlmHelpers.ConvertOrThrow(content, ValueType);
            }
            else
            {
                var cleanContent = OptionalNulls.Remove(LlmHelpers.CleanJsonResponse(content), Schema);
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("Parsing JSON response as {Type}", ValueType.Name);
                }
                valueObj = JsonConvert.DeserializeObject(cleanContent, ValueType);

                if (valueObj == null)
                {
                    errorMsg = $"Your response could not be parsed as {ValueType.Name}.\nPlease ensure you return valid JSON matching the schema.";
                    return Task.FromResult<(IStepResult?, string?)>((null, errorMsg));
                }
            }

            result = CreateResult(valueObj);
            SetLlmMetrics(result, response);
            return Task.FromResult<(IStepResult?, string?)>((result, null));
        }
        catch (JsonException ex)
        {
            errorMsg = $"Your response contains invalid JSON. Error: {ex.Message}.\nPlease fix the JSON syntax and ensure it matches the required schema.";
        }
        catch (Exception ex)
        {
            errorMsg = $"Failed to parse response: {ex.Message}";
        }

        return Task.FromResult<(IStepResult?, string?)>((result, errorMsg));
    }

    /// <summary>
    /// The result a hook in another language writes as JSON in <c>parseResponse</c> (<see cref="ParseResponseArgs.Result"/>): converted to the
    /// step's value type (text when the step has none), with the response's metrics, as the built-in parsing builds it. Null stays null.
    /// </summary>
    /// <exception cref="InvalidOperationException">The value does not convert to the step's value type.</exception>
    internal IStepResult? ResultFromJson(JToken? value, LlmResult response)
    {
        if (value == null || value.Type is JTokenType.Null or JTokenType.Undefined)
        {
            return null;
        }

        object? converted = ValueType == null ? HookData.ToText(value) : HookData.Convert(value, ValueType);
        IStepResult result = CreateResult(converted);
        SetLlmMetrics(result, response);
        return result;
    }

    private static void SetLlmMetrics(IStepResult? result, LlmResult response)
    {
        if (result is not null and LlmStepResult llmResult)
        {
            llmResult.AssistantMessage = response.Content;
            llmResult.Reasoning = response.Reasoning;
            llmResult.Model = response.Model;
            llmResult.TokensUsed = response.TokensUsed;
            llmResult.CostUsd = response.CostUsd;
            llmResult.FinishReason = response.FinishReason;
            llmResult.ToolLoopStopMessage = response.Candidates.Count > 0 ? response.Candidates[0].ToolLoopStopMessage : null;
        }
    }

    private void UpdateContextMetrics(PipelineContext context, LlmResult response)
    {
        var model = GetModel(context);
        var llmServiceName = GetLlmService(context)?.Name;

        // The context keeps its token and cost figures whether metrics are on or not: they are run data, not telemetry.
        var metrics = Metrics.Enabled;
        if (metrics)
        {
            Metrics.LlmRequests.Add(1,
                new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.LlmModel, model),
                new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.LlmProvider, llmServiceName));
        }

        if (response.TokensUsed.HasValue)
        {
            context.Metadata["TokensUsed"] = response.TokensUsed.Value;
            if (metrics)
            {
                Metrics.LlmTokens.Add(response.TokensUsed.Value,
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.LlmModel, model),
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.LlmProvider, llmServiceName));
            }
        }

        if (response.CostUsd.HasValue)
        {
            context.Metadata["CostUsd"] = response.CostUsd.Value;
            if (metrics)
            {
                Metrics.LlmCost.Add((double)response.CostUsd.Value,
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.LlmModel, model),
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.LlmProvider, llmServiceName));
            }
        }
    }

    // ── JSON response configuration ──────────────────────────────────────────

    private LlmRequest ConfigureJsonResponse(LlmRequest request, bool jsonSupport)
    {

        if (Schema == null)
        {
            return request;
        }

        var jsonCapability = jsonSupport ? JsonResponseCapability.JsonSchema : JsonResponseCapability.None;

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug("Configuring JSON response for {TypeName} with provider capability: {Capability}",
                ValueType.Name, jsonCapability);
        }

        return jsonCapability switch
        {
            JsonResponseCapability.JsonSchema => request with
            {
                ResponseFormat = new ResponseFormatOptions
                {
                    Type = ResponseFormatType.JsonObject,
                    JsonSchema = Schema
                },
            },

            _ => request with
            {
                SystemPrompt = LlmHelpers.InjectSchemaInSystemPrompt(request.SystemPrompt, Schema)
            }
        };
    }

    private static string EnrichSystemPromptWithToolGuidelines(string? basePrompt, IList<ITool> tools)
    {
        var guidelines = tools
            //.Where(t => !string.IsNullOrWhiteSpace(t.UsageGuidelines))
            .Select(t => $"- **{t.Name}**: {t.UsageGuidelines ?? t.Description}")
            .ToList();

        if (guidelines.Count == 0)
        {
            return basePrompt ?? string.Empty;
        }

        var sb = new StringBuilder();

        if (!string.IsNullOrEmpty(basePrompt))
        {
            sb.AppendLine(basePrompt);
            sb.AppendLine();
        }

        sb.AppendLine("## TOOL USAGE GUIDELINES");
        sb.AppendLine("Be proactive: use tools directly without asking for confirmation.");
        sb.AppendLine();

        foreach (var guideline in guidelines)
        {
            sb.AppendLine(guideline);
        }

        return sb.ToString();
    }

    private static string EnrichSystemPromptWithTags(string? basePrompt, List<ITagHandler> handlers)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(basePrompt))
        {
            sb.AppendLine(basePrompt);
        }

        var tagList = string.Join(", ", handlers.Select(h => $"<{h.TagName}>"));

        sb.AppendLine();
        sb.AppendLine("## IN-TEXT ACTION TAGS (NOT TOOLS)");
        sb.AppendLine($"Besides your tools you have these action tags: {tagList}.");
        sb.AppendLine("A tag is executed by TYPING it literally in your reply text, exactly as documented below. It is not a function:");
        sb.AppendLine("none of these names exists in your tools list, so a tool_call with one of them always fails and wastes a turn.");
        sb.AppendLine();
        sb.AppendLine("**How the user sees it:** the text between the opening and closing tag is hidden and replaced by a one-line");
        sb.AppendLine("reference (e.g. `[write_file: demo.py (1.2 KB) — Prime numbers script]`). So, right after the closing tag, always");
        sb.AppendLine("add one or two sentences saying what you did - never end your reply on the closing tag.");
        sb.AppendLine();
        sb.AppendLine("### TAG REFERENCE");
        foreach (var handler in handlers)
        {
            sb.AppendLine(handler.GetInstructions());
            sb.AppendLine("---");
        }

        return sb.ToString();
    }
}


/// <summary>
/// Generic typed LLM step. Inherits ALL execution logic from BaseLlmStep.
/// </summary>
public class BaseLlmStep<TIn, TOut>(
    string name,
    LlmAgent agent,
    string prompt,
    string? systemPrompt = null

    ) : BaseLlmStep(
        name,
        agent,
        typeof(TIn),
        typeof(TOut),
        prompt,
        systemPrompt
    ), IStep<TIn, TOut>
    where TIn : IStepResult
    where TOut : ILlmStepResult
{
    /// <inheritdoc />
    protected override Task<IStepResult> ExecuteAsync(
        IStepResult input,
        PipelineContext context,
        int attempt,
        IStepResult? lastStepResult,
        CancellationToken cancellationToken)
    {
        if (!input.GetType().IsAssignableTo(typeof(TIn)))
        {
            try
            {
                input = StepResultFactory.CreateStepResult<TIn>(this, input.Value);
            }
            catch
            {
                throw new InvalidOperationException(
                    $"Step '{Name}' expected input type '{typeof(TIn).Name}' but received '{input.GetType().Name}'.");
            }
        }
        return base.ExecuteAsync(input, context, attempt, lastStepResult, cancellationToken);
    }

    // ── Type-safe helpers ────────────────────────────────────────────────────

    /// <summary>
    /// Creates a typed result with the value, or with the error when one is given.
    /// </summary>
    /// <param name="value">The value of the result, or null.</param>
    /// <param name="error">The error of the result, or null.</param>
    /// <returns>The typed result.</returns>
    new protected TOut CreateResult(object? value = null, IStepError? error = null)
        => (TOut)base.CreateResult(value, error);

    /// <summary>
    /// Creates a typed error result with the message and the exception that caused it.
    /// </summary>
    /// <param name="message">Error message.</param>
    /// <param name="exception">The exception that caused the error, or null.</param>
    /// <returns>The typed error result.</returns>
    new protected TOut CreateErrorResult(string message, Exception? exception = null)
        => (TOut)base.CreateErrorResult(message, exception);

    // ── IStep<TIn, TOut> explicit implementations ────────────────────────────

    Type IStep.InputType => typeof(TIn);
    Type IStep.OutputType => typeof(TOut);

    async Task<TOut> IStep<TIn, TOut>.ExecuteAsync(
        TIn input,
        PipelineContext context,
        int attempt,
        TOut? lastStepResult,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteAsync(input, context, attempt, lastStepResult, cancellationToken);
        if (result is TOut typed)
        {
            return typed;
        }

        // A suspended turn returns an AwaitingInputResult, which no TOut can carry. Only a pipeline can
        // suspend and resume the step, so a typed direct call gets a clear error, not an invalid cast.
        if (result.SuspendInfo != null)
        {
            throw new InvalidOperationException(
                $"Step '{Name}' suspended its turn ({result.SuspendInfo}): a suspension is not a {typeof(TOut).Name}. " +
                "Run the step through IPipeline.ExecuteAsync to suspend and resume it.");
        }

        return (TOut)result;
    }

}
