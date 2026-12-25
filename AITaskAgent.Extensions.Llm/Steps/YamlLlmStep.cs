using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Attributes;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Streaming;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Support;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.Support.Template;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using NJsonSchema;
using System.ComponentModel;
using System.Runtime.Serialization;

namespace AITaskAgent.YAML.Steps;

/// <summary>
/// Configurable LLM step, the one a YAML pipeline declares with <c>type: LlmStep</c>.
/// Inherits all execution logic (retry, tools, telemetry, streaming, provider fallback) from
/// <see cref="BaseLlmStep"/>; it only wires the declared prompts, profile (or agent) and JSON schemas.
/// </summary>
/// <remarks>
/// <para>
/// The step registry creates it through DI and then populates its configuration from JSON, so it
/// is built before the agent it should run as is known. It starts on <see cref="UnresolvedAgent"/> (a
/// <see cref="NullLlmService"/> that throws if ever invoked) and resolves the real one from
/// <see cref="LlmEnvironment"/> (<see cref="ILlmAgentResolver.GetAgent"/>) as soon as its configuration has been
/// populated (the <c>[OnDeserialized]</c> callback): <see cref="ProfileName"/>, or the environment's
/// <see cref="LlmEnvironment.DefaultProfile"/>. A name the environment does not have is looked up in the
/// <see cref="ILlmAgentResolver"/> of the step's services, which also answers the agents of a catalog
/// (<c>AddAgentsFromDirectory</c>). An unknown name is an error at that moment, so a YAML
/// pipeline that names a missing profile fails while it is being built, not when it runs. Its <c>systemPrompt</c> goes
/// after the agent's, and its <c>tools</c> are added to the agent's (see <see cref="LlmAgent"/>).
/// </para>
/// <para>
/// Without an output schema the result is an <see cref="LlmStringStepResult"/>. With one
/// (<see cref="OutputJsonSchema"/>, assigned from <c>outputSchema</c>) the result is an
/// <see cref="LlmJsonStepResult"/>, the schema goes to the provider as response format (or into the
/// system prompt) through <see cref="Schema"/>, and the response is validated against it; an
/// invalid response is retried with the validation errors as feedback.
/// </para>
/// </remarks>
[StepTag("LlmStep")]
[Description("LLM call with declared prompts and profile; optional JSON output schema.")]
public class YamlLlmStep : BaseLlmStep, IJsonSchemaStep
{
    private readonly ITemplateProvider? _templateProvider;
    private readonly IOptions<LlmEnvironment>? _llmEnvironment;
    private readonly IServiceProvider? _services;
    private JsonSchema? _outputJsonSchema;

    /// <summary>
    /// Creates the step without a service provider. Both services are optional; without a provider no name in
    /// <see cref="ToolNames"/> can be resolved (<see cref="ResolveTools"/> fails if any is given) and the agent is
    /// resolved from <paramref name="llmEnvironment"/> only.
    /// </summary>
    /// <param name="templateProvider">Provider that resolves template names, if any.</param>
    /// <param name="llmEnvironment">LLM environment options, if any.</param>
    public YamlLlmStep(ITemplateProvider? templateProvider = null, IOptions<LlmEnvironment>? llmEnvironment = null)
        : this(services: null, templateProvider, llmEnvironment)
    {
    }

    /// <summary>
    /// Constructor the step registry uses: <paramref name="services"/> is the provider the pipeline is
    /// built with, where the names in <see cref="ToolNames"/> are looked up (<see cref="ResolveTools"/>).
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public YamlLlmStep(IServiceProvider? services, ITemplateProvider? templateProvider = null, IOptions<LlmEnvironment>? llmEnvironment = null)
        : base(
            $"YamlLlmStep-{Guid.NewGuid()}",
            UnresolvedAgent,
            typeof(IStepResult),
            typeof(LlmStringStepResult),
            prompt: string.Empty)
    {
        _templateProvider = templateProvider;
        _llmEnvironment = llmEnvironment;
        _services = services;
    }

    /// <summary>
    /// Placeholder agent used until the real one is resolved. Its service throws on any call, so a
    /// step that reaches execution without a resolved agent fails with a clear message instead of
    /// silently talking to the wrong provider.
    /// </summary>
    private static LlmAgent UnresolvedAgent => LlmAgent.FromProfile(new LlmProfile
    {
        Provider = new LlmProvider { Service = new NullLlmService() },
        Model = string.Empty
    });

    /// <summary>
    /// Name of the LLM profile (or of an agent the resolver knows). Optional; falls back to the environment's default profile.
    /// </summary>
    [Description("LLM profile name (or agent name); defaults to the configured default profile.")]
    public string? ProfileName { get; set; }

