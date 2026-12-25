using Newtonsoft.Json.Linq;
using NJsonSchema;
using System.Collections;

namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// What an <c>ILlmService</c> says about itself (<c>ILlmService.Describe</c>): the properties a provider entry of
/// <c>AITaskAgent:LlmProviders:Providers</c> needs when it uses that service, and whether its models can be listed.
/// </summary>
/// <param name="Schema">
/// JSON Schema of the provider's properties, built with <see cref="LlmProviderSchema"/>: one flat property per setting,
/// each with its location in the common configuration (<see cref="LlmProviderSchema.PathKeyword"/>) and the levels
/// where it may be set (<see cref="LlmProviderSchema.ScopeKeyword"/>); <c>required</c> lists the mandatory ones.
/// </param>
/// <param name="CanListModels">Whether <c>ILlmService.ListModelsAsync</c> is implemented.</param>
/// <param name="AllowsCustomModel">
/// Whether a model that is not in the list of <c>ILlmService.ListModelsAsync</c> may be used (a provider's
/// <c>Models</c>, a profile's <c>Model</c>, a step's model): true when the service passes whatever name it is given to
/// the provider, which is then the one that accepts or rejects it, so a host offers the list with free entry; false
/// when the service only works with the models it lists, so a host offers a closed list. It says nothing when
/// <paramref name="CanListModels"/> is false: there is no list, and the model is typed.
/// </param>
public sealed record LlmProviderDescription(JsonSchema Schema, bool CanListModels = false, bool AllowsCustomModel = true)
{
    /// <summary>
    /// The description of a service that declares nothing: <see cref="LlmProviderSchema.Generic"/> (BaseUrl required,
    /// ApiKey an optional secret, the typed inference properties) and no model listing. A new instance on every read:
    /// the schema is mutable.
    /// </summary>
    public static LlmProviderDescription Generic => new(LlmProviderSchema.Generic());
}

/// <summary>
/// Builds and reads the JSON Schema of a provider's properties (<see cref="LlmProviderDescription.Schema"/>).
/// </summary>
/// <remarks>
/// <para>The schema is a flat object. The name of each property is the configuration key itself (the last segment of
/// its path): <c>BaseUrl</c>, <c>MaxTokens</c>, <c>Tools</c>, <c>reasoning_effort</c>. Three extension keywords:</para>
/// <list type="bullet">
/// <item><see cref="PathKeyword"/> (<c>x-path</c>, a string): where the value lives, dot-separated and relative to the
/// provider entry: <c>BaseUrl</c>, <c>ApiKey</c>, <c>ApiVersion</c>, <c>Inference.&lt;Property&gt;</c> for a typed
/// property of <see cref="LlmInferenceSettings"/> and <c>Inference.Options.&lt;Key&gt;</c> for a key of its free bag.
/// At profile level the <c>Inference...</c> paths are relative to the profile entry. The typed properties live in the same
/// bag as the free keys, so both forms name the same slot and a key is unique whatever its form.</item>
/// <item><see cref="ScopeKeyword"/> (<c>x-scope</c>, an array of strings): the levels where the property may be set,
/// among <see cref="ProviderScope"/>, <see cref="ProfileScope"/> and <see cref="StepScope"/> (a schema written before 0.1
/// may say <c>"role"</c>, read as <see cref="ProfileScope"/>). A profile's <c>Inference</c> overrides the provider's key by
/// key (arrays are united, see <c>BaseLlmStep.MergeOptions</c>); <see cref="ProfileScope"/> also covers the defaults of
/// every profile (<see cref="LlmProfileDefaults"/>), which sit between the two and reach a profile only for the keys the
/// schema of its provider's service declares;
/// <see cref="StepScope"/> means the value is read from the request of each call, so a step can change it through its
/// <c>configureRequest</c> hook (the framework has no declarative per-step inference).</item>
/// <item><see cref="ReasoningKeyword"/> (<c>x-reasoning</c>, <c>true</c> or an array of strings): the one option that controls
/// how much the model reasons with this service (<c>reasoning_effort</c>, <c>Effort</c>, <c>EnableThinking</c>...), so a host can
/// offer it apart from the rest (a profile editor, a per-turn selector in a chat). The array lists the suggested levels from least
/// to most reasoning; when the set is closed the property also has <c>enum</c>. Set it with <see cref="MarkReasoning"/>.</item>
/// <item><see cref="SecretKeyword"/> (<c>x-secret</c>, <c>true</c>): the value is a secret; such a property also has
/// format <c>password</c>, the convention of <c>TypeSchemaBuilder</c>.</item>
/// </list>
/// <para><c>required</c> lists the mandatory properties and <c>default</c> is the value used when the property is
/// absent. The framework writes the default of a provider-level property (<c>BaseUrl</c>, <c>ApiKey</c>,
/// <c>ApiVersion</c>) into the bound <see cref="LlmProvider"/>; the default of an <c>Inference</c> property is
/// informative: the service applies it itself to each request, after the provider's and the profile's values are merged.
/// <c>additionalProperties: false</c> on the root means the service ignores every <c>Inference.Options</c> key the
/// schema does not list; otherwise other keys are accepted (the OpenAI-compatible services forward them to the API).</para>
/// </remarks>
public static class LlmProviderSchema
{
    /// <summary>Keyword with the location of a property in the common configuration.</summary>
    public const string PathKeyword = "x-path";

