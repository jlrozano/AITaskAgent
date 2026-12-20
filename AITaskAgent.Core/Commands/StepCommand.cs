using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Core.Commands;

/// <summary>
/// A command that runs a step (an LLM step, a group, a whole flow) on the caller's <see cref="CommandContext.Pipeline"/>,
/// through the running pipeline (retries, timeouts, hooks, events and the steps it adds with <c>NextSteps</c>), as a
/// router runs the route it picks.
/// </summary>
/// <remarks>
/// The step receives, by default, the command's arguments as a <c>StepResult&lt;string&gt;</c>; <see cref="InputFactory"/>
/// builds another input. Each run goes under a path of its own (<c>command/{name}/{id}</c>), so the pipeline never
/// returns the cached result of a previous run, and what the run left on the context under that path (the cached step
/// results, the state its steps keep in the metadata) is removed when the command ends. A step on an LLM context talks
/// on that context's conversation: a command meant to leave the conversation alone should run a step with a
/// conversation of its own.
/// <para>
/// A command does not suspend: nobody resumes it, since the next input of the user goes to the host, not to the
/// command. When the step stops to wait for input (it returns a <c>SuspendInfo</c>, or a tool asked for input), the
/// command ends <see cref="CommandStatus.Failed"/> with a message that says so, and the suspension is undone: the
/// context is left as it was before (the suspension of the host's own run, if it had one, included).
/// </para>
/// Like any step run on a context, two commands must not run at the same time on the same context.
/// </remarks>
public class StepCommand : ICommand
{
    /// <summary>A command that runs <paramref name="step"/>.</summary>
    /// <param name="name">Name without the slash.</param>
    /// <param name="description">One line for the <c>/</c> menu.</param>
    /// <param name="step">The step to run.</param>
    /// <param name="usage">How to call it, or null.</param>
    public StepCommand(string name, string description, IStep step, string? usage = null)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Description = description ?? throw new ArgumentNullException(nameof(description));
        Step = step ?? throw new ArgumentNullException(nameof(step));
        Usage = usage;
    }

    /// <inheritdoc/>
    public string Name { get; }

    /// <inheritdoc/>
    public string Description { get; }

    /// <inheritdoc/>
    public string? Usage { get; }

    /// <inheritdoc/>
    public bool UserInvocable { get; init; } = true;

    /// <summary>The step the command runs.</summary>
    public IStep Step { get; }

    /// <summary>Builds the step's input from the call; null (the default) passes the arguments as a <c>StepResult&lt;string&gt;</c>.</summary>
    public Func<CommandContext, IStepResult>? InputFactory { get; init; }

    /// <inheritdoc/>
    public async Task<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Pipeline is not { } pipeline)
        {
            return CommandResult.Failure($"Command '/{Name}' runs the step '{Step.Name}' and needs a pipeline context; none was given.");
        }

        IStepResult input = InputFactory?.Invoke(context) ?? new StepResult<string>(new EmptyStep("/" + Name), context.Arguments);

        SuspensionState before = SuspensionState.Read(pipeline);
        IStepResult? result = null;
        pipeline.AddPathPart($"command/{Name}/{Guid.NewGuid():N}");
        string scope = pipeline.CurrentStepPath;
        try
        {
            result = await pipeline.ExecuteStepsWithNextStepsAsync([Step], input, "/" + Name, cancellationToken);
        }
        finally
        {
            pipeline.RemovePathPart();
            Forget(pipeline, scope);
            if (result?.SuspendInfo != null)
            {
                before.Restore(pipeline);
            }
        }

        IStepResult finished = result!;
        return finished.SuspendInfo != null
            ? CommandResult.Failure(
                $"Command '/{Name}': the step '{Step.Name}' stopped to wait for input, and a command cannot wait: it ended without an answer.")
                with { StepResult = finished }
            : ToCommandResult(finished);
    }

    /// <summary>
    /// Removes what the run left on the context under <paramref name="scope"/>: the cached results of its steps and the
    /// metadata its steps keyed by their path (the saved turn of an LLM step, for one). The scope holds a new id, so
    /// nothing else matches it.
    /// </summary>
    private static void Forget(PipelineContext pipeline, string scope)
    {
        foreach (string key in pipeline.StepResults.Keys)
        {
            if (key == scope || key.StartsWith(scope + "/", StringComparison.Ordinal))
            {
                pipeline.StepResults.TryRemove(key, out _);
            }
        }

        foreach (string key in pipeline.Metadata.Keys)
        {
            if (key.Contains(scope, StringComparison.Ordinal))
            {
                pipeline.Metadata.TryRemove(key, out _);
            }
        }
    }

    /// <summary>The suspension keys of a context, as they were before the command ran, to put back if the step suspended.</summary>
    private sealed class SuspensionState
    {
        private readonly List<(string Key, bool Present, object? Value)> _entries = [];

        public static SuspensionState Read(PipelineContext context)
        {
            SuspensionState state = new();
            foreach (string key in new[]
            {
                PipelineResume.ResumeStateKey(context),
                PipelineResume.SuspendedStepPathKey(context),
                PipelineResume.PendingResumeKey(context),
                PipelineSuspension.RequestKey(context),
                PipelineSuspension.PausedRequestKey(context),
                PipelineSuspension.ResponseKey(context)
            })
            {
                bool present = context.Metadata.TryGetValue(key, out object? value);
                state._entries.Add((key, present, value));
            }

            return state;
        }

        public void Restore(PipelineContext context)
        {
            foreach ((string key, bool present, object? value) in _entries)
            {
                if (present)
                {
                    context.Metadata[key] = value;
                }
                else
                {
                    context.Metadata.TryRemove(key, out _);
                }
            }
        }
    }

    /// <summary>
    /// The command's result from the step's: a failure with the step's error, or a success whose message is the step's
    /// value as text (see <see cref="DescribeValue"/>). The step's result always travels in <see cref="CommandResult.StepResult"/>.
    /// </summary>
    protected virtual CommandResult ToCommandResult(IStepResult result) =>
        result.HasError
            ? CommandResult.Failure(result.Error!.Message, result.Error.OriginalException) with { StepResult = result }
            : CommandResult.Success(DescribeValue(result.Value), result.Value) with { StepResult = result };

    /// <summary>The value as text for the user: a string as is, JSON as indented JSON, anything else serialized; null for none.</summary>
    protected virtual string? DescribeValue(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string text:
                return text;
            case JToken token:
                return token.ToString(Formatting.Indented);
        }

        try
        {
            return JsonConvert.SerializeObject(value, Formatting.Indented);
        }
        catch (JsonException)
        {
            return value.ToString();
        }
    }
}
