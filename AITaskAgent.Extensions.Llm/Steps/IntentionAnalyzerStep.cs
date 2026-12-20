using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Results;
using AITaskAgent.Observability.Events;
using AITaskAgent.Support.Template;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace AITaskAgent.LLM.Steps;


/// <summary>
/// Routing step that asks the model to choose one of a fixed set of intention options.
/// </summary>
/// <typeparam name="TIn">Type of the input result.</typeparam>
public class IntentionAnalyzerStep<TIn> : TemplateLlmStep<TIn, LlmIntentionResult>, IRouterOptions
    where TIn : IStepResult
{
    private const string DefaultSystemTemplate = "Analyze and clarify the user's intention.";

    /// <summary>
    /// The option catalogue, appended to whatever system prompt is in force.
    /// </summary>
    /// <remarks>
    /// Kept separate from <see cref="DefaultSystemTemplate"/> because the two used to be one
    /// string: supplying a custom system prompt replaced the default and took the catalogue with
    /// it, leaving the model to guess options it had never been shown while the step went on
    /// validating its answer against them.
    /// </remarks>
    private const string OptionsTemplate = "\n\nChoose one of these options:\n{{ context.options }}";
    private const string DefaultUserTemplate = "{{ input }}";

    private readonly IEnumerable<IntentionOption> _options;

    /// <summary>
    /// Creates an analyzer over the given options. The ids of the options are the only answers accepted.
    /// </summary>
    /// <param name="name">Name of the step.</param>
    /// <param name="agent">The agent the step runs as (see <see cref="LlmAgent"/>).</param>
    /// <param name="options">Options the model may choose from.</param>
    /// <param name="promptTemplateName">Template of the user message. The input text when null.</param>
    /// <param name="systemPromptTemplateName">Instruction text added after the agent's system prompt. A built-in text when null.</param>
    /// <param name="templateProvider">Provider that resolves template names, if any.</param>
    /// <param name="tools">Names of the tools the step offers.</param>
    /// <exception cref="System.ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="System.ArgumentException"><paramref name="options"/> is empty.</exception>
    public IntentionAnalyzerStep(
        string name,
        LlmAgent agent,
        IList<IntentionOption> options,
        string? promptTemplateName = null,
        string? systemPromptTemplateName = null,
        ITemplateProvider? templateProvider = null,
        IList<string>? tools = null)
        : base(name, agent, templateProvider, tools,
               promptTemplateName ?? DefaultUserTemplate,
               (systemPromptTemplateName ?? DefaultSystemTemplate) + OptionsTemplate)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));

        if (!options.Any())
        {
            throw new ArgumentException("Options for intention analysis cannot be empty.", nameof(options));
        }

        // Definir la variable con las opciones y sus descripciones para el LLM

        var optionsText = string.Join("\n", options.Select(o => $"- **{o.Id}**: {o.Description}"));
        SetVariable("options", optionsText);
    }

    IList<string> IRouterOptions.Options => [.. _options.Select(o => o.Id)];

    /// <summary>
    /// The system prompt built in the constructor is always literal composed text -
    /// the agent's system prompt, then the caller's text (or <see cref="DefaultSystemTemplate"/>) +
    /// <see cref="OptionsTemplate"/> - never a bare file name, even when a <c>templateProvider</c>
    /// is supplied for the user prompt. Resolving it through the provider would look up a file that
    /// can't exist (its "name" is a multi-paragraph string) and, on a miss, either throw
    /// (<c>validateTemplates: true</c>) or return null and fall back to the raw, unrendered text -
    /// leaving the model with a literal <c>{{ context.options }}</c> placeholder instead of the
    /// interpolated option catalogue. Forcing this to null makes <c>TemplateLlmStep</c> render the
    /// composed text directly via the template engine instead.
    /// </summary>
    protected override ITemplateProvider? SystemTemplateProvider => null;


    /// <inheritdoc />
    protected override async Task FinalizeAsync(IStepResult result, PipelineContext context, CancellationToken cancellationToken)
    {
        await base.FinalizeAsync(result, context, cancellationToken);


        if (result?.Value is Intention intention)
        {
            await context.SendEventAsync(new LlmResponseEvent
            {
                StepName = Name,
                StepPath = context.CurrentStepPath,
                Content = intention.UserFeedback?.Message ?? "",
                FinishReason = FinishReason.Stop,
                IsThinking = false,
                CorrelationId = context.CorrelationId
            }, cancellationToken);

            // The JSON answer that base.FinalizeAsync just wrote as the turn's assistant message is replaced by the
            // feedback (or dropped). Only that message: the last one used to be removed blindly, and when the turn
            // was not written to this conversation (a selectConversation hook choosing a fresh one, an empty user
            // message) that was a message of an earlier turn.
            var conversation = context.AsLlmContext(Name).Conversation;
            var messages = conversation.History.Messages;
            var answer = (result as ILlmStepResult)?.AssistantMessage;
            if (messages.Count > 0 && messages[^1] is { Role: LlmConstants.MessageRoles.Assistant } last
                && answer != null && last.Content == answer)
            {
                conversation.History.RemoveMessage(messages.Count - 1);

                if (intention.UserFeedback?.NeedMoreInfo ?? false)
                {
                    conversation.AddAssistantMessage(JsonConvert.SerializeObject(intention.UserFeedback));
                }
            }
            else
            {
                Logger.LogWarning(
                    "Step {StepName}: the last message of the conversation is not this turn's answer; it is left as it is.",
                    Name);
            }

        }

    }
}