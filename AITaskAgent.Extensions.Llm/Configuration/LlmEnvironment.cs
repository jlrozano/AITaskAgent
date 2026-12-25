using System.Diagnostics.CodeAnalysis;

namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// Root LLM configuration section.
/// Contains connection targets and behavior presets.
/// </summary>
/// <remarks>
/// Look profiles and agents up by name with <see cref="ILlmAgentResolver"/>, which it implements: <see cref="Profiles"/>
/// and <see cref="Agents"/> first, then the entries of the obsolete <c>Roles</c> that an environment built in code may
/// still fill (converted on the fly).
/// </remarks>
public sealed class LlmEnvironment : ILlmAgentResolver
{
    /// <summary>
    /// The configured providers.
    /// Key = provider name, Value = its connection data, inference defaults, models and service.
    /// </summary>
    public Dictionary<string, LlmProvider> Providers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Roles of an environment built in code (provider, model, inference, fallbacks, system prompt, tools, skills). Nothing
    /// fills it from configuration any more: a <c>Profiles</c> entry (or a legacy <c>Roles</c> one) is published in
    /// <see cref="Profiles"/> and <see cref="Agents"/>. The resolver still reads what code puts here.
    /// </summary>
    [Obsolete("Roles are profiles and agents now: use Profiles, Agents or the resolver (GetProfile, GetAgent). It is no longer filled " +
              "from configuration; an environment built in code may still fill it. It is removed in 1.0.", DiagnosticId = "AITASK001")]
    public Dictionary<string, LlmRole> Roles { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The model profiles, by name. From configuration, one per entry of <c>AITaskAgent:LlmProviders:Profiles</c> (or of the
    /// legacy <c>Roles</c>), with the profile defaults (<see cref="ProfileDefaults"/>) merged into its inference and into
    /// its fallbacks'.
    /// </summary>
    public Dictionary<string, LlmProfile> Profiles { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The agents of the configuration, by name. From configuration, only the entries of the legacy
    /// <c>AITaskAgent:LlmProviders:Roles</c> key: an agent without a name (<see cref="LlmAgent.Name"/> null) on the profile
    /// of the same name, with the entry's system prompt and skills. A <c>Profiles</c> entry is not an agent: the resolver
    /// turns it into one (<see cref="LlmAgent.FromProfile"/>) when asked for an agent of its name.
    /// </summary>
    public Dictionary<string, LlmAgent> Agents { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Name of the profile a step that names none runs on (<c>AITaskAgent:LlmProviders:DefaultProfile</c>, or the legacy
    /// <c>DefaultRole</c>); <c>"default"</c> when the configuration says nothing.
    /// </summary>
    /// <remarks>
    /// Settable, not init-only: <c>ConfigureLlmEnvironmentOptions.Configure</c> receives an already
    /// constructed <see cref="LlmEnvironment"/> (the standard <c>IConfigureOptions&lt;T&gt;</c>
    /// pattern) and must be able to overwrite this scalar from configuration, the same way it
    /// populates <see cref="Providers"/> and <see cref="Profiles"/> in place.
    /// </remarks>
    public string DefaultProfile { get; set; } = "default";

    /// <summary>The name of the default profile (<see cref="DefaultProfile"/>), under its former name.</summary>
    [Obsolete("Use DefaultProfile. It is removed in 1.0.", DiagnosticId = "AITASK001")]
    public string DefaultRole
    {
        get => DefaultProfile;
        set => DefaultProfile = value;
    }

    /// <summary>
    /// Fallback providers declared at the root of the configuration section, as written. The binder uses them as the
    /// fallbacks of every profile that declares none of its own (<c>Fallbacks</c> absent or empty).
    /// </summary>
    public List<FallbackProviderSettings> FallbackProviders { get; init; } = [];

    /// <summary>
    /// Defaults of every profile, as configured under <c>AITaskAgent:LlmProviders:ProfileDefaults</c> (or the legacy
    /// <c>RoleDefaults</c>); null when there are none. Informative: when the configuration is bound they are already merged
    /// into <see cref="LlmProfile.Inference"/> and <see cref="LlmFallback.Inference"/> of each profile and fallback (see
    /// <see cref="LlmProfileDefaults"/>).
    /// </summary>
    public LlmProfileDefaults? ProfileDefaults { get; set; }

    /// <summary>The profile defaults (<see cref="ProfileDefaults"/>), under their former name and type.</summary>
    [Obsolete("Use ProfileDefaults. It is removed in 1.0.", DiagnosticId = "AITASK001")]
    public LlmRoleDefaults? RoleDefaults
    {
        get => ProfileDefaults == null ? null : new LlmRoleDefaults { Inference = ProfileDefaults.Inference };
        set => ProfileDefaults = value == null ? null : new LlmProfileDefaults { Inference = value.Inference };
    }

#pragma warning disable AITASK001 // The resolver still reads the roles an environment built in code fills.

    /// <inheritdoc/>
    public IReadOnlyList<string> Names =>
        [.. Agents.Keys.Concat(Profiles.Keys).Concat(Roles.Keys).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <inheritdoc/>
    public string DefaultName => DefaultProfile;

    /// <inheritdoc/>
    public bool TryGetProfile(string? name, [NotNullWhen(true)] out LlmProfile? profile)
    {
        string key = string.IsNullOrWhiteSpace(name) ? DefaultProfile : name.Trim();
        if (Profiles.TryGetValue(key, out profile))
        {
            return true;
        }

        if (Agents.TryGetValue(key, out LlmAgent? agent))
        {
            profile = agent.Profile;
            return true;
        }

        profile = Roles.TryGetValue(key, out LlmRole? role) ? role.ToProfile(key) : null;
        return profile != null;
    }

    /// <inheritdoc/>
    public bool TryGetAgent(string? name, [NotNullWhen(true)] out LlmAgent? agent)
    {
        string key = string.IsNullOrWhiteSpace(name) ? DefaultProfile : name.Trim();
        if (Agents.TryGetValue(key, out agent))
        {
            return true;
        }

        if (Profiles.TryGetValue(key, out LlmProfile? profile))
        {
            agent = LlmAgent.FromProfile(profile);
            return true;
        }

        agent = Roles.TryGetValue(key, out LlmRole? role) ? role.ToAgent(key) : null;
        return agent != null;
    }

#pragma warning restore AITASK001

    /// <inheritdoc/>
    public LlmProfile GetProfile(string? name = null) =>
        TryGetProfile(name, out LlmProfile? profile) ? profile : throw NotConfigured(name);

    /// <inheritdoc/>
    public LlmAgent GetAgent(string? name = null) =>
        TryGetAgent(name, out LlmAgent? agent) ? agent : throw NotConfigured(name);

    private InvalidOperationException NotConfigured(string? name)
    {
        IReadOnlyList<string> names = Names;
        string available = names.Count > 0 ? string.Join(", ", names) : "(none configured)";
        return new InvalidOperationException(
            $"LLM profile or agent '{(string.IsNullOrWhiteSpace(name) ? DefaultProfile : name.Trim())}' is not configured. Available: {available}.");
    }
}

/// <summary>
/// What every profile takes when it does not say otherwise (<c>AITaskAgent:LlmProviders:ProfileDefaults</c>, or the
/// legacy <c>RoleDefaults</c>). It is shaped like a profile entry without <c>Provider</c> and <c>Model</c>, so its
/// <c>Inference</c> is written exactly as a profile's.
/// </summary>
/// <remarks>
/// Precedence of an inference setting, lowest first: the provider's <c>Inference</c>, these defaults, the profile's own
/// <c>Inference</c> (or the fallback's, while a fallback is in use), the agent's settings, and last what a step's
/// <c>configureRequest</c> hook writes. Every level is merged key by key - a key of a higher level replaces the same key of
/// a lower one, an array is united with the lower one's - never object by object. A default applies to a profile only
/// when the service of the profile's provider declares that key in its schema (<c>ILlmService.Describe</c>): one it does
/// not declare is ignored for that provider, without error. Profiles and providers built in code, not from
/// configuration, do not get them.
/// </remarks>
public sealed class LlmProfileDefaults
{
    /// <summary>Inference settings every profile starts from.</summary>
    public LlmInferenceSettings? Inference { get; init; }
}

/// <summary>The profile defaults (<see cref="LlmProfileDefaults"/>) under their former name.</summary>
[Obsolete("Use LlmProfileDefaults. It is removed in 1.0.", DiagnosticId = "AITASK001")]
public sealed class LlmRoleDefaults
{
    /// <summary>Inference settings every profile starts from.</summary>
    public LlmInferenceSettings? Inference { get; init; }
}

/// <summary>
/// Names a fallback provider and the model it calls, with optional inference settings. See <c>FallbackProviders</c>.
/// </summary>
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
