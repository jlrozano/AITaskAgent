namespace AITaskAgent.Configuration;

/// <summary>
/// Timeout configuration options.
/// </summary>
public sealed class TimeoutOptions
{
    /// <summary>Default timeout for entire pipeline execution: 10 minutes. Used by the pipeline <c>AddAITaskAgentCore</c> registers; a <c>Pipeline</c> built by hand without arguments uses 60 minutes.</summary>
    public TimeSpan DefaultPipelineTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Default timeout for individual step execution, across all its retries: 1 minute. Used by the pipeline <c>AddAITaskAgentCore</c> registers; a <c>Pipeline</c> built by hand without arguments uses 30 minutes.</summary>
    public TimeSpan DefaultStepTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Limit of one tool call made by an LLM step, for tools derived from <c>LlmTool</c> that set no
    /// <c>ExecutionTimeout</c> of their own. Default: no limit (<see cref="Timeout.InfiniteTimeSpan"/>); zero or a
    /// negative value also means no limit. When it fires, the call ends as a tool error returned to the model and the
    /// step goes on. The limit cancels the token the tool receives, so a tool that ignores its token is not cut.
    /// </summary>
    /// <remarks>
    /// Does not apply to MCP tools: <c>McpToolWrapper</c> implements <c>ITool</c> directly, not <c>LlmTool</c>. Each of
    /// those calls is bounded by the server's <c>McpServerConfig.TimeoutSeconds</c> (30 by default) on every transport,
    /// stdio included, and ends the same way: a <c>TimeoutException</c> naming the tool and the limit, returned to the
    /// model while the step goes on.
    /// </remarks>
    public TimeSpan DefaultToolTimeout { get; init; } = Timeout.InfiniteTimeSpan;

    /// <summary>Timeout for streaming activity (resets on each chunk).</summary>
    /// <remarks>
    /// Never read by anything: the inactivity limit depends on the model, so it lives with the provider's or the role's
    /// inference settings, where the <c>ILlmService</c> that reads the stream can see it. Kept only so existing
    /// configuration and code that set it still bind and compile.
    /// </remarks>
    [Obsolete("Not read by the framework. Use LlmInferenceSettings.StreamingInactivityTimeoutSeconds on the provider or the role.")]
    public TimeSpan StreamingActivityTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
