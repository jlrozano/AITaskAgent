using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Support;
using AITaskAgent.LLM.Tools.Implementation;
using AITaskAgent.Support.Template;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.LLM.Steps;

/// <summary>
/// Stateful LLM step that uses templates for prompts.
/// Templates are looked up by name in an <see cref="ITemplateProvider"/> (or taken as inline text) and rendered with the
/// input and the context by <see cref="PromptTemplateResolver"/>.
/// Uses context.Conversation for stateful conversation history.
/// </summary>
/// <typeparam name="TIn">Input step result type</typeparam>
/// <typeparam name="TOut">Output LLM result type</typeparam>
public class TemplateLlmStep<TIn, TOut> : BaseLlmStep<TIn, TOut>
    where TIn : IStepResult
    where TOut : ILlmStepResult
{
    private readonly ITemplateProvider? _templateProvider;
    private readonly Dictionary<string, object?> _variables = [];

    /// <summary>
    /// Creates a step whose prompts are templates. Without explicit templates they are named after the step.
    /// </summary>
    /// <param name="name">Name of the step.</param>
    /// <param name="agent">The agent the step runs as: its profile, instructions, tools and skills (see <see cref="LlmAgent"/>).</param>
    /// <param name="templateProvider">Provider that resolves template names, if any.</param>
    /// <param name="tools">Names of the step's own tools, added to the agent's. Unknown names are reported and skipped.</param>
    /// <param name="promptTemplateString">Template of the user prompt, or its name. Defaults to the agent's <see cref="LlmAgent.PromptTemplate"/>, else the step name plus <c>_prompt.md</c>.</param>
    /// <param name="systemTemplateString">
    /// The step's part of the system prompt (a template or its name), after the agent's. Null: only the agent's, or, when
    /// the agent has none, the step name plus <c>_system.md</c>.
    /// </param>
    public TemplateLlmStep(
        string name,
        LlmAgent agent,
        ITemplateProvider? templateProvider = null,
        IList<string>? tools = null,
        string? promptTemplateString = null,
        string? systemTemplateString = null

    ) : base(
            name,
            agent,
            string.IsNullOrWhiteSpace(promptTemplateString) ? (agent.PromptTemplate ?? $"{name}_prompt.md") : promptTemplateString,
            !string.IsNullOrEmpty(systemTemplateString) ? systemTemplateString
                : string.IsNullOrWhiteSpace(agent.SystemPrompt) ? $"{name}_system.md" : null)
    {
        // The step's own tools, added to the agent's (BaseLlmStep composes them). A name not in the registry is reported
        // (a warning on the first run: the logger only exists then) instead of vanishing.
        if (tools != null)
        {
            var found = AvailableTools.Instance.GetTools([.. tools]);
            Tools = found.ToList();
            _missingToolNames = [.. tools.Where(n => !found.Any(t => string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase)))];
        }
        _templateProvider = templateProvider;
    }

    /// <summary>Tool names given to the constructor that the tool registry did not have; warned about once.</summary>
    private IReadOnlyList<string> _missingToolNames = [];

    private int _missingToolsWarned;

    /// <summary>
    /// Reads a template variable. Keys are case-insensitive.
    /// </summary>
    /// <param name="key">Name of the variable.</param>
    /// <returns>The value, or null when the variable is not set.</returns>
    public object? GetVariable(string key)
    {
        return _variables.TryGetValue(key.ToLowerInvariant(), out var value) ? value : null;
    }

    /// <summary>
    /// Sets a template variable, used when the prompts are rendered. Keys are case-insensitive.
    /// </summary>
    /// <param name="key">Name of the variable.</param>
    /// <param name="value">Value of the variable.</param>
    public void SetVariable(string key, object? value)
    {
        _variables[key.ToLowerInvariant()] = value;
    }

    /// <summary>
    /// Removes a template variable.
    /// </summary>
    /// <param name="key">Name of the variable.</param>
    public void RemoveVariable(string key)
    {
        _variables.Remove(key.ToLowerInvariant());
    }

    /// <summary>
    /// Removes all template variables.
    /// </summary>
    public void ClearVariables()
    {
        _variables.Clear();
    }

    /// <inheritdoc />
    protected override async Task<string?> BuildUserMessageAsync(IStepResult input, PipelineContext context)
    {
        if (_missingToolNames.Count > 0 && Interlocked.Exchange(ref _missingToolsWarned, 1) == 0)
        {
            Logger.LogWarning(
                "Step {StepName}: tool(s) {Tools} are not registered in AvailableTools and the step runs without them.",
                Name, string.Join(", ", _missingToolNames));
        }

        var rawPrompt = await base.BuildUserMessageAsync(input, context);
        return PromptTemplateResolver.Resolve(rawPrompt, input, context, _templateProvider, _variables);
    }


    /// <summary>
    /// The system message: the agent's system prompt and the step's, each rendered as a template, the agent's first
    /// (<see cref="LlmAgent.ComposeSystemPrompt"/>). The agent's is looked up by name in the constructor's template provider
    /// first, the step's in <see cref="SystemTemplateProvider"/>.
    /// </summary>
    protected override Task<string?> BuildSystemMessageAsync(IStepResult input, PipelineContext context)
        => DispatchSystemMessageHook(input, context, () => Task.FromResult(LlmAgent.ComposeSystemPrompt(
            Render(Agent.SystemPrompt, input, context, _templateProvider), Render(SystemPrompt, input, context, SystemTemplateProvider))));

    private string? Render(string? template, IStepResult input, PipelineContext context, ITemplateProvider? provider) =>
        string.IsNullOrWhiteSpace(template) ? null : PromptTemplateResolver.Resolve(template, input, context, provider, _variables);

    /// <summary>
    /// The provider used to resolve the step's system prompt as a template <b>name</b> (the agent's own system prompt always
    /// uses the constructor's provider). Defaults to the
    /// same <see cref="ITemplateProvider"/> passed to the constructor (matching
    /// <see cref="BuildUserMessageAsync"/>), but a subclass that composes its system prompt from
    /// literal fragments rather than a bare file name (e.g. appending an option catalogue) should
    /// override this to return null, so that composed text is rendered directly instead of being
    /// looked up on disk as if it were a template name.
    /// </summary>
    protected virtual ITemplateProvider? SystemTemplateProvider => _templateProvider;

}
