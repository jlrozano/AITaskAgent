namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// Root LLM configuration section.
/// Contains connection targets and behavior presets.
/// </summary>
public sealed class LlmEnvironment
{
    /// <summary>
    /// Available connection provider.
    /// Key = target name, Value = connection credentials and provider-specific defaults.
    /// </summary>
    public Dictionary<string, LlmProvider> Providers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per-Step behavior configurations.
    /// Key = preset name (or Step name), Value = model + inference parameter overrides.
    /// </summary>
    public Dictionary<string, LlmRole> Roles { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Default preset name used when a Step has no matching entry in <see cref="Roles"/>.
    /// </summary>
    /// <remarks>
    /// Settable, not init-only: <c>ConfigureLlmEnvironmentOptions.Configure</c> receives an already
    /// constructed <see cref="LlmEnvironment"/> (the standard <c>IConfigureOptions&lt;T&gt;</c>
    /// pattern) and must be able to overwrite this scalar from configuration, the same way it
    /// populates <see cref="Providers"/> and <see cref="Roles"/> in place.
    /// </remarks>
    public string DefaultRole { get; set; } = "default";

    public List<FallbackProviderSettings> FallbackProviders { get; init; } = [];

    /// <summary>
    /// Defaults of every role, as configured under <c>AITaskAgent:LlmProviders:RoleDefaults</c> (null when there are
    /// none). Informative: when the configuration is bound they are already merged into <see cref="LlmRole.Inference"/>
    /// and <see cref="LlmFallback.Inference"/> of each role and fallback (see <see cref="LlmRoleDefaults"/>).
    /// </summary>
    public LlmRoleDefaults? RoleDefaults { get; set; }
}

/// <summary>
/// What every role takes when it does not say otherwise (<c>AITaskAgent:LlmProviders:RoleDefaults</c>). It is shaped
/// like a role entry without <c>Provider</c> and <c>Model</c>, so its <c>Inference</c> is written exactly as a role's.
/// </summary>
/// <remarks>
/// Precedence of an inference setting, lowest first: the provider's <c>Inference</c>, these defaults, the role's own
/// <c>Inference</c> (or the fallback's, while a fallback is in use), and last what a step's <c>configureRequest</c> hook
/// writes. Every level is merged key by key - a key of a higher level replaces the same key of a lower one, an array is
/// united with the lower one's - never object by object. A default applies to a role only when the service of the
/// role's provider declares that key in its schema (<c>ILlmService.Describe</c>): one it does not declare is ignored for
/// that provider, without error. Roles and providers built in code, not from configuration, do not get them.
/// </remarks>
public sealed class LlmRoleDefaults
{
    /// <summary>Inference settings every role starts from.</summary>
    public LlmInferenceSettings? Inference { get; init; }
}

public class FallbackProviderSettings
{
    /// <summary>
    /// Name of the fallback provider (must match a key in <see cref="LlmEnvironment.Providers"/>).
    /// </summary>
    public string Provider { get; init; } = string.Empty;
    /// <summary>
    /// Model to use for the fallback provider.
    /// Example: "gemini-2.5-flash", "openai/gpt-4o", "qwen/qwen3-32b"
    /// </summary>
    public string Model { get; init; } = string.Empty;
    /// <summary>
    /// Optional inference settings for this fallback.
    /// </summary>
    public LlmInferenceSettings? Inference { get; init; }
}
