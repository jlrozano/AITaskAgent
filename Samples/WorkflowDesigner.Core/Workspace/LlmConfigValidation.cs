using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using NJsonSchema;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Engine;

namespace WorkflowDesigner.Core.Workspace;

/// <summary>
/// The checks of the LLM part of a configuration that depend on what the LLM services say about themselves
/// (<see cref="ILlmService.Describe"/>): what a provider must declare, and the shape of <c>ProfileDefaults</c>. Nothing here
/// knows a service type by name.
/// </summary>
internal static class LlmConfigValidation
{
    /// <summary>The section with the defaults of every profile: <c>{ "Inference": { &lt;typed properties&gt;, "Options": { ... } } }</c>.</summary>
    public const string ProfileDefaults = LlmEnvironmentMigrator.ProfileDefaultsKey;

    private const string Inference = "Inference";
    private const string Options = "Options";

    /// <summary>The typed properties of an <c>Inference</c> object with their JSON type, as the framework declares them.</summary>
    private static readonly IReadOnlyDictionary<string, JsonObjectType> TypedInference = LlmProviderSchema.Generic().Properties
        .Where(p => LlmProviderSchema.PathOf(p.Value) is { } path
                    && LlmProviderSchema.IsInferencePath(path)
                    && !path.StartsWith(LlmProviderSchema.OptionsPrefix, StringComparison.OrdinalIgnoreCase))
        .ToDictionary(p => p.Key, p => p.Value.Type, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What provider <paramref name="name"/> lacks of the properties the schema of its service requires, the same the
    /// framework refuses when it binds the configuration (<c>LlmProviderSchemaBinder</c>): a provider-level property
    /// (<c>BaseUrl</c>, <c>ApiKey</c>, <c>ApiVersion</c>) that is required and has no default must be there; a required
    /// <c>Inference</c> property must be in the provider's <c>Inference</c> or, when a profile may set it, in every profile and
    /// fallback that uses the provider (their own <c>Inference</c> or <c>ProfileDefaults</c>). <paramref name="environment"/>
    /// has the current keys (<see cref="ConfigStore.Validate"/> migrates a copy first). A service type the Core does
    /// not know is held to the generic schema: BaseUrl required.
    /// </summary>
    public static IEnumerable<string> MissingOfProvider(string name, JsonObject provider, JsonObject environment)
    {
        ILlmService? service = LlmServiceDescriptions.Find(LlmServiceDescriptions.ServiceTypeOf(name, provider));
        JsonSchema schema = (service?.Describe() ?? LlmProviderDescription.Generic).Schema;
        string because = service == null ? string.Empty : $" (required by service type '{service.Name}')";
        JsonObject? inference = EnvironmentJson.GetObject(provider, Inference);

        foreach ((string property, JsonSchemaProperty definition) in schema.Properties)
        {
            if (!schema.RequiredProperties.Contains(property) || LlmProviderSchema.PathOf(definition) is not { } path)
            {
                continue;
            }

            if (!LlmProviderSchema.IsInferencePath(path))
            {
                // A default means the framework fills the property in: it is not the user's to give.
                if (string.IsNullOrWhiteSpace(EnvironmentJson.GetString(provider, path)) && !HasTextDefault(definition))
                {
                    yield return $"Provider '{name}' has no {path}{because}.";
                }

                continue;
            }

            string key = LlmProviderSchema.KeyOf(path);
            if (HasInference(inference, key))
            {
                continue;
            }

            if (!LlmProviderSchema.ScopesOf(definition).Contains(LlmProviderSchema.ProfileScope, StringComparer.OrdinalIgnoreCase))
            {
                yield return $"Provider '{name}' has no {path}{because}.";
                continue;
            }

            JsonObject? defaults = EnvironmentJson.GetObject(EnvironmentJson.GetObject(environment, ProfileDefaults), Inference);
            foreach ((string origin, JsonObject? own) in UsersOf(name, environment))
            {
                if (!HasInference(own, key) && !HasInference(defaults, key))
                {
                    yield return $"Provider '{name}' has no {path}{because}, and neither has {origin}, which uses it.";
                }
            }
        }
    }

    /// <summary>
    /// Problems of <c>ProfileDefaults</c>: not an object, a key other than <c>Inference</c>, an <c>Inference</c> that is not an
    /// object, a typed property of the wrong JSON type, an <c>Options</c> that is not an object, or a key of
    /// <c>Inference</c> that is neither a typed property nor <c>Options</c> (the framework would ignore it without a word).
    /// A key the service of some provider does not declare is not a problem: the framework leaves it out for that
    /// provider's profiles. A text with a <c>${VARIABLE}</c> is accepted wherever a value goes: it is expanded when the engine binds it.
    /// </summary>
    public static IEnumerable<string> ValidateProfileDefaults(JsonObject environment)
    {
        JsonNode? node = EnvironmentJson.Get(environment, ProfileDefaults);
        if (node == null)
        {
            yield break;
        }

        if (node is not JsonObject defaults)
        {
            yield return $"{ProfileDefaults} must be an object.";
            yield break;
        }

        foreach (string key in defaults.Select(kv => kv.Key).Where(k => !k.Equals(Inference, StringComparison.OrdinalIgnoreCase)))
        {
            yield return $"{ProfileDefaults}.{key} is not a known setting ({Inference}).";
        }

        JsonNode? inferenceNode = EnvironmentJson.Get(defaults, Inference);
        if (inferenceNode == null)
        {
            yield break;
        }

        if (inferenceNode is not JsonObject inference)
        {
            yield return $"{ProfileDefaults}.{Inference} must be an object.";
            yield break;
        }

        foreach ((string key, JsonNode? value) in inference)
        {
            string label = $"{ProfileDefaults}.{Inference}.{key}";
            if (key.Equals(Options, StringComparison.OrdinalIgnoreCase))
            {
                if (value is not (null or JsonObject))
                {
                    yield return $"{label} must be an object.";
                }
            }
            else if (!TypedInference.TryGetValue(key, out JsonObjectType type))
            {
                yield return $"{label} is not a typed inference setting ({string.Join(", ", TypedInference.Keys)}); "
                             + $"a provider-specific option goes under {ProfileDefaults}.{Inference}.{Options}.";
            }
            else if (value != null && !IsVariableText(value) && !Matches(value, type))
            {
                yield return $"{label} must be {Describe(type)}.";
            }
        }
    }

    /// <summary>The profiles and fallbacks that use provider <paramref name="name"/>, each with its own <c>Inference</c>.</summary>
    private static IEnumerable<(string Origin, JsonObject? Inference)> UsersOf(string name, JsonObject environment)
    {
        bool Uses(JsonObject? entry) => string.Equals(EnvironmentJson.GetString(entry, "Provider"), name, StringComparison.OrdinalIgnoreCase);

        IEnumerable<(string, JsonObject?)> Fallbacks(string origin, JsonNode? list)
            => (list as JsonArray ?? []).OfType<JsonObject>().Where(Uses).Select(f => (origin, EnvironmentJson.GetObject(f, Inference)));

        foreach ((string profileName, JsonNode? node) in EnvironmentJson.GetObject(environment, LlmEnvironmentMigrator.ProfilesKey) ?? [])
        {
            if (node is not JsonObject profile)
            {
                continue;
            }

            if (Uses(profile))
            {
                yield return ($"profile '{profileName}'", EnvironmentJson.GetObject(profile, Inference));
            }

            foreach ((string, JsonObject?) fallback in Fallbacks($"a fallback in profile '{profileName}'", EnvironmentJson.Get(profile, "Fallbacks")))
            {
                yield return fallback;
            }
        }

        foreach ((string, JsonObject?) fallback in Fallbacks("a fallback in FallbackProviders", EnvironmentJson.Get(environment, "FallbackProviders")))
        {
            yield return fallback;
        }
    }

    /// <summary>
    /// Whether an <c>Inference</c> object gives <paramref name="key"/> a value, where the framework reads it: among the
    /// typed properties (only a typed name is read there) or in <c>Options</c>.
    /// </summary>
    private static bool HasInference(JsonObject? inference, string key)
        => (TypedInference.ContainsKey(key) && HasValue(EnvironmentJson.Get(inference, key)))
           || HasValue(EnvironmentJson.Get(EnvironmentJson.GetObject(inference, Options), key));

    private static bool HasValue(JsonNode? node)
        => node != null && !(node is JsonValue value && value.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetValue<string>()));

