namespace AITaskAgent.Core.Execution;

/// <summary>
/// Options for pipeline execution timeouts. Injectable via IOptions&lt;PipelineOptions&gt;.
/// <c>AddAITaskAgent</c> fills them from <c>AITaskAgentOptions.Timeouts</c> and passes them to the
/// <see cref="Pipeline"/> constructor it registers; a pipeline built by hand takes them as constructor arguments.
/// </summary>
public sealed class PipelineOptions
{
    /// <summary>
    /// Suggested configuration section name, <c>Pipeline</c>, for a host that binds these options itself. The framework does not
    /// bind it: <c>AddAITaskAgent</c> takes the values from <c>AITaskAgentOptions.Timeouts</c>.
    /// </summary>
    public const string SectionName = "Pipeline";

    /// <summary>
    /// Default timeout for the entire pipeline execution.
    /// </summary>
    public TimeSpan DefaultPipelineTimeout { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Default timeout for individual steps.
    /// Individual steps can override this via IStep.Timeout.
    /// </summary>
    public TimeSpan DefaultStepTimeout { get; set; } = TimeSpan.FromMinutes(30);
}
