namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// A model profile: the provider and model a step calls, with its inference settings and the fallbacks tried when a
/// call fails. It says nothing about what the model is asked to do: that is the <see cref="LlmAgent"/> that uses it.
/// </summary>
/// <remarks>
/// From configuration, each entry of <c>AITaskAgent:LlmProviders:Profiles</c> (or of the legacy <c>Roles</c>) is a
/// profile of its name, with the profile defaults already merged into its <see cref="Inference"/> and into each
/// fallback's (see <see cref="LlmProfileDefaults"/>). See <see cref="ILlmAgentResolver"/> to look one up by name.
/// </remarks>
public sealed record LlmProfile
{
    /// <summary>Name of the profile in the configuration; null for a profile built in code.</summary>
    public string? Name { get; init; }

    /// <summary>Provider the profile calls.</summary>
    public required LlmProvider Provider { get; init; }

    /// <summary>Model the profile calls on its provider.</summary>
    public required string Model { get; init; }

    /// <summary>Inference settings of the profile; they override the provider's, key by key. Null: the provider's.</summary>
    public LlmInferenceSettings? Inference { get; init; }

    /// <summary>Fallbacks tried in order when a call fails with a provider error. Empty: none.</summary>
    public IReadOnlyList<LlmFallback> Fallbacks { get; init; } = [];
}
