namespace AITaskAgent.Core.Execution;

/// <summary>
/// Options for pipeline execution timeouts. Injectable via IOptions&lt;PipelineOptions&gt;.
/// <c>AddAITaskAgentCore</c> (also called by <c>AddAITaskAgent</c>) fills them from <c>AITaskAgentOptions.Timeouts</c> and passes them to the
/// <see cref="Pipeline"/> constructor it registers; a pipeline built by hand takes them as constructor arguments.
/// </summary>
public sealed class PipelineOptions
{
    /// <summary>
    /// Suggested configuration section name, <c>Pipeline</c>, for a host that binds these options itself. The framework does not
    /// bind it: <c>AddAITaskAgentCore</c> takes the values from <c>AITaskAgentOptions.Timeouts</c>.
    /// </summary>
    public const string SectionName = "Pipeline";

    /// <summary>
    /// Default timeout for the entire pipeline execution. 60 minutes here, which is what a <see cref="Pipeline"/> built by hand
    /// without arguments uses; <c>AddAITaskAgentCore</c> overwrites it with <c>TimeoutOptions.DefaultPipelineTimeout</c> (also 60 minutes by default).
    /// </summary>
    public TimeSpan DefaultPipelineTimeout { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Default timeout for individual steps, across all their retries.
    /// Individual steps can override this via IStep.Timeout. 10 minutes here, which is what a <see cref="Pipeline"/> built by
    /// hand without arguments uses; <c>AddAITaskAgentCore</c> overwrites it with <c>TimeoutOptions.DefaultStepTimeout</c> (also 10 minutes by default).
    /// </summary>
    public TimeSpan DefaultStepTimeout { get; set; } = TimeSpan.FromMinutes(10);
}