    /// <summary>Keyword with the levels where a property may be set.</summary>
    public const string ScopeKeyword = "x-scope";

    /// <summary>Keyword that marks the option that controls the reasoning of the service (see <see cref="MarkReasoning"/>).</summary>
    public const string ReasoningKeyword = "x-reasoning";

    /// <summary>Keyword that marks a secret property.</summary>
    public const string SecretKeyword = "x-secret";

    /// <summary>Scope: the provider entry.</summary>
    public const string ProviderScope = "provider";

    /// <summary>Scope: a profile's <c>Inference</c> (and the defaults of every profile).</summary>
    public const string ProfileScope = "profile";

    /// <summary>
    /// The former name of <see cref="ProfileScope"/>, as a schema written before 0.1 may still say it: <see cref="ScopesOf"/>
    /// reads it as <see cref="ProfileScope"/>. Do not write it.
    /// </summary>
    [Obsolete("Use ProfileScope. ScopesOf reads \"role\" as \"profile\" until 1.0.", DiagnosticId = "AITASK001")]
    public const string RoleScope = "role";

    /// <summary>Scope: one step, through its <c>configureRequest</c> hook.</summary>
    public const string StepScope = "step";

    /// <summary>Only the provider entry.</summary>
    public static IReadOnlyList<string> ProviderOnly { get; } = [ProviderScope];

    /// <summary>The provider entry and a profile's <c>Inference</c>.</summary>
    public static IReadOnlyList<string> ProviderAndProfile { get; } = [ProviderScope, ProfileScope];

    /// <summary>The provider entry and a profile's <c>Inference</c> (<see cref="ProviderAndProfile"/>), under its former name.</summary>
    [Obsolete("Use ProviderAndProfile. It is removed in 1.0.", DiagnosticId = "AITASK001")]
    public static IReadOnlyList<string> ProviderAndRole => ProviderAndProfile;

    /// <summary>The provider entry, a profile's <c>Inference</c> and a step.</summary>
    public static IReadOnlyList<string> AllScopes { get; } = [ProviderScope, ProfileScope, StepScope];

    /// <summary>Path of the provider's <c>BaseUrl</c>.</summary>
    public const string BaseUrlPath = "BaseUrl";

    /// <summary>Path of the provider's <c>ApiKey</c>.</summary>
    public const string ApiKeyPath = "ApiKey";

    /// <summary>Path of the provider's <c>ApiVersion</c>.</summary>
    public const string ApiVersionPath = "ApiVersion";

    /// <summary>Prefix of the path of a typed property of <see cref="LlmInferenceSettings"/>.</summary>
    public const string InferencePrefix = "Inference.";

    /// <summary>Prefix of the path of a key of <see cref="LlmInferenceSettings.Options"/>.</summary>
    public const string OptionsPrefix = "Inference.Options.";

    private sealed record Facade(JsonObjectType Type, object? Default, IReadOnlyList<string> Scope, string Description);

