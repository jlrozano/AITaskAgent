using Newtonsoft.Json.Linq;

namespace AITaskAgent.LLM.Models;

/// <summary>
/// A model a provider reports. <see cref="Name"/> is what a profile's <c>Model</c> takes. Everything else is optional: a
/// field is filled only when the provider's own API returns it (no price is ever taken from a table kept by hand).
/// </summary>
/// <param name="Name">Identifier of the model, as the provider expects it in a request.</param>
/// <param name="DisplayName">Human-readable name, when the provider gives one that differs from <paramref name="Name"/>.</param>
/// <param name="ContextWindow">Context window in tokens, when the provider reports it.</param>
/// <param name="InputPricePerMillion">USD per million input tokens, when the provider reports it.</param>
/// <param name="OutputPricePerMillion">USD per million output tokens, when the provider reports it.</param>
/// <param name="CachedInputPricePerMillion">USD per million input tokens read from the provider's prompt cache, when the provider reports it.</param>
public sealed record LlmModelInfo(
    string Name,
    string? DisplayName = null,
    int? ContextWindow = null,
    decimal? InputPricePerMillion = null,
    decimal? OutputPricePerMillion = null,
    decimal? CachedInputPricePerMillion = null);

/// <summary>The answer of <c>ILlmService.ListModelsAsync</c>.</summary>
/// <param name="Models">The models, without duplicates, sorted by name.</param>
/// <param name="Source"><see cref="SourceApi"/> (the provider was just asked) or <see cref="SourceBuiltin"/> (a fixed list: the service has nothing to ask).</param>
public sealed record LlmModelList(IReadOnlyList<LlmModelInfo> Models, string Source)
{
    /// <summary>The provider's API was asked.</summary>
    public const string SourceApi = "api";

    /// <summary>A fixed list of the service: nothing was asked and nothing was sent.</summary>
    public const string SourceBuiltin = "builtin";
}

/// <summary>
/// What a service needs to list the models of one provider, without the engine: the values of the provider's
/// configuration entry, already expanded and decrypted by the caller, plus the transport limits.
/// </summary>
/// <remarks>
/// A class, not a record: a record's synthesized <c>ToString()</c> would print <see cref="ApiKey"/>.
/// </remarks>
public sealed class LlmModelListRequest
{
    /// <summary>Name of the provider in the configuration; used only in error messages (null: the service's name).</summary>
    public string? ProviderName { get; init; }

    /// <summary>The provider's <c>BaseUrl</c>, expanded.</summary>
    public string? BaseUrl { get; init; }

    /// <summary>The provider's <c>ApiKey</c>, expanded and decrypted. Never logged, returned or put in an error.</summary>
    public string? ApiKey { get; init; }

    /// <summary>The provider's <c>ApiVersion</c>.</summary>
    public string? ApiVersion { get; init; }

    /// <summary>The provider's <c>Inference.Options</c> (the facade properties live there too); null when it has none.</summary>
    public JObject? Options { get; init; }

    /// <summary>
    /// Message handler of the HTTP calls (tests pass a fake). Null: a shared handler that follows no redirects and keeps
    /// no cookies. It is never disposed by the service.
    /// </summary>
    public HttpMessageHandler? Handler { get; init; }

    /// <summary>Limit of each HTTP call; null: 15 seconds.</summary>
    public TimeSpan? Timeout { get; init; }
}

/// <summary>
/// Why the models of a provider could not be listed. <see cref="Code"/> is stable; the message never carries a key, a
/// URL taken from an exception or a provider's response body.
/// </summary>
public sealed class LlmModelListException(string code, string message) : Exception(message)
{
    /// <summary>The service has no way of listing models.</summary>
    public const string NotSupported = "models_not_supported";

    /// <summary>The provider needs an API key to list models and has none.</summary>
    public const string NoKey = "models_no_key";

    /// <summary>The provider's configuration cannot be used (no BaseUrl, not an http(s) URL...).</summary>
    public const string BadConfig = "models_bad_config";

    /// <summary>The provider rejected the API key (HTTP 401 or 403).</summary>
    public const string Unauthorized = "models_unauthorized";

    /// <summary>The provider did not answer: network error or timeout.</summary>
    public const string Unreachable = "models_unreachable";

    /// <summary>The provider answered something unusable: another HTTP status, a body too large, not JSON.</summary>
    public const string Failed = "models_failed";

    /// <summary>
    /// <see cref="NotSupported"/>, <see cref="NoKey"/>, <see cref="BadConfig"/>, <see cref="Unauthorized"/>,
    /// <see cref="Unreachable"/> or <see cref="Failed"/>.
    /// </summary>
    public string Code { get; } = code;
}
