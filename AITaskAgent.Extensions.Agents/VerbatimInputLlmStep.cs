using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;

namespace AITaskAgent.Agents;

/// <summary>
/// An LLM step whose user message is its input, verbatim, and whose answer is plain text: the step the coordinator
/// builds for the agent creator and for every created agent. A host can use it for its principal and its catalog too.
/// </summary>
/// <remarks>
/// The coordinator hands every task and every notice over as the step input, and that text comes from the user, from
/// other agents and from whatever their tools read. It is not put through the template renderer (as a
/// <c>TemplateLlmStep</c> with <c>{{ input }}</c> would), whose <c>@[path]</c> include runs after the interpolation and
/// would copy a local file into the prompt. Its system prompt, tools and skills are the agent's with the step's added
/// (see <see cref="LlmAgent"/>).
/// </remarks>
public sealed class VerbatimInputLlmStep : BaseLlmStep<StepResult<string>, LlmStringStepResult>
{
    /// <summary>A step named <paramref name="name"/> that runs as <paramref name="agent"/>, with <paramref name="systemPrompt"/> after the agent's.</summary>
    /// <param name="name">Name of the step.</param>
    /// <param name="agent">The agent: its profile, instructions, tools and skills.</param>
    /// <param name="systemPrompt">The step's part of the system prompt, after the agent's; null: only the agent's.</param>
    public VerbatimInputLlmStep(string name, LlmAgent agent, string? systemPrompt = null)
        : base(name, agent, "(the step input)", systemPrompt)
    {
    }

    /// <inheritdoc/>
    protected override Task<string?> BuildUserMessageAsync(IStepResult input, PipelineContext context) =>
        DispatchUserMessageHook(input, context, () => Task.FromResult<string?>(input.Value as string ?? input.Value?.ToString() ?? string.Empty));
}
