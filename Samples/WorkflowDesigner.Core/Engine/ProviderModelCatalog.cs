using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// A model a provider reports (<c>name</c> is what a profile's <c>Model</c> takes). Everything else is there only when the
/// provider's own API returns it (<see cref="LlmModelInfo"/>): prices are USD per million tokens.
/// </summary>
public sealed record ProviderModelDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("displayName")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayName = null,
    [property: JsonPropertyName("contextWindow")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ContextWindow = null,
    [property: JsonPropertyName("inputPricePerMillion")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? InputPricePerMillion = null,
    [property: JsonPropertyName("outputPricePerMillion")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? OutputPricePerMillion = null,
    [property: JsonPropertyName("cachedInputPricePerMillion")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? CachedInputPricePerMillion = null);

/// <summary>The answer of <see cref="ProviderModelCatalog.ListAsync"/>: <c>source</c> is <c>api</c> (just asked), <c>cache</c> or <c>builtin</c> (a fixed list: the service has nothing to ask).</summary>
public sealed record ProviderModelsResult(
    [property: JsonPropertyName("models")] IReadOnlyList<ProviderModelDto> Models,
    [property: JsonPropertyName("source")] string Source);

/// <summary>Why the models of a provider could not be listed. <see cref="Code"/> is stable; the message never carries a key or a provider's body.</summary>
public sealed class ProviderModelsException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary><c>models_not_supported</c>, <c>models_no_key</c>, <c>models_bad_config</c>, <c>models_unauthorized</c>, <c>models_unreachable</c> or <c>models_failed</c>.</summary>
    public string Code { get; } = code;
}

/// <summary>
/// Lists the models of a provider of a package (<c>POST /api/packages/{id}/providers/{name}/models</c>) by asking the
/// provider's LLM service (<see cref="ILlmService.ListModelsAsync"/>): how each service lists, and whether it can, is the
/// service's own business (<see cref="ILlmService.Describe"/>). What stays here is the designer's part: finding the
/// provider in the package's saved configuration, expanding its <c>${VARIABLE}</c>s, decrypting its key and caching the
/// answer. The key is decrypted here, handed to the service for the request and dropped: it is never returned, logged or
/// put in an error. Answers asked to an API are cached for a minute (by service, URL, API version and a hash of the key);
/// the limit of each call and the rules of the HTTP transport are the framework's (<c>LlmModelListHttp</c>: 15 s by
/// default, redirects not followed).
/// </summary>
public sealed class ProviderModelCatalog
{
    private const string CacheSource = "cache";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(1);

    private readonly HttpMessageHandler? _handler;
    private readonly TimeSpan? _timeout;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<ProviderModelDto> Models)> _cache = [];
    private readonly Lock _lock = new();

    /// <param name="handler">Message handler of the requests (tests pass a fake; null = the framework's shared one, without redirects).</param>
    /// <param name="timeout">Limit of each call (null = the framework's default, 15 s).</param>
    /// <param name="clock">Clock of the cache.</param>
    public ProviderModelCatalog(HttpMessageHandler? handler = null, TimeSpan? timeout = null, TimeProvider? clock = null)
    {
        _handler = handler;
        _timeout = timeout;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The service types whose models can be listed: the known services that say so (<see cref="LlmProviderDescription.CanListModels"/>).</summary>
    public static IReadOnlyList<string> SupportedServiceTypes
        => [.. EngineServices.KnownLlmServices.Keys.Where(Supports)];

    /// <summary>True when <paramref name="serviceType"/> (as a provider declares it) resolves to a service that lists its models.</summary>
    public static bool Supports(string serviceType)
        => LlmServiceDescriptions.Find(serviceType)?.Describe().CanListModels == true;

    /// <summary>The models of provider <paramref name="providerName"/> of the package's saved configuration.</summary>
    /// <exception cref="KeyNotFoundException">The configuration has no such provider.</exception>
    /// <exception cref="SecretsLockedException">The key is encrypted with a password that is not unlocked.</exception>
    /// <exception cref="ApiKeyDecryptionException">The key cannot be decrypted.</exception>
    /// <exception cref="ProviderModelsException">The provider cannot be asked or does not answer.</exception>
    public async Task<ProviderModelsResult> ListAsync(ConfigStore config, string providerName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        JsonObject? environment = config.ReadForEngine(includeMcpSecrets: false);
        JsonObject? providers = EnvironmentJson.GetObject(environment, "Providers");
        string? key = providers?.Select(p => p.Key).FirstOrDefault(k => k.Equals(providerName, StringComparison.OrdinalIgnoreCase));
        if (key == null || providers![key] is not JsonObject provider)
        {
            throw new KeyNotFoundException($"Provider '{providerName}' is not in the configuration.");
        }

        string declared = LlmServiceDescriptions.ServiceTypeOf(key, provider);
        ILlmService? service = LlmServiceDescriptions.Find(declared);
        LlmProviderDescription? description = service?.Describe();
        if (service == null || description is not { CanListModels: true })
        {
            throw new ProviderModelsException(LlmModelListException.NotSupported,
                $"The models of service type '{declared}' cannot be listed (they can for: {string.Join(", ", SupportedServiceTypes)}); add them by hand.");
        }

        // Only what the service's schema declares is read: a service without an ApiKey property (claude-code) is never handed one.
        string baseUrl = Declares(description.Schema, LlmProviderSchema.BaseUrlPath) ? Expand(provider, LlmProviderSchema.BaseUrlPath, key) : string.Empty;
        string apiKey = Declares(description.Schema, LlmProviderSchema.ApiKeyPath) ? Expand(provider, LlmProviderSchema.ApiKeyPath, key) : string.Empty;
        string apiVersion = Declares(description.Schema, LlmProviderSchema.ApiVersionPath) ? Expand(provider, LlmProviderSchema.ApiVersionPath, key) : string.Empty;

        string cacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{service.Name}\n{baseUrl}\n{apiVersion}\n{apiKey}")));
        lock (_lock)
        {
            if (_cache.TryGetValue(cacheKey, out var hit) && _clock.GetUtcNow() - hit.At < CacheTtl)
            {
                return new ProviderModelsResult(hit.Models, CacheSource);
            }
        }

        LlmModelList listed;
        try
        {
            listed = await service.ListModelsAsync(new LlmModelListRequest
            {
                ProviderName = key,
                BaseUrl = baseUrl.Length > 0 ? baseUrl : null,
                ApiKey = apiKey.Length > 0 ? apiKey : null,
                ApiVersion = apiVersion.Length > 0 ? apiVersion : null,
                Options = OptionsOf(provider),
                Handler = _handler,
                Timeout = _timeout
            }, cancellationToken);
        }
        catch (LlmModelListException ex)
        {
            // Same codes; the framework's message already carries no key, no URL of an exception and no provider body.
            throw new ProviderModelsException(ex.Code, ex.Message);
        }

        IReadOnlyList<ProviderModelDto> models = [.. listed.Models.Select(m => new ProviderModelDto(
            m.Name, m.DisplayName, m.ContextWindow, m.InputPricePerMillion, m.OutputPricePerMillion, m.CachedInputPricePerMillion))];

        // A fixed list costs nothing to give again and is not an answer of the provider: only what was asked is cached.
        if (listed.Source == LlmModelList.SourceApi)
        {
            lock (_lock)
            {
                if (_cache.Count >= 50)
                {
                    _cache.Clear();
                }

                _cache[cacheKey] = (_clock.GetUtcNow(), models);
            }
        }

        return new ProviderModelsResult(models, listed.Source);
    }

    private static bool Declares(JsonSchema schema, string path)
        => schema.Properties.Values.Any(p => string.Equals(LlmProviderSchema.PathOf(p), path, StringComparison.OrdinalIgnoreCase));

    /// <summary>The provider's text at <paramref name="field"/> with its variables expanded; empty when it has none.</summary>
    private static string Expand(JsonObject provider, string field, string providerName)
    {
        string text = (EnvironmentJson.GetString(provider, field) ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        string expanded = EnvironmentSections.Expand(text, out IReadOnlyList<string> undefined);
        return undefined.Count > 0
            ? throw new ProviderModelsException(LlmModelListException.BadConfig,
                $"Provider '{providerName}': {field} uses undefined variable(s) {string.Join(", ", undefined)}.")
            : expanded;
    }

    /// <summary>
    /// The provider's <c>Inference</c> as the framework binds it: its typed properties and the keys of its <c>Options</c> in one
    /// bag, with the variables of its texts expanded (an undefined one is left as written). Null when it has none.
    /// </summary>
    private static JObject? OptionsOf(JsonObject provider)
    {
        if (EnvironmentJson.GetObject(provider, "Inference") is not { } inference)
        {
            return null;
        }

        JObject bag = [];
        foreach ((string name, JsonNode? value) in inference)
        {
            if (value != null && !name.Equals("Options", StringComparison.OrdinalIgnoreCase))
            {
                bag[name] = Expanded(JToken.Parse(value.ToJsonString()));
            }
        }

        if (EnvironmentJson.GetObject(inference, "Options") is { } options)
        {
            bag.Merge(Expanded(JToken.Parse(options.ToJsonString())), new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
        }

        return bag.Count > 0 ? bag : null;
    }

    private static JToken Expanded(JToken token)
    {
        foreach (JValue text in (token as JContainer)?.DescendantsAndSelf().OfType<JValue>().Where(v => v.Type == JTokenType.String).ToList() ?? [])
        {
            text.Value = EnvironmentSections.Expand(text.Value<string>() ?? string.Empty, out _);
        }

        return token is JValue { Type: JTokenType.String } value
            ? new JValue(EnvironmentSections.Expand(value.Value<string>() ?? string.Empty, out _))
            : token;
    }
}
