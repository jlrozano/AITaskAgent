using AITaskAgent.LLM.Abstractions;
using Newtonsoft.Json.Linq;
using NJsonSchema;

namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// Holds a provider entry of the configuration to the schema of its service (<see cref="ILlmService.Describe"/>):
/// the required properties must be there and the provider-level defaults are filled in.
/// </summary>
internal static class LlmProviderSchemaBinder
{
    /// <summary>The provider-level values after the schema's defaults were applied, and what the schema says about <c>Inference</c>.</summary>
    /// <param name="BaseUrl">Effective <c>BaseUrl</c>.</param>
    /// <param name="ApiKey">Effective <c>ApiKey</c>.</param>
    /// <param name="ApiVersion">Effective <c>ApiVersion</c>.</param>
    /// <param name="PendingInference">Paths of the required <c>Inference</c> properties the provider left to its profiles.</param>
    /// <param name="InferenceKeys">Keys of the <c>Inference</c> properties the service declares (typed and free), ignoring case.</param>
    internal sealed record Resolved(
        string? BaseUrl,
        string? ApiKey,
        string? ApiVersion,
        IReadOnlyList<string> PendingInference,
        IReadOnlySet<string> InferenceKeys);

    /// <summary>
    /// Validates the provider-level properties of <paramref name="providerName"/> against the schema of
    /// <paramref name="service"/> and applies their defaults.
    /// </summary>
    /// <returns>
    /// The effective <c>BaseUrl</c>, <c>ApiKey</c> and <c>ApiVersion</c>, and the paths of the required
    /// <c>Inference</c> properties that a profile may set and the provider does not (<see cref="RequireInference(string, string?, IReadOnlyList{string}?, LlmInferenceSettings?)"/>
    /// checks them against each profile and fallback that uses the provider).
    /// </returns>
    /// <exception cref="InvalidOperationException">A required property is missing; the message names provider and property.</exception>
    public static Resolved Resolve(
        string providerName,
        ILlmService service,
        string? baseUrl,
        string? apiKey,
        string? apiVersion,
        LlmInferenceSettings? inference)
        => Resolve(providerName, service, baseUrl, apiKey, apiVersion, inference, LlmEnvironmentBinder.ThrowOnError);