    /// <summary>Prompt sent as user message. Template name or inline template text.</summary>
    [Description("User message: template name or inline template over input and context.")]
    public string? UserPrompt { get; set; }

    /// <summary>
    /// When true (default), the step uses the shared pipeline conversation history.
    /// When false, the step starts with a clean conversation context, useful for steps
    /// whose output depends only on their input and system prompt, not on prior turns.
    /// </summary>
    [Description("Use the shared conversation history (default true).")]
    public bool UseConversationHistory { get; set; } = true;

    /// <summary>
    /// Names of the step's own tools (YAML key <c>tools</c>), offered with the agent's (<see cref="BaseLlmStep.EffectiveTools"/>).
    /// Resolved by <see cref="ResolveTools"/> when the configuration has been populated.
    /// </summary>
    [JsonProperty("tools")]
    [Description("Names of the step's tools, offered with the agent's.")]
    public List<string>? ToolNames { get; set; }

    // ── Inherited properties a YAML step cannot use ──────────────────────────
    // The registry describes every public writable property that is not [JsonIgnore]d, and the YAML
    // factory rejects any key outside that description. Hiding these four keeps `prompt:` (ignored here:
    // the message is UserPrompt) and the three that need a live object (tools, tagHandlers, enrichable)
    // from being accepted and then silently doing nothing or failing with a deserialization error.

    /// <summary>Not configurable from YAML: the user message is <see cref="UserPrompt"/>.</summary>
    [JsonIgnore]
    public override string? Prompt
    {
        get => base.Prompt;
        set => base.Prompt = value;
    }

    /// <summary>Not configurable from YAML as live objects: <c>tools</c> lists names (<see cref="ToolNames"/>).</summary>
    [JsonIgnore]
    public override IList<ITool> Tools
    {
        get => base.Tools;
        set => base.Tools = value;
    }

    /// <summary>Not configurable from YAML: handlers are live objects.</summary>
    [JsonIgnore]
    public override List<ITagHandler> TagHandlers
    {
        get => base.TagHandlers;
        init => base.TagHandlers = value;
    }

    /// <summary>Not configurable from YAML: enrichers are live objects.</summary>
    [JsonIgnore]
    public override IEnrichable? Enrichable
    {
        get => base.Enrichable;
        set => base.Enrichable = value;
    }

    /// <inheritdoc/>
    [JsonIgnore]
    public JsonSchema? InputJsonSchema { get; set; }

    /// <inheritdoc/>
    /// <remarks>Setting it switches <see cref="StepBase.OutputType"/> between <see cref="LlmStringStepResult"/> and <see cref="LlmJsonStepResult"/>.</remarks>
    [JsonIgnore]
    public JsonSchema? OutputJsonSchema
    {
        get => _outputJsonSchema;
        set
        {
            _outputJsonSchema = value;
            OutputType = value == null ? typeof(LlmStringStepResult) : typeof(LlmJsonStepResult);
        }
    }

    /// <summary>The declared output schema, when there is one; otherwise the type-derived default.</summary>
    protected override JsonSchema? Schema => _outputJsonSchema ?? base.Schema;

    /// <summary>
    /// Resolves the agent: <see cref="ProfileName"/>, or the environment's default (<see cref="ILlmAgentResolver.GetAgent"/>).
    /// Both misses are hard errors: running a step against the wrong model silently is worse than refusing to start.
    /// </summary>
    /// <exception cref="InvalidOperationException">No environment, or the name is not configured.</exception>
    public void ResolveAgent()
    {
        LlmEnvironment? env = _llmEnvironment?.Value;
        ILlmAgentResolver? registered = _services?.GetService(typeof(ILlmAgentResolver)) as ILlmAgentResolver;
        ILlmAgentResolver resolver = env ?? registered
            ?? throw new InvalidOperationException(
                "An LLM step needs an LlmEnvironment and none is configured. " +
                "Register the framework services and provide the AITaskAgent:LlmProviders section.");

        // The environment the step was given first (its profiles), then the host's resolver (an agent catalog, say).
        if (env != null && registered != null && !ReferenceEquals(env, registered)
            && !env.TryGetAgent(ProfileName, out _) && registered.TryGetAgent(ProfileName, out LlmAgent? agent))
        {
            SetAgent(agent);
            return;
        }

        SetAgent(resolver.GetAgent(ProfileName));
    }

    /// <summary>Resolves the agent (<see cref="ResolveAgent"/>).</summary>
    [Obsolete("Use ResolveAgent.", DiagnosticId = "AITASK001")]
    public void ResolveRole() => ResolveAgent();

