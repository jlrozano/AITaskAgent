using AITaskAgent.LLM.Configuration;
using NJsonSchema;

namespace OpenAILLmService;

/// <summary>
/// The properties the services of this assembly read, as schema pieces (<see cref="LlmProviderSchema"/>): what the
/// chat-completions transport reads (<see cref="AddChatCompletions"/>) and what the Responses one reads
/// (<see cref="AddResponses"/>). Each service adds its own connection properties.
/// </summary>
internal static class OpenAIProviderSchemas
{
    private const string Passthrough =
        " Any other key of Inference.Options is sent as it is in the request body.";

    /// <summary>An empty schema of a service of this assembly: unknown options are forwarded, not ignored.</summary>
    public static JsonSchema Create(string description) => LlmProviderSchema.Create(description + Passthrough, additionalOptions: true);

    /// <summary>
    /// Values of the API's reasoning effort (reasoning_effort, reasoning.effort), from least to most. Suggested, not closed:
    /// each model takes a subset, and the services send whatever they are given.
    /// </summary>
    public static readonly string[] ReasoningEfforts = ["none", "minimal", "low", "medium", "high", "xhigh"];

    /// <summary>
    /// The chat-completions reasoning_effort, declared and marked as the reasoning option. The key was already forwarded as it
    /// is (it is not a key the service reads); this only describes it.
    /// </summary>
    public static JsonSchema AddReasoningEffort(this JsonSchema schema)
    {
        schema.AddOption("reasoning_effort", JsonObjectType.String,
            "Reasoning effort of a reasoning model, sent as it is in the request body; the values are the API's and depend on the model.",
            LlmProviderSchema.AllScopes);
        schema.MarkReasoning("reasoning_effort", ReasoningEfforts);
        return schema;
    }

    /// <summary>The options of the prices the Azure model listing adds (see <see cref="AzureRetailPrices"/>).</summary>
    public static JsonSchema AddAzurePricing(this JsonSchema schema)
    {
        schema.AddOption(AzureRetailPrices.RegionKey, JsonObjectType.String,
            "Azure region whose public retail prices fill the model list, for example westeurope. Empty: a region named in the host of BaseUrl, else " + AzureRetailPrices.DefaultRegion + ". Only the region is sent to the prices API.",
            LlmProviderSchema.ProviderOnly);
        schema.AddOption(AzureRetailPrices.DeploymentTypeKey, JsonObjectType.String,
            "Deployment type whose prices fill the model list.",
            LlmProviderSchema.ProviderOnly, AzureRetailPrices.Global,
            [AzureRetailPrices.Global, AzureRetailPrices.DataZone, AzureRetailPrices.Regional]);
        return schema;
    }

    /// <summary>What <see cref="OpenAILlmService"/> reads from a request besides the connection.</summary>
    public static JsonSchema AddChatCompletions(this JsonSchema schema)
    {
        schema
            .AddInference(nameof(LlmInferenceSettings.Temperature))
            .AddInference(nameof(LlmInferenceSettings.TopP))
            .AddInference(nameof(LlmInferenceSettings.MaxTokens),
                description: "Maximum number of tokens of the answer: max_tokens, or max_completion_tokens with UseMaxCompletionTokens or a reasoning model name.")
            .AddInference(nameof(LlmInferenceSettings.Stop))
            .AddInference(nameof(LlmInferenceSettings.UseMaxCompletionTokens),
                description: "Send MaxTokens as max_completion_tokens instead of max_tokens. A model whose name looks like a reasoning model gets it anyway.");
        return schema.AddTransport();
    }