    /// <summary>
    /// <see cref="Resolve(string, ILlmService, string?, string?, string?, LlmInferenceSettings?)"/> that hands every
    /// problem to <paramref name="report"/> instead of throwing on the first one (the startup's sink throws, the
    /// validator's collects): after a problem it goes on with the next property.
    /// </summary>
    public static Resolved Resolve(
        string providerName,
        ILlmService service,
        string? baseUrl,
        string? apiKey,
        string? apiVersion,
        LlmInferenceSettings? inference,
        Action<LlmEnvironmentProblem> report)
    {
        string where = $"Providers:{providerName}";
        // A service (or a test double) that answers nothing is held to the generic rules, as before services described themselves.
        JsonSchema schema = service.Describe()?.Schema ?? LlmProviderSchema.Generic();
        List<string> pending = [];
        HashSet<string> inferenceKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string name, JsonSchemaProperty property) in schema.Properties)
        {
            bool required = schema.RequiredProperties.Contains(name);
            string? path = LlmProviderSchema.PathOf(property);
            if (path == null)
            {
                continue;
            }

            if (LlmProviderSchema.IsInferencePath(path))
            {
                inferenceKeys.Add(LlmProviderSchema.KeyOf(path));

                // Defaults of Inference properties are the service's to apply, per request, after the profile's values are
                // merged over the provider's: written here, an array default would be united with a profile's array.
                if (required && !HasInference(inference, path))
                {
                    if (LlmProviderSchema.ScopesOf(property).Contains(LlmProviderSchema.ProfileScope, StringComparer.OrdinalIgnoreCase))
                    {
                        pending.Add(path);
                    }
                    else
                    {
                        report(Missing(providerName, path));
                    }
                }

                continue;
            }

            if (path is not (LlmProviderSchema.BaseUrlPath or LlmProviderSchema.ApiKeyPath or LlmProviderSchema.ApiVersionPath))
            {
                report(LlmEnvironmentProblem.Error(where,
                    $"LLM service '{service.Name}' (provider '{providerName}') declares property '{name}' at '{path}', which is not a " +
                    $"location of the provider configuration ({LlmProviderSchema.BaseUrlPath}, {LlmProviderSchema.ApiKeyPath}, " +
                    $"{LlmProviderSchema.ApiVersionPath}, {LlmProviderSchema.InferencePrefix}*)."));
                continue;
            }

            string? current = path switch
            {
                LlmProviderSchema.BaseUrlPath => baseUrl,
                LlmProviderSchema.ApiKeyPath => apiKey,
                _ => apiVersion
            };

            if (!string.IsNullOrWhiteSpace(current))
            {
                continue;
            }

            string? fallback = property.Default switch
            {
                string text when !string.IsNullOrWhiteSpace(text) => text,
                JValue { Type: JTokenType.String } value when !string.IsNullOrWhiteSpace(value.Value<string>()) => value.Value<string>(),
                _ => null
            };

            if (fallback == null)
            {
                if (required)
                {
                    report(Missing(providerName, path));
                }

                continue;
            }

            switch (path)
            {
                case LlmProviderSchema.BaseUrlPath:
                    baseUrl = fallback;
                    break;
                case LlmProviderSchema.ApiKeyPath:
                    apiKey = fallback;
                    break;
                default:
                    apiVersion = fallback;
                    break;
            }
        }

        return new Resolved(baseUrl, apiKey, apiVersion, pending, inferenceKeys);
    }

    /// <summary>
    /// The <c>Inference</c> of a profile (or a fallback) with the environment's profile defaults under it: the keys of
    /// <paramref name="defaults"/> that the provider's service declares (<paramref name="honoured"/>), then
    /// <paramref name="own"/> over them, key by key, with arrays united - the same merge <c>BaseLlmStep</c> applies to the
    /// provider's and the profile's options. A default the service does not declare is left out instead of being sent to a
    /// provider that would not know it.
    /// </summary>
    /// <returns><paramref name="own"/> itself, untouched, when no default applies.</returns>
    public static LlmInferenceSettings? WithProfileDefaults(LlmInferenceSettings? defaults, LlmInferenceSettings? own, IReadOnlySet<string> honoured)
    {
        if (defaults == null)
        {
            return own;
        }

        JObject merged = [];
        foreach (JProperty property in defaults.Options.Properties())
        {
            if (honoured.Contains(property.Name))
            {
                merged[property.Name] = property.Value.DeepClone();
            }
        }

        if (merged.Count == 0)
        {
            return own;
        }

        if (own != null)
        {
            // Every reader of the options ignores case, so a profile's "temperature" must replace a default's "Temperature"
            // instead of living next to it: the default takes the profile's spelling before the merge.
            foreach (JProperty property in own.Options.Properties())
            {
                if (merged.Property(property.Name, StringComparison.OrdinalIgnoreCase) is { } same && same.Name != property.Name)
                {
                    same.Replace(new JProperty(property.Name, same.Value));
                }
            }

            merged.Merge(own.Options, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Union });
        }

        return new LlmInferenceSettings { Options = merged };
    }

    /// <summary>
    /// Checks that the <c>Inference</c> of a profile or a fallback supplies the required properties its provider left out.
    /// </summary>
    /// <param name="origin">Who uses the provider, for the message: <c>profile 'x'</c>, <c>a fallback in FallbackProviders</c>.</param>
    /// <param name="providerName">Name of the provider.</param>
    /// <param name="pending">The paths the provider left to its profiles (<see cref="Resolved.PendingInference"/>).</param>
    /// <param name="inference">The profile's or the fallback's <c>Inference</c>, with the profile defaults already merged in (<see cref="WithProfileDefaults"/>).</param>
    public static void RequireInference(string origin, string? providerName, IReadOnlyList<string>? pending, LlmInferenceSettings? inference)
        => RequireInference(origin, string.Empty, providerName, pending, inference, LlmEnvironmentBinder.ThrowOnError);

    /// <summary>
    /// <see cref="RequireInference(string, string?, IReadOnlyList{string}?, LlmInferenceSettings?)"/> that hands each
    /// missing property to <paramref name="report"/>, located under <paramref name="originPath"/>.
    /// </summary>
    public static void RequireInference(
        string origin,
        string originPath,
        string? providerName,
        IReadOnlyList<string>? pending,
        LlmInferenceSettings? inference,
        Action<LlmEnvironmentProblem> report)
    {
        foreach (string path in pending ?? [])
        {
            if (!HasInference(inference, path))
            {
                report(LlmEnvironmentProblem.Error(
                    LlmEnvironmentProblem.Join(originPath, path.Replace('.', ':')),
                    $"LLM provider '{providerName}' has no {path} configured, and neither has {origin}, which uses it."));
            }
        }
    }

    private static LlmEnvironmentProblem Missing(string providerName, string path)
        => LlmEnvironmentProblem.Error($"Providers:{providerName}:{path.Replace('.', ':')}", $"LLM provider '{providerName}' has no {path} configured.");

    private static bool HasInference(LlmInferenceSettings? inference, string path)
        => inference?.Options.GetValue(LlmProviderSchema.KeyOf(path), StringComparison.OrdinalIgnoreCase) is { Type: not JTokenType.Null } token
            && !(token.Type == JTokenType.String && string.IsNullOrWhiteSpace(token.Value<string>()));
}