    /// <summary>
    /// Replaces <see cref="Tools"/> with the tools named in <see cref="ToolNames"/>, looked up (ignoring
    /// case) in the provider the step was created with: its <see cref="ITool"/> services first, then its
    /// <see cref="ITools"/> registry, then the <see cref="ToolAlias"/> services. Known limitation: the <see cref="ITools"/> service that
    /// <c>AddAITaskAgent()</c> registers is the process-wide <see cref="AITaskAgent.LLM.Tools.Implementation.AvailableTools.Instance"/>, which every provider's
    /// <c>UseAITaskAgent()</c> fills with its <see cref="ITool"/> services, so with two providers in one process a name registered
    /// by either one is found here. Does nothing when no names are given. The agent's tools are offered
    /// with these in any case (<see cref="BaseLlmStep.EffectiveTools"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">A name is not available; the message lists the available ones.</exception>
    public void ResolveTools()
    {
        if (ToolNames is not { Count: > 0 } names)
        {
            return;
        }

        Dictionary<string, ITool> available = new(StringComparer.OrdinalIgnoreCase);
        foreach (ITool tool in _services?.GetServices<ITool>() ?? [])
        {
            available.TryAdd(tool.Name, tool);
        }

        foreach (ITool tool in _services?.GetService<ITools>()?.GetAllTools() ?? [])
        {
            available.TryAdd(tool.Name, tool);
        }

        // Aliases last: a bare name wins, an alias only reaches what another tool of the same name shadows.
        foreach (ToolAlias alias in _services?.GetServices<ToolAlias>() ?? [])
        {
            available.TryAdd(alias.Name.Trim(), alias.Tool);
        }

        List<string> missing = [.. names.Where(n => string.IsNullOrWhiteSpace(n) || !available.ContainsKey(n.Trim()))];
        if (missing.Count > 0)
        {
            string list = available.Count > 0
                ? string.Join(", ", available.Keys.Order(StringComparer.OrdinalIgnoreCase))
                : "(none registered)";
            throw new InvalidOperationException(
                $"Tool(s) {string.Join(", ", missing.Select(n => $"'{n}'"))} not available. Available tools: {list}.");
        }

        Tools = [.. names.Select(n => available[n.Trim()]).Distinct()];
    }

    /// <summary>Runs once the registry has populated the configuration (Newtonsoft callback).</summary>
    [OnDeserialized]
    internal void OnConfigured(StreamingContext context)
    {
        ResolveTools();
        ResolveAgent();
    }

    // ── BaseLlmStep hooks ────────────────────────────────────────────────────

    /// <remarks>
    /// Does not call <c>base</c> (its default message is <c>Prompt</c>, which a YAML step does not use); it feeds
    /// its own rendering to the same hook dispatcher the base uses, so <c>hooks.buildUserMessage</c> wraps it.
    /// </remarks>
    protected override Task<string?> BuildUserMessageAsync(IStepResult input, PipelineContext context)
        => DispatchUserMessageHook(input, context, () => Task.FromResult<string?>(
            UserPrompt != null
                ? PromptTemplateResolver.Resolve(UserPrompt, input, context, _templateProvider)
                : JsonConvert.SerializeObject(input.Value ?? input)));

    /// <remarks>See <see cref="BuildUserMessageAsync"/>: same dispatcher, own rendering as <c>next</c>.</remarks>
    protected override Task<string?> BuildSystemMessageAsync(IStepResult input, PipelineContext context)
        => DispatchSystemMessageHook(input, context, () => Task.FromResult(LlmAgent.ComposeSystemPrompt(
            Render(Agent.SystemPrompt, input, context), Render(SystemPrompt, input, context))));

    private string? Render(string? template, IStepResult input, PipelineContext context) =>
        string.IsNullOrWhiteSpace(template) ? null : PromptTemplateResolver.Resolve(template, input, context, _templateProvider);

    /// <inheritdoc />
    protected override ConversationContext GetConversationContext(PipelineContext context)
    {
        ConversationContext conversation = context.AsLlmContext(Name).Conversation;
        return UseConversationHistory
            ? conversation
            : new ConversationContext(conversation.History.MaxTokens, conversation.History.TokenCounter);
    }

    /// <summary>Binds the parsed JSON result to the declared schema, so its validation applies it.</summary>
    protected override async Task<(IStepResult? Result, string? Error)> ParseLlmResponseAsync(LlmResult response, PipelineContext context)
    {
        (IStepResult? result, string? error) = await base.ParseLlmResponseAsync(response, context);
        if (result is LlmJsonStepResult json)
        {
            json.Schema = _outputJsonSchema;
        }

        return (result, error);
    }
}
