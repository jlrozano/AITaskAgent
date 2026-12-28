using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;

namespace KitsDemo;

/// <summary>
/// The step of a chat turn. The framework rewinds the conversation when a turn ends and records nothing of one cut by the time limit, the
/// user or a failure; <see cref="BeforeFinalize"/> runs just before, while what the turn's tools read is still there.
/// </summary>
internal sealed class ChatTurnStep(string name, LlmAgent agent, string prompt, string? systemPrompt)
    : BaseLlmStep<LlmStringStepResult, LlmStringStepResult>(name, agent, prompt, systemPrompt)
{
    public Action? BeforeFinalize { get; set; }

    protected override Task FinalizeAsync(IStepResult result, PipelineContext context, CancellationToken cancellationToken)
    {
        BeforeFinalize?.Invoke();
        return base.FinalizeAsync(result, context, cancellationToken);
    }
}