    private static bool HasTextDefault(JsonSchemaProperty property)
        => !string.IsNullOrWhiteSpace(property.Default?.ToString());

    private static bool IsVariableText(JsonNode node)
        => node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>().Contains("${", StringComparison.Ordinal);

    private static bool Matches(JsonNode node, JsonObjectType type)
    {
        JsonValueKind kind = node.GetValueKind();
        if (type.HasFlag(JsonObjectType.Integer))
        {
            return kind == JsonValueKind.Number && JsonSerializer.SerializeToElement(node).TryGetInt64(out _);
        }

        if (type.HasFlag(JsonObjectType.Number))
        {
            return kind == JsonValueKind.Number;
        }

        if (type.HasFlag(JsonObjectType.Boolean))
        {
            return kind is JsonValueKind.True or JsonValueKind.False;
        }

        if (type.HasFlag(JsonObjectType.Array))
        {
            return node is JsonArray items && items.All(i => i is JsonValue item && item.GetValueKind() == JsonValueKind.String);
        }

        return !type.HasFlag(JsonObjectType.String) || kind == JsonValueKind.String;
    }

    private static string Describe(JsonObjectType type)
        => type.HasFlag(JsonObjectType.Integer) ? "a whole number"
            : type.HasFlag(JsonObjectType.Number) ? "a number"
            : type.HasFlag(JsonObjectType.Boolean) ? "true or false"
            : type.HasFlag(JsonObjectType.Array) ? "a list of texts"
            : "text";
}