    // Scopes: Temperature, TopP and MaxTokens are members of the configureRequest hook's data; the others marked for a
    // step are read from the request by BaseLlmStep or by the service after that hook ran. JsonSupport is resolved from
    // the profile's and the provider's Inference, not from the request, so a step cannot change it; the framework does not read ToolSupport.
    private static readonly Dictionary<string, Facade> FacadeProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(LlmInferenceSettings.Temperature)] = new(JsonObjectType.Number, null, AllScopes, "Sampling temperature."),
        [nameof(LlmInferenceSettings.TopP)] = new(JsonObjectType.Number, null, AllScopes, "Nucleus sampling threshold."),
        [nameof(LlmInferenceSettings.MaxTokens)] = new(JsonObjectType.Integer, null, AllScopes, "Maximum number of tokens of the answer."),
        [nameof(LlmInferenceSettings.UseStreaming)] = new(JsonObjectType.Boolean, false, AllScopes,
            "Call the service in streaming mode, so the answer is delivered while it is written."),
        [nameof(LlmInferenceSettings.JsonSupport)] = new(JsonObjectType.Boolean, false, ProviderAndProfile,
            "The model supports native structured output: a step with a result schema sends it as the response format. Off: the schema is written into the system prompt."),
        [nameof(LlmInferenceSettings.ToolSupport)] = new(JsonObjectType.Boolean, true, ProviderAndProfile,
            "Whether the model supports tool calls. Declared by the framework; neither the framework nor its bundled services read it."),
        [nameof(LlmInferenceSettings.Stop)] = new(JsonObjectType.Array, null, AllScopes, "Stop sequences."),
        [nameof(LlmInferenceSettings.UseMaxCompletionTokens)] = new(JsonObjectType.Boolean, false, AllScopes,
            "Send MaxTokens as max_completion_tokens instead of max_tokens (reasoning model families of the chat-completions protocol)."),
        [nameof(LlmInferenceSettings.RequestTimeoutSeconds)] = new(JsonObjectType.Integer, null, AllScopes,
            "Per-attempt limit, in seconds, of a non-streaming call. Absent: the service's own default; 0 or less: no limit. A service that cannot enforce it ignores it."),
        [nameof(LlmInferenceSettings.StreamingInactivityTimeoutSeconds)] = new(JsonObjectType.Integer, null, AllScopes,
            "Longest wait, in seconds, for the next line of a stream. Absent: the service's own default; 0 or less: no limit. A service that cannot enforce it ignores it.")
    };

    /// <summary>Names of the typed properties of <see cref="LlmInferenceSettings"/> that <see cref="AddInference"/> knows.</summary>
    public static IReadOnlyCollection<string> InferenceProperties => FacadeProperties.Keys;

    /// <summary>An empty provider schema.</summary>
    /// <param name="description">What the service is.</param>
    /// <param name="additionalOptions">
    /// False when the service ignores every <c>Inference.Options</c> key the schema does not list
    /// (<c>additionalProperties: false</c>).
    /// </param>
    public static JsonSchema Create(string? description = null, bool additionalOptions = true) => new()
    {
        Type = JsonObjectType.Object,
        Description = description,
        AllowAdditionalProperties = additionalOptions
    };

    /// <summary>
    /// The schema of a service that declares nothing, which is what the framework demanded of every provider before
    /// services described themselves: <c>BaseUrl</c> required, <c>ApiKey</c> an optional secret, <c>ApiVersion</c>
    /// optional and every typed property of <see cref="LlmInferenceSettings"/>.
    /// </summary>
    public static JsonSchema Generic()
    {
        JsonSchema schema = Create("Generic LLM provider.")
            .AddBaseUrl("Base URL of the provider's API.")
            .AddApiKey("API key of the provider.")
            .AddApiVersion("API version, for the providers that take one.");
        foreach (string name in FacadeProperties.Keys)
        {
            schema.AddInference(name);
        }

        return schema;
    }

    /// <summary>Adds a property at <paramref name="path"/>; its name is the last segment of the path.</summary>
    /// <param name="schema">The provider schema.</param>
    /// <param name="path">Location in the common configuration (<see cref="PathKeyword"/>).</param>
    /// <param name="type">JSON type; an <see cref="JsonObjectType.Array"/> gets string items (replace <c>Item</c> for another kind).</param>
    /// <param name="description">What the property does, in English.</param>
    /// <param name="scope">Levels where it may be set (<see cref="ScopeKeyword"/>).</param>
    /// <param name="defaultValue">Value used when absent; null when there is none or it is computed.</param>
    /// <param name="required">Whether the property is mandatory.</param>
    /// <param name="secret">Whether the value is a secret.</param>
    /// <returns>The property, for further detail (<c>Enumeration</c>, <c>Item</c>, nested properties).</returns>
    public static JsonSchemaProperty AddProperty(
        this JsonSchema schema,
        string path,
        JsonObjectType type,
        string description,
        IReadOnlyList<string> scope,
        object? defaultValue = null,
        bool required = false,
        bool secret = false)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(scope);

        string name = KeyOf(path);
        JsonSchemaProperty property = new()
        {
            Type = type,
            Description = description,
            ExtensionData = new Dictionary<string, object?>
            {
                [PathKeyword] = path,
                [ScopeKeyword] = scope.ToArray()
            }
        };

        if (type == JsonObjectType.Array)
        {
            property.Item = new JsonSchema { Type = JsonObjectType.String };
        }

        if (defaultValue != null)
        {
            property.Default = defaultValue;
        }

        if (secret)
        {
            property.Format = "password";
            property.ExtensionData[SecretKeyword] = true;
        }

        schema.Properties[name] = property;
        if (required && !schema.RequiredProperties.Contains(name))
        {
            schema.RequiredProperties.Add(name);
        }

        return property;
    }

    /// <summary>
    /// Sets the short, human name of the service (the schema's <c>title</c>), shown next to its technical name where a
    /// host lists the service types, for example "OpenAI Responses"; the schema's <c>description</c> keeps the long text.
    /// </summary>
    public static JsonSchema WithTitle(this JsonSchema schema, string title)
    {
        ArgumentNullException.ThrowIfNull(schema);
        schema.Title = title;
        return schema;
    }

    /// <summary>Adds the provider's <c>BaseUrl</c> (provider level only).</summary>
    public static JsonSchema AddBaseUrl(this JsonSchema schema, string description, bool required = true, string? defaultValue = null)
    {
        schema.AddProperty(BaseUrlPath, JsonObjectType.String, description, ProviderOnly, defaultValue, required);
        return schema;
    }

    /// <summary>Adds the provider's <c>ApiKey</c>, a secret (provider level only).</summary>
    public static JsonSchema AddApiKey(this JsonSchema schema, string description, bool required = false)
    {
        schema.AddProperty(ApiKeyPath, JsonObjectType.String, description, ProviderOnly, null, required, secret: true);
        return schema;
    }

    /// <summary>Adds the provider's <c>ApiVersion</c> (provider level only).</summary>
    public static JsonSchema AddApiVersion(this JsonSchema schema, string description, bool required = false, string? defaultValue = null)
    {
        schema.AddProperty(ApiVersionPath, JsonObjectType.String, description, ProviderOnly, defaultValue, required);
        return schema;
    }

    /// <summary>
    /// Adds a typed property of <see cref="LlmInferenceSettings"/> by its name (<c>Inference.&lt;name&gt;</c>), with the
    /// framework's type and scope.
    /// </summary>
    /// <param name="schema">The provider schema.</param>
    /// <param name="name">One of <see cref="InferenceProperties"/>.</param>
    /// <param name="defaultValue">The service's own default, when it differs from the framework's.</param>
    /// <param name="description">The service's own description, when it means something more specific there.</param>
    public static JsonSchema AddInference(this JsonSchema schema, string name, object? defaultValue = null, string? description = null)
    {
        if (!FacadeProperties.TryGetValue(name, out Facade? facade))
        {
            throw new ArgumentException($"'{name}' is not a typed property of {nameof(LlmInferenceSettings)}.", nameof(name));
        }

        string canonical = FacadeProperties.Keys.First(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
        schema.AddProperty(InferencePrefix + canonical, facade.Type, description ?? facade.Description, facade.Scope, defaultValue ?? facade.Default);
        return schema;
    }

    /// <summary>Adds a key of the free bag (<c>Inference.Options.&lt;key&gt;</c>).</summary>
    /// <param name="schema">The provider schema.</param>
    /// <param name="key">The key, as the service reads it.</param>
    /// <param name="type">JSON type.</param>
    /// <param name="description">What the option does, in English.</param>
    /// <param name="scope">Levels where it may be set; null: provider and profile.</param>
    /// <param name="defaultValue">Value the service uses when the key is absent; null when there is none or it is computed.</param>
    /// <param name="values">The accepted values, for an option with a closed set.</param>
    public static JsonSchemaProperty AddOption(
        this JsonSchema schema,
        string key,
        JsonObjectType type,
        string description,
        IReadOnlyList<string>? scope = null,
        object? defaultValue = null,
        IEnumerable<string>? values = null)
    {
        JsonSchemaProperty property = schema.AddProperty(OptionsPrefix + key, type, description, scope ?? ProviderAndProfile, defaultValue);
        foreach (string value in values ?? [])
        {
            property.Enumeration.Add(value);
        }

        return property;
    }

    /// <summary>
    /// Marks the property <paramref name="key"/> as THE option that controls the reasoning of the service
    /// (<see cref="ReasoningKeyword"/>); a mark on any other property of the schema is removed, so there is at most one.
    /// </summary>
    /// <param name="schema">The provider schema.</param>
    /// <param name="key">Name of a property already in the schema.</param>
    /// <param name="levels">Suggested values, from least to most reasoning; none for a boolean or a free value.</param>
    /// <param name="closed">The levels are the only accepted values: they are also written as the property's <c>enum</c>.</param>
    /// <returns>The marked property.</returns>
    public static JsonSchemaProperty MarkReasoning(this JsonSchema schema, string key, IEnumerable<string>? levels = null, bool closed = false)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!schema.Properties.TryGetValue(key, out JsonSchemaProperty? property))
        {
            throw new ArgumentException($"The schema has no property '{key}' to mark as the reasoning option.", nameof(key));
        }

        foreach (JsonSchemaProperty other in schema.Properties.Values)
        {
            other.ExtensionData?.Remove(ReasoningKeyword);
        }

        string[] list = [.. levels ?? []];
        property.ExtensionData ??= new Dictionary<string, object?>();
        property.ExtensionData[ReasoningKeyword] = list.Length > 0 ? list : true;
        if (closed && list.Length > 0 && property.Enumeration.Count == 0)
        {
            foreach (string level in list)
            {
                property.Enumeration.Add(level);
            }
        }

        return property;
    }

    /// <summary>The name of the property marked with <see cref="ReasoningKeyword"/>, or null when the service marks none.</summary>
    public static string? ReasoningKeyOf(JsonSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        foreach (KeyValuePair<string, JsonSchemaProperty> property in schema.Properties)
        {
            if (IsReasoning(property.Value))
            {
                return property.Key;
            }
        }

        return null;
    }

    /// <summary>Whether a property carries <see cref="ReasoningKeyword"/>.</summary>
    public static bool IsReasoning(JsonSchema property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return Extension(property, ReasoningKeyword) switch
        {
            null => false,
            bool flag => flag,
            JValue { Type: JTokenType.Boolean } value => value.Value<bool>(),
            string or JValue => false,
            IEnumerable => true,
            _ => false
        };
    }

    /// <summary>
    /// The values a host offers for the reasoning option, from least to most: the levels of <see cref="ReasoningKeyword"/>,
    /// else its <c>enum</c>, else <c>false</c> and <c>true</c> for a boolean; empty for a free value.
    /// </summary>
    public static IReadOnlyList<string> ReasoningLevelsOf(JsonSchema property)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (Extension(property, ReasoningKeyword) is IEnumerable items and not string and not JValue)
        {
            string[] levels = [.. items.Cast<object?>().Select(i => i?.ToString()).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!)];
            if (levels.Length > 0)
            {
                return levels;
            }
        }

        if (property.Enumeration.Count > 0)
        {
            return [.. property.Enumeration.Select(e => e?.ToString()).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!)];
        }

        return property.Type == JsonObjectType.Boolean ? ["false", "true"] : [];
    }

    /// <summary>The last segment of a path: the configuration key and the name of the schema property.</summary>
    public static string KeyOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path[(path.LastIndexOf('.') + 1)..];
    }

    /// <summary>The location of a property (<see cref="PathKeyword"/>), or null when it declares none.</summary>
    public static string? PathOf(JsonSchema property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return Extension(property, PathKeyword) switch
        {
            string text => text,
            JValue { Type: JTokenType.String } value => value.Value<string>(),
            _ => null
        };
    }

    /// <summary>
    /// The levels where a property may be set (<see cref="ScopeKeyword"/>); empty when it declares none. The former name of
    /// <see cref="ProfileScope"/> (<c>"role"</c>) is read as <see cref="ProfileScope"/>.
    /// </summary>
    public static IReadOnlyList<string> ScopesOf(JsonSchema property)
    {
        ArgumentNullException.ThrowIfNull(property);
        IEnumerable<string> scopes = Extension(property, ScopeKeyword) switch
        {
            string text => [text],
            IEnumerable items => items.Cast<object?>().Select(i => i?.ToString()).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!),
            _ => []
        };
        return [.. scopes.Select(s => string.Equals(s, "role", StringComparison.OrdinalIgnoreCase) ? ProfileScope : s).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Whether a property is a secret: <see cref="SecretKeyword"/> or format <c>password</c>.</summary>
    public static bool IsSecret(JsonSchema property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return property.Format == "password" || Extension(property, SecretKeyword) switch
        {
            bool flag => flag,
            JValue { Type: JTokenType.Boolean } value => value.Value<bool>(),
            _ => false
        };
    }

    /// <summary>Whether <paramref name="path"/> is under <c>Inference</c> (a typed property or a key of the free bag).</summary>
    public static bool IsInferencePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.StartsWith(InferencePrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static object? Extension(JsonSchema property, string keyword)
        => property.ExtensionData != null && property.ExtensionData.TryGetValue(keyword, out object? value) ? value : null;
}
