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
/// setting of <c>ProfileDefaults</c> that is not one, an empty <c>DefaultProfile</c>. It reads the former keys
/// (<c>Roles</c>, <c>DefaultRole</c>, <c>RoleDefaults</c>) as the startup does, with the same warnings, and the paths of the
/// problems name the key the configuration uses.
/// </summary>
public sealed partial class LlmEnvironmentValidator : ILlmEnvironmentValidator
{
    private const string Inference = "Inference";
    private const string Options = "Options";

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
                // An empty default was already reported as such: "profile '' is not configured" would say it twice.
                if (!(run.DefaultIsEmpty && problem.Path is LlmEnvironmentMigrator.DefaultProfileKey or LlmEnvironmentMigrator.DefaultRoleKey))
                {
                    run.Problems.Add(problem);
                }
            },
            logger: null,
            run.UnreadableProviders,
            run.UnreadableProfiles);

        CheckModels(raw, built, run);
        CheckIgnoredOptions(env, built, run);
        return new LlmEnvironmentValidationResult(run.Problems);
    }

    /// <summary>A profile's or fallback's model that its provider does not list: an error when the service only takes listed models.</summary>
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

        string section = raw.Profiles != null || raw.Roles == null ? LlmEnvironmentMigrator.ProfilesKey : LlmEnvironmentMigrator.RolesKey;
        foreach ((string name, LlmProfileRaw profile) in raw.Profiles ?? raw.Roles ?? [])
        {
            Check($"LLM profile '{name}'", $"{section}:{name}", profile.Provider, profile.Model);
            for (int i = 0; i < (profile.Fallbacks?.Count ?? 0); i++)
            {
                Check($"Fallback in profile '{name}'", $"{section}:{name}:Fallbacks:{i}", profile.Fallbacks![i].Provider, profile.Fallbacks[i].Model);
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

        public HashSet<string> UnreadableProfiles { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool DefaultIsEmpty { get; private set; }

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

            // ProfileDefaults, or its former name; when both are present the startup uses the current one (and warns).
            string defaultsKey = Has(env, LlmEnvironmentMigrator.ProfileDefaultsKey) || !Has(env, LlmEnvironmentMigrator.RoleDefaultsKey)
                ? LlmEnvironmentMigrator.ProfileDefaultsKey
                : LlmEnvironmentMigrator.RoleDefaultsKey;
            if (Get(env, defaultsKey) is { Type: not JTokenType.Null } defaults)
            {
                if (defaults is not JObject defaultsObject)
                {
                    Error(defaultsKey, $"{defaultsKey} must be an object.");
                }
                else
                {
                    foreach (JProperty key in defaultsObject.Properties().Where(p => !p.Name.Equals(Inference, StringComparison.OrdinalIgnoreCase)))
                    {
                        Error($"{defaultsKey}:{key.Name}", $"{defaultsKey}.{key.Name} is not a known setting ({Inference}).");
                    }

                    if (CheckInference(defaultsObject, defaultsKey, $"{defaultsKey}.", strict: true)
                        && Convert<LlmProfileDefaults>(defaultsObject, defaultsKey, defaultsKey) is { } read)
                    {
                        SetDefaults(raw, defaultsKey, read);
                    }
                }
            }

            if (defaultsKey == LlmEnvironmentMigrator.ProfileDefaultsKey && Has(env, LlmEnvironmentMigrator.RoleDefaultsKey))
            {
                raw.RoleDefaults = new LlmProfileDefaults(); // present but ignored: the binder warns
            }

            // Profiles, or its former name Roles; when both are present only Profiles is read (Roles is ignored, with a warning).
            bool legacy = !Has(env, LlmEnvironmentMigrator.ProfilesKey) && Has(env, LlmEnvironmentMigrator.RolesKey);
            string section = legacy ? LlmEnvironmentMigrator.RolesKey : LlmEnvironmentMigrator.ProfilesKey;
            Dictionary<string, LlmProfileRaw>? profiles = Has(env, section) ? new(StringComparer.OrdinalIgnoreCase) : null;
            foreach ((string name, JObject entry) in Entries(env, section, section))
            {
                string where = $"{section}:{name}";
                string label = $"LLM profile '{name}'";
                bool ok = Texts(entry, where, label, "Provider", "Model", "SystemPrompt");
                ok &= CheckInference(entry, where, $"{label}: ", strict: false);
                List<FallbackProviderSettings>? fallbacks = null;
                if (Get(entry, "Fallbacks") is { Type: not JTokenType.Null } list)
                {
                    fallbacks = Fallbacks(list, $"{where}:Fallbacks", $"profile '{name}'");
                    ok &= fallbacks != null;
                    entry.Remove(((JProperty)list.Parent!).Name);
                }

                if (!ok || Convert<LlmProfileRaw>(entry, where, label) is not { } profile)
                {
                    UnreadableProfiles.Add(name);
                    continue;
                }

                profile.Fallbacks = fallbacks;
                profiles![name] = profile;
            }

            if (legacy)
            {
                raw.Roles = profiles;
            }
            else
            {
                raw.Profiles = profiles;
                if (Has(env, LlmEnvironmentMigrator.RolesKey))
                {
                    raw.Roles = []; // present but ignored: the binder warns
                }
            }

            if (Get(env, "FallbackProviders") is { Type: not JTokenType.Null } global)
            {
                raw.FallbackProviders = Fallbacks(global, "FallbackProviders", "FallbackProviders") ?? [];
            }

            ReadDefault(env, raw);
            return raw;
        }

        /// <summary>
        /// <c>DefaultProfile</c>, or its former name <c>DefaultRole</c>: an empty value is an error (the startup takes
        /// <c>"default"</c> in silence). When both are present the current one is read and the former is ignored (with a warning).
        /// </summary>
        private void ReadDefault(JObject env, LlmEnvironmentRaw raw)
        {
            string key = Has(env, LlmEnvironmentMigrator.DefaultProfileKey) || !Has(env, LlmEnvironmentMigrator.DefaultRoleKey)
                ? LlmEnvironmentMigrator.DefaultProfileKey
                : LlmEnvironmentMigrator.DefaultRoleKey;
            if (key == LlmEnvironmentMigrator.DefaultProfileKey && Get(env, LlmEnvironmentMigrator.DefaultRoleKey) is JValue { Type: not JTokenType.Null } ignored)
            {
                raw.DefaultRole = ignored.ToString(CultureInfo.InvariantCulture); // present but ignored: the binder warns
            }

            string empty = $"{key} is empty. Remove the key to use 'default' or name a profile.";
            if (Get(env, key) is { Type: not JTokenType.Null } named)
            {
                if (named is not JValue value)
                {
                    Error(key, $"{key} must be text.");
                }
                else if (string.IsNullOrWhiteSpace(value.ToString(CultureInfo.InvariantCulture)))
                {
                    DefaultIsEmpty = true;
                    Error(key, empty);
                }
                else if (key == LlmEnvironmentMigrator.DefaultProfileKey)
                {
                    raw.DefaultProfile = value.ToString(CultureInfo.InvariantCulture);
                }
                else
                {
                    raw.DefaultRole = value.ToString(CultureInfo.InvariantCulture);
                }
            }
            else if (Has(env, key))
            {
                // A key with no value ("DefaultProfile": "" in JSON reads as no value): the startup takes "default" in silence.
                DefaultIsEmpty = true;
                Error(key, empty);
            }
        }

        private static void SetDefaults(LlmEnvironmentRaw raw, string key, LlmProfileDefaults defaults)
        {
            if (key == LlmEnvironmentMigrator.ProfileDefaultsKey)
            {
                raw.ProfileDefaults = defaults;
            }
            else
            {
                raw.RoleDefaults = defaults;
            }
        }

        /// <summary>Whether <paramref name="env"/> has the key <paramref name="key"/> (ignoring case), whatever its value.</summary>
        private static bool Has(JObject env, string key) =>
            env.Properties().Any(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase));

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
                    bool isProvider = key == "Providers";
                    Error($"{key}:{entry.Name}", $"{(isProvider ? "LLM provider" : "LLM profile")} '{entry.Name}' must be an object.");
                    (isProvider ? UnreadableProviders : UnreadableProfiles).Add(entry.Name);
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
        /// object. With <paramref name="strict"/> (<c>ProfileDefaults</c>) a key that is not a typed setting is an error,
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
