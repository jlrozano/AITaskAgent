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
/// Templates are loaded via ITemplateProvider and merged with input data using ITemplateEngine.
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

    public TemplateLlmStep(
        string name,
        LlmRole role,
        ITemplateProvider? templateProvider = null,
        IList<string>? tools = null,
        string? promtTemplateString = null,
        string? systemTemplateString = null

    ) : base(
            name,
            role,
            string.IsNullOrWhiteSpace(promtTemplateString) ? $"{name}_prompt.md" : promtTemplateString,
            string.IsNullOrEmpty(systemTemplateString) ? (role.SystemPrompt ?? $"{name}_system.md") : systemTemplateString)
    {
        // No names keeps the role's tools (BaseLlmStep's default), as YamlLlmStep does; replacing them with an empty
        // list silently dropped them. A name not in the registry is reported (a warning on the first run: the logger
        // only exists then) instead of vanishing.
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

    public object? GetVariable(string key)
    {
        return _variables.TryGetValue(key.ToLowerInvariant(), out var value) ? value : null;
    }

    public void SetVariable(string key, object? value)
    {
        _variables[key.ToLowerInvariant()] = value;
    }

    public void RemoveVariable(string key)
    {
        _variables.Remove(key.ToLowerInvariant());
    }

    public void ClearVariables()
    {
        _variables.Clear();
    }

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


    protected override async Task<string?> BuildSystemMessageAsync(IStepResult input, PipelineContext context)
    {

        var rawSystemPrompt = await base.BuildSystemMessageAsync(input, context);
        return PromptTemplateResolver.Resolve(rawSystemPrompt, input, context, SystemTemplateProvider, _variables);
    }

    /// <summary>
    /// The provider used to resolve the system prompt as a template <b>name</b>. Defaults to the
    /// same <see cref="ITemplateProvider"/> passed to the constructor (matching
    /// <see cref="BuildUserMessageAsync"/>), but a subclass that composes its system prompt from
    /// literal fragments rather than a bare file name (e.g. appending an option catalogue) should
    /// override this to return null, so that composed text is rendered directly instead of being
    /// looked up on disk as if it were a template name.
    /// </summary>
    protected virtual ITemplateProvider? SystemTemplateProvider => _templateProvider;

}
