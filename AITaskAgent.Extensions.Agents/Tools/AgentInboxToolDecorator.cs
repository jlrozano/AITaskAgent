using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Agents.Tools;

/// <summary>
/// Wraps a sub-agent's tool so that messages sent to the process while it works reach it: after the real tool runs,
/// any message waiting in the process's inbox is appended to the tool result, clearly delimited. The coordinator wraps
/// every tool of every catalog agent with it.
/// </summary>
/// <remarks>
/// <para>
/// The inbox is found from the <see cref="PipelineContext"/> the call receives, never from this instance: the same
/// agent step (and so the same decorator) can run in two workers at once. Outside a coordinator worker the decorator
/// is a pass-through. If the inner tool throws, the messages stay in the inbox; a message appended in a tool batch
/// after which the model is not called again (a cut turn) goes back to the inbox, and the coordinator delivers
/// whatever is left as the input of a re-activation.
/// </para>
/// <para>
/// Why it derives from <see cref="LlmTool"/> and re-implements <see cref="ITool"/>: <c>BaseLlmStep</c> takes a tool's
/// result summary (<c>ToolResultRetention.Summarize</c>) only from an <see cref="LlmTool"/>, so deriving is what keeps
/// the inner tool's <see cref="SummarizeResult"/>. Re-implementing the interface routes every call through
/// <see cref="ExecuteAsync"/> here instead of <see cref="LlmTool"/>'s own, which would send a second pair of tool
/// events, apply a second timeout and log the inner tool's turn-ending exceptions as failures. Every member of
/// <see cref="ITool"/> is forwarded explicitly, <see cref="UsageGuidelines"/> and <see cref="IsReadOnly"/> included:
/// as default interface members they would otherwise fall back to the defaults.
/// </para>
/// </remarks>
public sealed class AgentInboxToolDecorator : LlmTool, ITool
{
    /// <summary>Wraps <paramref name="inner"/>.</summary>
    public AgentInboxToolDecorator(ITool inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        Inner = inner;
    }

    /// <summary>The wrapped tool.</summary>
    public ITool Inner { get; }

    /// <inheritdoc/>
    public override string Name => Inner.Name;

    /// <inheritdoc/>
    public override string Description => Inner.Description;

    /// <inheritdoc/>
    public override string? UsageGuidelines => Inner.UsageGuidelines;

    /// <inheritdoc/>
    public override bool IsReadOnly => Inner.IsReadOnly;

    /// <inheritdoc/>
    public override ToolDefinition GetDefinition() => Inner.GetDefinition();

    /// <summary>The inner tool's summary when it is an <see cref="LlmTool"/>; the default summary otherwise.</summary>
    public override string SummarizeResult(string argumentsJson, string result) =>
        Inner is LlmTool tool ? tool.SummarizeResult(argumentsJson, result) : DefaultResultSummary(Inner.Name, argumentsJson, result);

    /// <summary>Only for <see cref="LlmTool"/>'s contract; <see cref="GetDefinition"/> returns the inner definition.</summary>
    protected override BinaryData ParametersSchema => BinaryData.FromString(Inner.GetDefinition().ParametersJsonSchema ?? "{}");

    /// <summary>
    /// Runs the inner tool and appends the process's pending messages. Hides <see cref="LlmTool"/>'s method and, through
    /// the re-implemented <see cref="ITool"/>, is what every caller of the interface reaches.
    /// </summary>
    public new async Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken = default)
    {
        string result = await Inner.ExecuteAsync(argumentsJson, context, stepName, logger, cancellationToken);
        return AgentContextBinding.TryGetWorker(context, out AgentSession? session, out AgentProcess? process)
            && session.TryDrainInbox(process, out string? block)
            ? result + block
            : result;
    }

    /// <summary>Reached only through <see cref="LlmTool"/>'s own <c>ExecuteAsync</c> on a reference typed as such.</summary>
    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken) =>
        ExecuteAsync(argumentsJson, context, Name, logger, cancellationToken);
}