    /// <summary>What <see cref="OpenAIResponsesLlmService"/> reads from a request besides the connection.</summary>
    public static JsonSchema AddResponses(this JsonSchema schema)
    {
        schema
            .AddInference(nameof(LlmInferenceSettings.Temperature),
                description: "Sampling temperature. Not sent to a reasoning model unless its effort is 'none'.")
            .AddInference(nameof(LlmInferenceSettings.TopP),
                description: "Nucleus sampling threshold. Not sent to a reasoning model unless its effort is 'none'.")
            .AddInference(nameof(LlmInferenceSettings.MaxTokens), description: "Maximum number of tokens of the answer (max_output_tokens).");
        schema.AddTransport();

        schema.AddOption("reasoning_effort", JsonObjectType.String,
            "Reasoning effort, sent as reasoning.effort (the values are the API's; 'none' re-enables Temperature and TopP).",
            LlmProviderSchema.AllScopes);
        schema.MarkReasoning("reasoning_effort", ReasoningEfforts);
        schema.AddOption("reasoning_summary", JsonObjectType.String, "Reasoning summary, sent as reasoning.summary.", LlmProviderSchema.AllScopes);
        schema.AddOption("reasoning", JsonObjectType.Object,
            "The API's reasoning object, sent as it is; reasoning_effort and reasoning_summary fill the fields it leaves out.",
            LlmProviderSchema.AllScopes);
        schema.AddOption("verbosity", JsonObjectType.String, "Verbosity of the answer, sent as text.verbosity.", LlmProviderSchema.AllScopes);
        return schema;
    }

    /// <summary>The transport both services share: streaming, structured output, timeouts, call gate and retries.</summary>
    private static JsonSchema AddTransport(this JsonSchema schema)
    {
        schema
            .AddInference(nameof(LlmInferenceSettings.UseStreaming))
            .AddInference(nameof(LlmInferenceSettings.JsonSupport))
            .AddInference(nameof(LlmInferenceSettings.RequestTimeoutSeconds), (int)OpenAILlmService.DefaultRequestTimeout.TotalSeconds,
                "Per-attempt limit, in seconds, of a non-streaming call; 0 or less: no limit.")
            .AddInference(nameof(LlmInferenceSettings.StreamingInactivityTimeoutSeconds), (int)OpenAILlmService.DefaultStreamingInactivityTimeout.TotalSeconds,
                "Longest wait, in seconds, for the next line of a stream; 0 or less: no limit.");

        schema.AddOption(OpenAILlmService.StreamingNoProgressTimeoutSecondsKey, JsonObjectType.Integer,
            "Longest provider time, in seconds, without a useful event of a stream (text, reasoning or tool-call delta, output item, completion); keep-alives and status events do not restart it. 0 or less: no limit.",
            LlmProviderSchema.AllScopes, (int)OpenAILlmService.DefaultStreamingNoProgressTimeout.TotalSeconds);

        schema.AddOption(OpenAILlmService.MaxConcurrentRequestsKey, JsonObjectType.Integer,
            "Most calls in flight at once per base URL and model; 0 or less: no limit. The gate is shared by every profile on the same base URL and model, and the value of the first call that creates it wins.",
            LlmProviderSchema.ProviderAndProfile, OpenAILlmService.DefaultMaxConcurrentRequests);
        schema.AddOption(OpenAILlmService.RetryMaxAttemptsKey, JsonObjectType.Integer,
            "Attempts per call, the first one included. The default is the one of the service's retry policy, which a host can replace when it creates the service.",
            LlmProviderSchema.AllScopes, OpenAILlmService.DefaultRetryMaxAttempts);
        schema.AddOption(OpenAILlmService.RetryInitialDelaySecondsKey, JsonObjectType.Number,
            "Seconds of the first backoff and floor of every wait after a 429 or 503. The default is the one of the service's retry policy.",
            LlmProviderSchema.AllScopes, OpenAILlmService.DefaultRetryInitialDelay.TotalSeconds);
        schema.AddOption(OpenAILlmService.RetryMaxDelaySecondsKey, JsonObjectType.Number,
            "Ceiling, in seconds, of a retry wait. The default is the one of the service's retry policy.",
            LlmProviderSchema.AllScopes, OpenAILlmService.DefaultRetryMaxDelay.TotalSeconds);
        return schema;
    }
}
