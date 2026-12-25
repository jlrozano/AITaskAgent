using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.Support.Template;

namespace AITaskAgent.LLM.Steps;

/// <summary>
/// Stateless LLM step that uses templates for prompts.
/// Templates are looked up by name in an <see cref="ITemplateProvider"/> (or taken as inline text) and rendered with the
/// input and the context, as in <see cref="TemplateLlmStep{TIn, TOut}"/>.
/// Creates a clean conversation context for each execution (does not persist history).
/// </summary>
/// <remarks>
/// A turn that suspends (a tool or tag asked for input, see <see cref="AITaskAgent.Core.Execution.PipelineSuspension"/>)
/// keeps its fresh conversation through the suspension: <see cref="BaseLlmStep"/> saves the turn,
/// conversation included, as data in the pipeline context and rebuilds it when the run resumes. Nothing
/// is kept in fields, so one instance can serve concurrent runs, and the turn survives a persistent
/// context storage. See docs/guides/human-in-the-loop.md.
/// </remarks>
/// <typeparam name="TIn">Input step result type</typeparam>
/// <typeparam name="TOut">Output LLM result type</typeparam>
public class StatelessTemplateLlmStep<TIn, TOut>(
    string name,
    LlmAgent agent,
    ITemplateProvider? templateProvider = null,
    IList<string>? tools = null,
    string? promptTemplateString = null,
    string? systemTemplateString = null
) : TemplateLlmStep<TIn, TOut>(name, agent, templateProvider, tools, promptTemplateString, systemTemplateString)

    where TIn : IStepResult
    where TOut : ILlmStepResult
{
    /// <summary>
    /// A clean conversation for every invocation (and again after a provider fallback restarts it), with the token limit
    /// and the token counter of the context's conversation history. A resumed turn does not come through here: the base
    /// step restores the conversation it saved when the turn suspended.
    /// </summary>
    /// <remarks>
    /// The agent's <c>MaxTokens</c> inference setting is not used here: it limits the response the model writes, not the
    /// history (it used to be taken as the history limit, so an agent with <c>MaxTokens: 1024</c> got a 1024-token history).
    /// </remarks>
    protected override ConversationContext GetConversationContext(PipelineContext context)
    {
        var history = context.AsLlmContext(Name).Conversation.History;
        return new(history.MaxTokens, history.TokenCounter);
    }
}
