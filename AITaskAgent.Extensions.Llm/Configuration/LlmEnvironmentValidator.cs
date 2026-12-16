using System.Globalization;
using System.Text.RegularExpressions;
using AITaskAgent.Configuration;
using AITaskAgent.LLM.Abstractions;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using static AITaskAgent.Configuration.LlmServiceCollectionExtensions;

namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// The default <see cref="ILlmEnvironmentValidator"/>. It reads the section the way the startup does (the JSON that
/// <c>GetEx</c> deserializes), checks the shape of each entry so that one unreadable entry does not hide the rest, and then
/// runs the startup's own rules (<see cref="LlmEnvironmentBinder"/>) with a sink that collects instead of throwing. On top
/// of them, what the startup accepts in silence: a model the provider does not list, an option its service ignores, a
/// setting of <c>RoleDefaults</c> that is not one, an empty <c>DefaultRole</c>.
/// </summary>
public sealed partial class LlmEnvironmentValidator : ILlmEnvironmentValidator
{
    private const string Inference = "Inference";
    private const string Options = "Options";
    private const string RoleDefaults = "RoleDefaults";

    private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });

    /// <summary>The typed properties of an <c>Inference</c> object with their JSON type.</summary>
    private static readonly IReadOnlyDictionary<string, JsonObjectType> TypedInference = LlmProviderSchema.Generic().Properties
        .Where(p => LlmProviderSchema.PathOf(p.Value) is { } path && LlmProviderSchema.IsInferencePath(path)
                    && !path.StartsWith(LlmProviderSchema.OptionsPrefix, StringComparison.OrdinalIgnoreCase))
        .ToDictionary(p => p.Key, p => p.Value.Type, StringComparer.OrdinalIgnoreCase);

    private readonly IReadOnlyList<ILlmService> _services;

    /// <summary>A validator over <paramref name="services"/>, the services the startup would find.</summary>
    public LlmEnvironmentValidator(IEnumerable<ILlmService> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = [.. services];
    }

    /// <inheritdoc/>
    public LlmEnvironmentValidationResult Validate(IConfiguration environment, LlmEnvironmentValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        options ??= new LlmEnvironmentValidationOptions();
        if (environment is IConfigurationSection section && !section.Exists())
        {
            return LlmEnvironmentValidationResult.Valid;
        }

        Run run = new(options.ExpandEnvironmentVariables);
        JToken token = environment.ToJsonToken(options.ExpandEnvironmentVariables);
        if (token.Type == JTokenType.Null)
        {
            return LlmEnvironmentValidationResult.Valid;
        }

        if (token is not JObject env)
        {
            run.Error(string.Empty, "The LLM environment must be an object.");
            return new LlmEnvironmentValidationResult(run.Problems);
        }

        LlmEnvironmentRaw raw = run.Read(env);
        LlmEnvironment built = new();
        LlmEnvironmentBinder.Bind(
            raw,
            _services,
            built,
            problem =>
            {
                // An empty DefaultRole was already reported as such: "role '' is not configured" would say it twice.
                if (!(run.DefaultRoleIsEmpty && problem.Path == "DefaultRole"))
                {
                    run.Problems.Add(problem);
                }
            },
            logger: null,
            run.UnreadableProviders,
            run.UnreadableRoles);

        CheckModels(raw, built, run);
        CheckIgnoredOptions(env, built, run);
        return new LlmEnvironmentValidationResult(run.Problems);
    }

    /// <summary>A role's or fallback's model that its provider does not list: an error when the service only takes listed models.</summary>
    private static void CheckModels(LlmEnvironmentRaw raw, LlmEnvironment built, Run run)
    {
        void Check(string origin, string where, string? providerName, string? model)
        {
            if (string.IsNullOrWhiteSpace(providerName) || string.IsNullOrWhiteSpace(model)
                || !built.Providers.TryGetValue(providerName, out LlmProvider? provider))
            {
                return;
            }

            List<string> listed = [.. provider.Models.Select(m => m?.Name).OfType<string>().Where(n => n.Length > 0)];
            if (listed.Count == 0 || listed.Contains(model, StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            string message = $"{origin} uses model '{model}', which provider '{provider.Name}' does not list. Listed models: {string.Join(", ", listed)}.";
            if (DescribeOf(provider.Service).AllowsCustomModel)
            {
                run.Warning($"{where}:Model", message);
            }
            else
            {
                run.Error($"{where}:Model", message);
            }
        }

        foreach ((string name, LlmRoleRaw role) in raw.Roles)
        {
            Check($"LLM role '{name}'", $"Roles:{name}", role.Provider, role.Model);
            for (int i = 0; i < (role.Fallbacks?.Count ?? 0); i++)
            {
                Check($"Fallback in role '{name}'", $"Roles:{name}:Fallbacks:{i}", role.Fallbacks![i].Provider, role.Fallbacks[i].Model);
            }
        }

        for (int i = 0; i < raw.FallbackProviders.Count; i++)
        {
            Check("Fallback in FallbackProviders", $"FallbackProviders:{i}", raw.FallbackProviders[i].Provider, raw.FallbackProviders[i].Model);
        }
    }

    /// <summary>The <c>Inference.Options</c> keys of a provider that its service declares it ignores (<c>additionalProperties: false</c>).</summary>
    private static void CheckIgnoredOptions(JObject env, LlmEnvironment built, Run run)
    {
        JObject? providers = Get(env, "Providers") as JObject;
        foreach (LlmProvider provider in built.Providers.Values)
        {
            JsonSchema schema = DescribeOf(provider.Service).Schema;
            if (schema.AllowAdditionalProperties
                || Get(Get(Get(providers, provider.Name!) as JObject, Inference) as JObject, Options) is not JObject options)
            {
                continue;
            }

            HashSet<string> declared = new(
                schema.Properties.Values.Select(LlmProviderSchema.PathOf).OfType<string>().Where(LlmProviderSchema.IsInferencePath).Select(LlmProviderSchema.KeyOf),
                StringComparer.OrdinalIgnoreCase);
            foreach (JProperty option in options.Properties().Where(p => !declared.Contains(p.Name)))
            {
                run.Warning($"Providers:{provider.Name}:{Inference}:{Options}:{option.Name}",
                    $"LLM provider '{provider.Name}': {Inference}.{Options}.{option.Name} is not an option of service type '{provider.Service.Name}' and will be ignored.");
            }
        }
    }

    private static LlmProviderDescription DescribeOf(ILlmService service) => service.Describe() ?? LlmProviderDescription.Generic;

    /// <summary>The value under <paramref name="name"/> ignoring case, as the binder matches it.</summary>
    private static JToken? Get(JObject? obj, string name) => obj?.GetValue(name, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^\$\{\w+\}$")]
    private static partial Regex VariableRegex();

    /// <summary>The state of one validation: the problems found and what could not be read.</summary>
    private sealed class Run(bool expand)
    {
        public List<LlmEnvironmentProblem> Problems { get; } = [];

        public HashSet<string> UnreadableProviders { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> UnreadableRoles { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool DefaultRoleIsEmpty { get; private set; }

        public void Error(string path, string message) => Problems.Add(LlmEnvironmentProblem.Error(path, message));

        public void Warning(string path, string message) => Problems.Add(LlmEnvironmentProblem.Warning(path, message));

        /// <summary>
        /// The raw configuration, entry by entry: an entry that cannot be read is reported and left out, so the rules
        /// still run over the rest. At startup the whole section is deserialized at once and the first such entry fails it.
        /// </summary>
        public LlmEnvironmentRaw Read(JObject env)
        {
            LlmEnvironmentRaw raw = new();

            foreach ((string name, JObject entry) in Entries(env, "Providers", "Providers"))
            {
                string where = $"Providers:{name}";
                string label = $"LLM provider '{name}'";
                bool ok = Texts(entry, where, label, "ServiceType", "BaseUrl", "ApiKey", "ApiVersion");
                if (Get(entry, "Models") is { Type: not (JTokenType.Array or JTokenType.Null) })
                {
                    Error($"{where}:Models", $"{label}: Models must be a list.");
                    ok = false;
                }

                ok &= CheckInference(entry, where, $"{label}: ", strict: false);
                if (!ok || Convert<LlmProviderRaw>(entry, where, label) is not { } provider)
                {
                    UnreadableProviders.Add(name);
                    continue;
                }

                raw.Providers[name] = provider;
            }

            if (Get(env, RoleDefaults) is { Type: not JTokenType.Null } defaults)
            {
                if (defaults is not JObject defaultsObject)
                {
                    Error(RoleDefaults, $"{RoleDefaults} must be an object.");
                }
                else
                {
                    foreach (JProperty key in defaultsObject.Properties().Where(p => !p.Name.Equals(Inference, StringComparison.OrdinalIgnoreCase)))
                    {
                        Error($"{RoleDefaults}:{key.Name}", $"{RoleDefaults}.{key.Name} is not a known setting ({Inference}).");
                    }

                    if (CheckInference(defaultsObject, RoleDefaults, $"{RoleDefaults}.", strict: true))
                    {
                        raw.RoleDefaults = Convert<LlmRoleDefaults>(defaultsObject, RoleDefaults, RoleDefaults);
                    }
                }
            }

            foreach ((string name, JObject entry) in Entries(env, "Roles", "Roles"))
            {
                string where = $"Roles:{name}";
                string label = $"LLM role '{name}'";
                bool ok = Texts(entry, where, label, "Provider", "Model", "SystemPrompt");
                ok &= CheckInference(entry, where, $"{label}: ", strict: false);
                List<FallbackProviderSettings>? fallbacks = null;
                if (Get(entry, "Fallbacks") is { Type: not JTokenType.Null } list)
                {
                    fallbacks = Fallbacks(list, $"{where}:Fallbacks", $"role '{name}'");
                    ok &= fallbacks != null;
                    entry.Remove(((JProperty)list.Parent!).Name);
                }

                if (!ok || Convert<LlmRoleRaw>(entry, where, label) is not { } role)
                {
                    UnreadableRoles.Add(name);
                    continue;
                }

                role.Fallbacks = fallbacks;
                raw.Roles[name] = role;
            }

            if (Get(env, "FallbackProviders") is { Type: not JTokenType.Null } global)
            {
                raw.FallbackProviders = Fallbacks(global, "FallbackProviders", "FallbackProviders") ?? [];
            }

            if (Get(env, "DefaultRole") is { Type: not JTokenType.Null } defaultRole)
            {
                if (defaultRole is not JValue value)
                {
                    Error("DefaultRole", "DefaultRole must be text.");
                }
                else if (string.IsNullOrWhiteSpace(value.ToString(CultureInfo.InvariantCulture)))
                {
                    DefaultRoleIsEmpty = true;
                    Error("DefaultRole", "DefaultRole is empty. Remove the key to use 'default' or name a role.");
                }
                else
                {
                    raw.DefaultRole = value.ToString(CultureInfo.InvariantCulture);
                }
            }
            else if (env.Properties().Any(p => p.Name.Equals("DefaultRole", StringComparison.OrdinalIgnoreCase)))
            {
                // A key with no value ("DefaultRole": "" in JSON reads as no value): the startup takes "default" in silence.
                DefaultRoleIsEmpty = true;
                Error("DefaultRole", "DefaultRole is empty. Remove the key to use 'default' or name a role.");
            }

            return raw;
        }

        /// <summary>The fallbacks of a list that can be read (the others are reported); null when the list itself is not one.</summary>
        private List<FallbackProviderSettings>? Fallbacks(JToken list, string where, string origin)
        {
            if (list is not JArray array)
            {
                Error(where, $"Fallbacks of {origin} must be a list.");
                return null;
            }

            List<FallbackProviderSettings> result = [];
            for (int i = 0; i < array.Count; i++)
            {
                string at = $"{where}:{i}";
                string label = $"Fallback {i} in {origin}";
                if (array[i] is not JObject fallback)
                {
                    Error(at, $"{label} must be an object.");
                    continue;
                }

                bool ok = Texts(fallback, at, label, "Provider", "Model");
                ok &= CheckInference(fallback, at, $"{label}: ", strict: false);
                if (ok && Convert<FallbackProviderSettings>(fallback, at, label) is { } settings)
                {
                    result.Add(settings);
                }
            }

            return result;
        }

        /// <summary>The object entries of the map under <paramref name="key"/>; the others are reported.</summary>
        private IEnumerable<(string Name, JObject Entry)> Entries(JObject env, string key, string label)
        {
            JToken? node = Get(env, key);
            if (node == null || node.Type == JTokenType.Null)
            {
                yield break;
            }

            if (node is not JObject map)
            {
                Error(key, $"{label} must be an object.");
                yield break;
            }

            foreach (JProperty entry in map.Properties())
            {
                if (entry.Value is JObject obj)
                {
                    yield return (entry.Name, obj);
                }
                else if (entry.Value.Type != JTokenType.Null)
                {
                    Error($"{key}:{entry.Name}", $"{(key == "Roles" ? "LLM role" : "LLM provider")} '{entry.Name}' must be an object.");
                    (key == "Roles" ? UnreadableRoles : UnreadableProviders).Add(entry.Name);
                }
            }
        }

        /// <summary>Whether the given keys, when present, are text (a number is converted; an object or a list is not).</summary>
        private bool Texts(JObject entry, string where, string label, params string[] keys)
        {
            bool ok = true;
            foreach (string key in keys)
            {
                if (Get(entry, key) is JContainer)
                {
                    Error($"{where}:{key}", $"{label}: {key} must be text.");
                    ok = false;
                }
            }

            return ok;
        }

        /// <summary>
        /// The <c>Inference</c> of an entry: an object, its typed settings of the right type and its <c>Options</c> an
        /// object. With <paramref name="strict"/> (<c>RoleDefaults</c>) a key that is not a typed setting is an error,
        /// otherwise a warning (the binder drops it). A <c>${NAME}</c> reference left literal is replaced by a value of the
        /// right type, so the rules see a value present without its type being checked.
        /// </summary>
        private bool CheckInference(JObject owner, string where, string label, bool strict)
        {
            JToken? node = Get(owner, Inference);
            if (node == null || node.Type == JTokenType.Null)
            {
                return true;
            }

            string at = $"{where}:{Inference}";
            if (node is not JObject inference)
            {
                Error(at, $"{label}{Inference} must be an object.");
                return false;
            }

            bool ok = true;
            foreach (JProperty property in inference.Properties().ToList())
            {
                string key = property.Name;
                string path = $"{at}:{key}";
                string name = $"{label}{Inference}.{key}";
                if (key.Equals(Options, StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value.Type is not (JTokenType.Object or JTokenType.Null))
                    {
                        Error(path, $"{name} must be an object.");
                        ok = false;
                    }
                }
                else if (!TypedInference.TryGetValue(key, out JsonObjectType type))
                {
                    if (strict)
                    {
                        Error(path, $"{name} is not a typed inference setting ({string.Join(", ", TypedInference.Keys)}); a provider-specific option goes under {label}{Inference}.{Options}.");
                    }
                    else
                    {
                        Warning(path, $"{name} is not a typed inference setting ({string.Join(", ", TypedInference.Keys)}) and will be ignored; a provider-specific option goes under {Inference}.{Options}.");
                    }
                }
                else if (property.Value.Type == JTokenType.Null)
                {
                    continue;
                }
                else if (!expand && IsVariable(property.Value))
                {
                    property.Value = Placeholder(type);
                }
                else if (!Matches(property.Value, type))
                {
                    Error(path, $"{name} must be {DescribeType(type)}.");
                    ok = false;
                }
            }

            return ok;
        }

        private T? Convert<T>(JObject entry, string where, string label) where T : class
        {
            try
            {
                return entry.ToObject<T>(Serializer);
            }
            catch (JsonException ex)
            {
                Error(where, $"{label} cannot be read: {ex.Message}");
                return null;
            }
            catch (ArgumentException ex)
            {
                Error(where, $"{label} cannot be read: {ex.Message}");
                return null;
            }
        }
    }

    private static bool IsVariable(JToken token)
        => token is JValue { Type: JTokenType.String } value && VariableRegex().IsMatch(value.ToString(CultureInfo.InvariantCulture).Trim());

    private static JToken Placeholder(JsonObjectType type)
        => type.HasFlag(JsonObjectType.Integer) || type.HasFlag(JsonObjectType.Number) ? new JValue(0)
            : type.HasFlag(JsonObjectType.Boolean) ? new JValue(false)
            : type.HasFlag(JsonObjectType.Array) ? new JArray()
            : new JValue(string.Empty);

    /// <summary>Whether the binder can convert <paramref name="token"/> to <paramref name="type"/> (a configuration value may be text).</summary>
    private static bool Matches(JToken token, JsonObjectType type)
    {
        string? text = token is JValue { Type: JTokenType.String } s ? s.ToString(CultureInfo.InvariantCulture).Trim() : null;
        if (type.HasFlag(JsonObjectType.Integer))
        {
            return token.Type == JTokenType.Integer
                || (token.Type == JTokenType.Float && decimal.TryParse(token.ToString(Formatting.None), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal d) && d == decimal.Truncate(d))
                || (text != null && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _));
        }

        if (type.HasFlag(JsonObjectType.Number))
        {
            return token.Type is JTokenType.Integer or JTokenType.Float
                || (text != null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _));
        }

        if (type.HasFlag(JsonObjectType.Boolean))
        {
            return token.Type == JTokenType.Boolean || (text != null && bool.TryParse(text, out _));
        }

        if (type.HasFlag(JsonObjectType.Array))
        {
            return token is JArray items && items.All(i => i is JValue && i.Type != JTokenType.Null);
        }

        return token is JValue;
    }

    private static string DescribeType(JsonObjectType type)
        => type.HasFlag(JsonObjectType.Integer) ? "a whole number"
            : type.HasFlag(JsonObjectType.Number) ? "a number"
            : type.HasFlag(JsonObjectType.Boolean) ? "true or false"
            : type.HasFlag(JsonObjectType.Array) ? "a list of texts"
            : "text";
}
