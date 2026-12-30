using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using AITaskAgent.Resilience;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenAILLmService.Normalization;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;

namespace OpenAILLmService;

/// <summary>
/// OpenAI-compatible implementation of ILlmService using direct HTTP calls.
/// Supports any provider that implements the OpenAI chat completions protocol
/// (OpenAI, OpenRouter, NVIDIA, Ollama, LM Studio, etc.) directly, and is the base for provider
/// subclasses whose protocol diverges just enough to need it - see
/// <see cref="AzureOpenAILlmService"/> (different endpoint shape and auth header) and
/// <see cref="OpenRouterLlmService"/> (attribution headers). A provider only earns a subclass when
/// its particularities are its own concept, never meaningful for another vendor served by this same
/// class (Azure's deployment-based URL, OpenRouter's ranking headers) - particularities tied to the
/// *model* rather than the vendor (a reasoning model's `&lt;think&gt;` tag, an XML tool-call dialect)
/// belong in <see cref="OpenAiPluginRegistry"/> instead, since the same model can sit behind any of
/// these vendors and the two kinds of quirk must be free to combine.
/// </summary>
public class OpenAILlmService : ILlmService, IDisposable
{
    /// <inheritdoc />
    public virtual string Name => "openai";

    private readonly ConcurrentDictionary<string, HttpClient> _clients = new();
    private readonly Lock _clientsLock = new();
    private readonly ILogger _logger;

    /// <summary>The logger, for subclasses of this assembly that reuse the transport (see the Responses services).</summary>
    internal ILogger Logger => _logger;

    private static readonly HashSet<int> TransientStatusCodes = [429, 500, 502, 503, 504];

    private readonly int _retryMaxAttempts;
    private readonly TimeSpan _retryInitialDelay;
    private readonly TimeSpan _retryMaxDelay;

    /// <param name="logger">Logger instance.</param>
    /// <param name="retryPolicy">
    /// Retry settings for transient failures. Only the attempt count and delays are used: whether
    /// a given failure is transient is decided by <see cref="LlmResult.IsRetriable"/>.
    /// </param>
    public OpenAILlmService(ILogger<OpenAILlmService> logger, RetryPolicy? retryPolicy = null)
        : this((ILogger)logger, retryPolicy)
    {
    }

    /// <summary>
    /// For a subclass whose own constructor requests <c>ILogger&lt;TSubclass&gt;</c> from DI and
    /// forwards it here - the plain <see cref="ILogger"/> parameter (rather than
    /// <c>ILogger&lt;OpenAILlmService&gt;</c>) is what lets that subclass's log lines carry its own
    /// category instead of this base type's, without any generics on this class.
    /// </summary>
    protected OpenAILlmService(ILogger logger, RetryPolicy? retryPolicy = null)
    {
        _logger = logger;

        var policy = retryPolicy ?? new RetryPolicy
        {
            MaxAttempts = DefaultRetryMaxAttempts,
            InitialDelay = DefaultRetryInitialDelay,
            MaxDelay = DefaultRetryMaxDelay
        };

        _retryMaxAttempts = Math.Max(1, policy.MaxAttempts);
        _retryInitialDelay = policy.InitialDelay;
        _retryMaxDelay = policy.MaxDelay;

        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("OpenAILlmService initialized.");
    }

    /// <summary>
    /// Option (provider's or profile's <c>Inference</c>) with the most calls in flight at once per endpoint+deployment;
    /// 0 or less removes the limit. It has no facade in the framework: it travels in
    /// <see cref="AITaskAgent.LLM.Configuration.LlmInferenceSettings.Options"/> and is excluded from the request body.
    /// </summary>
    public const string MaxConcurrentRequestsKey = "MaxConcurrentRequests";

    /// <summary>Option (provider's or profile's <c>Inference</c>): attempts per call, first one included. Overrides the service's policy.</summary>
    public const string RetryMaxAttemptsKey = "RetryMaxAttempts";

    /// <summary>
    /// Option: seconds of the first backoff, and the floor of every wait after a 429/503 (the wait is never below
    /// <c>floor * 2^(attempt-1)</c>, even when the provider's <c>Retry-After</c> is shorter: a token-per-minute quota
    /// does not recover in two seconds).
    /// </summary>
    public const string RetryInitialDelaySecondsKey = "RetryInitialDelaySeconds";

    /// <summary>Option: ceiling in seconds of a retry wait (and of the shared pause that follows a 429/503).</summary>
    public const string RetryMaxDelaySecondsKey = "RetryMaxDelaySeconds";

    /// <summary>Attempts when neither the option nor the injected policy say otherwise.</summary>
    public const int DefaultRetryMaxAttempts = 7;
    /// <summary>First backoff and 429/503 floor when nothing else is set.</summary>
    public static readonly TimeSpan DefaultRetryInitialDelay = TimeSpan.FromSeconds(5);
    /// <summary>Retry wait ceiling when nothing else is set.</summary>
    public static readonly TimeSpan DefaultRetryMaxDelay = TimeSpan.FromSeconds(60);

    /// <summary>Limit when the option is absent: the concurrency known to be safe against Azure's token quota.</summary>
    public const int DefaultMaxConcurrentRequests = 9;

    /// <summary>
    /// Where the gates live. One service instance is created per profile, and every instance pointing at the same
    /// BaseUrl+deployment must share limit and pause, so it is the process-wide registry unless a test swaps it.
    /// </summary>
    internal LlmCallGateRegistry Gates { get; set; } = LlmCallGateRegistry.Shared;

    internal LlmCallGate GateOf(LlmRequest request)
    {
        var limit = request.GetOption<int?>(MaxConcurrentRequestsKey) ?? DefaultMaxConcurrentRequests;
        return Gates.For(LlmCallGateRegistry.KeyOf(request.BaseUrl, request.Model), limit);
    }

    /// <summary>
    /// The pause the provider asked for with a 429 or 503, shared with every call of the same gate, capped at
    /// <paramref name="maxDelay"/> (<see cref="RetryMaxDelaySecondsKey"/>): a raw <c>Retry-After</c> of minutes held every call
    /// of the deployment for that long, whatever the ceiling.
    /// </summary>
    internal static void ReportThrottle(LlmCallGate gate, int statusCode, TimeSpan? retryAfter, TimeSpan maxDelay)
    {
        if (statusCode is 429 or 503 && retryAfter is { } wait)
            gate.ReportThrottle(wait < maxDelay ? wait : maxDelay);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var client in _clients.Values)
            client.Dispose();
        _clients.Clear();
    }

    // -------------------------------------------------------------------------
    // Description and model listing
    // -------------------------------------------------------------------------

    /// <summary>
    /// OpenAI's own API. Chat completions does not fall back to it (a compatible provider without BaseUrl would send its
    /// key to OpenAI); the Responses service still uses it as its default.
    /// </summary>
    public const string DefaultBaseUrl = "https://api.openai.com/v1";

    /// <summary>
    /// The properties of a provider that uses this service: <c>BaseUrl</c> required, with no default (the service speaks to
    /// many vendors, so it cannot guess which one),
    /// <c>ApiKey</c> an optional secret (a local server needs none) and what <see cref="BuildRequestBody"/> and the
    /// transport read. Models are listed with <c>GET {BaseUrl}/models</c>.
    /// </summary>
    public virtual LlmProviderDescription Describe() => new(
        OpenAIProviderSchemas.Create("OpenAI-compatible chat completions API (OpenAI, Groq, NVIDIA, LM Studio...).")
            .WithTitle("OpenAI-compatible Chat Completions")
            .AddBaseUrl("Base URL of the API, up to the version segment (the service appends /chat/completions), e.g. " + DefaultBaseUrl + " for OpenAI.", required: true)
            .AddApiKey("API key, sent as a bearer token. A local server may need none.")
            .AddChatCompletions()
            .AddReasoningEffort(),
        CanListModels: true);

    /// <summary>
    /// The models of the provider: <c>GET {BaseUrl}/models</c> with the key as a bearer token (no header without a
    /// key). The OpenAI protocol returns identifiers only; a subclass whose vendor returns more reads it in
    /// <see cref="ReadListedModel"/>.
    /// </summary>
    /// <exception cref="LlmModelListException">See <see cref="LlmModelListHttp"/>.</exception>
    public virtual async Task<LlmModelList> ListModelsAsync(LlmModelListRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var root = LlmModelListHttp.RequireHttpUrl(ModelListBaseUrl(request), LlmModelListHttp.LabelOf(request, Name));
        var url = new Uri(root.ToString().TrimEnd('/') + "/models");
        var body = await LlmModelListHttp.GetJsonAsync(request, url, message =>
        {
            if (!string.IsNullOrEmpty(request.ApiKey))
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.ApiKey);
        }, cancellationToken).ConfigureAwait(false);

        var models = new List<LlmModelInfo>();
        foreach (var item in (body as JObject)?["data"] as JArray ?? [])
        {
            if (ReadListedModel(item) is { } model)
                models.Add(model);
            if (models.Count >= LlmModelListHttp.MaxModels)
                break;
        }

        return new LlmModelList(LlmModelListHttp.Sorted(models), LlmModelList.SourceApi);
    }

    /// <summary>The base URL the listing asks: the provider's (none means no listing; see <see cref="Describe"/>).</summary>
    protected internal virtual string? ModelListBaseUrl(LlmModelListRequest request) => request.BaseUrl;

    /// <summary>One entry of the listing's <c>data</c> array as a model, or null to leave it out (no <c>id</c>).</summary>
    protected internal virtual LlmModelInfo? ReadListedModel(JToken item)
    {
        var id = LlmModelListHttp.Text((item as JObject)?["id"]);
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var display = LlmModelListHttp.Text(item["name"]);
        return new LlmModelInfo(id, string.IsNullOrWhiteSpace(display) || display == id ? null : display);
    }

    // -------------------------------------------------------------------------
    // Infrastructure
    // -------------------------------------------------------------------------

    internal static bool IsRetriable(int statusCode) =>
        TransientStatusCodes.Contains(statusCode);

    /// <summary>How much of an unexpected response body reaches the log.</summary>
    internal const int RawBodyLogLimit = 4000;

    internal static string Truncate(string value, int maxLength) =>
        string.IsNullOrEmpty(value) || value.Length <= maxLength
            ? value
            : value[..maxLength] + $"... [truncated, {value.Length} chars total]";

    internal HttpClient GetOrCreateClient(LlmRequest request)
    {
        var cacheKey = $"{request.BaseUrl}|{request.ApiKey}";
        if (_clients.TryGetValue(cacheKey, out var cached))
            return cached;

        // One creation per key: two first calls racing used to build a client each, and the one that lost the TryAdd
        // was returned, used and never disposed. A lock rather than dispose-the-loser, because a subclass's handler
        // may be shared between clients (disposing the loser would dispose it), and rather than Lazy, which would cache
        // a creation that threw.
        lock (_clientsLock)
        {
            if (_clients.TryGetValue(cacheKey, out cached))
                return cached;

            var created = CreateClient(request);
            _clients[cacheKey] = created;
            return created;
        }
    }

    private HttpClient CreateClient(LlmRequest request)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Creating new HTTP client for provider: {Provider}, baseUrl: {BaseUrl}",
                Name, request.BaseUrl);
            // Only whether a key is set and its length: not even a prefix of it belongs in a log.
            _logger.LogInformation(
                "ApiKey: {State}",
                string.IsNullOrEmpty(request.ApiKey) ? "not set" : $"set (length {request.ApiKey.Length})");
        }

        // No client-wide timeout: the limits are per request (RequestTimeoutOf, StreamingInactivityTimeoutOf), because
        // they depend on the provider's or the profile's settings and one client serves every profile of a base URL and key.
        // The old fixed 30 minutes meant a hung call cost half an hour and failed with an opaque cancellation.
        var client = new HttpClient(CreateHttpMessageHandler())
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        ConfigureAuthentication(client, request);
        ConfigureExtraHeaders(client, request);
        return client;
    }

    /// <summary>
    /// The handler under each cached <see cref="HttpClient"/>. A subclass can supply its own (a proxy, a test double);
    /// the client disposes it with itself.
    /// </summary>
    protected internal virtual HttpMessageHandler CreateHttpMessageHandler() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    };

    /// <summary>
    /// Per-attempt limit of a non-streaming call when neither the provider nor the profile sets
    /// <see cref="AITaskAgent.LLM.Configuration.LlmInferenceSettings.RequestTimeoutSeconds"/>: 5 minutes, half a typical
    /// 10-minute step limit, so an attempt that hangs still leaves time for a retry inside the step.
    /// </summary>
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Longest wait for the next line of a stream when neither the provider nor the profile sets
    /// <see cref="AITaskAgent.LLM.Configuration.LlmInferenceSettings.StreamingInactivityTimeoutSeconds"/>.
    /// </summary>
    public static readonly TimeSpan DefaultStreamingInactivityTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Option (provider's, profile's or step's <c>Inference</c>): longest provider time, in seconds, without a useful event
    /// of a stream (a text, reasoning or tool-call delta, an output item, the completion); 0 or less removes the limit.
    /// Unlike <c>StreamingInactivityTimeoutSeconds</c>, keep-alives and status events do not restart it. It has no facade in
    /// the framework: it travels in <see cref="AITaskAgent.LLM.Configuration.LlmInferenceSettings.Options"/> and is
    /// excluded from the request body.
    /// </summary>
    public const string StreamingNoProgressTimeoutSecondsKey = "StreamingNoProgressTimeoutSeconds";

    /// <summary>
    /// Longest provider time without a useful stream event when no <see cref="StreamingNoProgressTimeoutSecondsKey"/> is
    /// set: long enough for a reasoning model that thinks for minutes before its first delta.
    /// </summary>
    public static readonly TimeSpan DefaultStreamingNoProgressTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Wait for the call gate after which a warning is logged (the call keeps waiting).</summary>
    internal TimeSpan GateWaitWarningAfter { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Largest limit <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> accepts, in seconds; above it there is none.</summary>
    private const int MaxTimeoutSeconds = (int)((uint.MaxValue - 1L) / 1000);

    /// <summary>The request's per-attempt limit, or null when it is disabled (0 or less).</summary>
    internal static TimeSpan? RequestTimeoutOf(LlmRequest request) =>
        ToLimit(request.RequestTimeoutSeconds, DefaultRequestTimeout);

    /// <summary>The request's streaming inactivity limit, or null when it is disabled (0 or less).</summary>
    internal static TimeSpan? StreamingInactivityTimeoutOf(LlmRequest request) =>
        ToLimit(request.StreamingInactivityTimeoutSeconds, DefaultStreamingInactivityTimeout);

    /// <summary>The request's streaming no-progress limit, or null when it is disabled (0 or less).</summary>
    internal static TimeSpan? StreamingNoProgressTimeoutOf(LlmRequest request) =>
        ToLimit(request.GetOption<int?>(StreamingNoProgressTimeoutSecondsKey), DefaultStreamingNoProgressTimeout);

    /// <summary>
    /// Takes a slot of <paramref name="gate"/>, logging a warning when the wait (concurrency limit or a shared pause after a
    /// 429/503) passes <see cref="GateWaitWarningAfter"/>, so a call queued for minutes is visible before it even starts.
    /// </summary>
    internal async Task<IDisposable> EnterGateAsync(LlmCallGate gate, LlmRequest request, CancellationToken cancellationToken)
    {
        var entering = gate.EnterAsync(cancellationToken);
        if (entering.IsCompleted) return await entering;

        var startedAt = Stopwatch.GetTimestamp();
        using (var warnAfter = new CancellationTokenSource())
        {
            var warning = Task.Delay(GateWaitWarningAfter, warnAfter.Token);
            if (await Task.WhenAny(entering, warning) == warning && _logger.IsEnabled(LogLevel.Warning))
            {
                var pausedUntil = gate.NotBefore;
                _logger.LogWarning(
                    "Call to model {Model} still waiting for its gate after {Seconds} s (MaxConcurrentRequests {Limit}{Pause}).",
                    request.Model, FormatSeconds(Stopwatch.GetElapsedTime(startedAt)), gate.Limit,
                    pausedUntil > DateTimeOffset.UtcNow ? $", provider pause until {pausedUntil:O}" : string.Empty);
            }
            warnAfter.Cancel();
        }

        var slot = await entering;
        var waited = Stopwatch.GetElapsedTime(startedAt);
        if (waited >= GateWaitWarningAfter && _logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Call to model {Model} entered its gate after {Seconds} s.", request.Model, FormatSeconds(waited));
        return slot;
    }

    private static TimeSpan? ToLimit(int? seconds, TimeSpan fallback) => seconds switch
    {
        null => fallback,
        <= 0 => null,
        > MaxTimeoutSeconds => null,
        { } s => TimeSpan.FromSeconds(s)
    };

    internal static string FormatSeconds(TimeSpan limit) =>
        limit.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Sets the client's auth header. The OpenAI chat-completions protocol authenticates with a
    /// bearer token; a vendor whose auth scheme differs (Azure OpenAI uses an <c>api-key</c> header
    /// instead) overrides this rather than the whole client-creation method.
    /// </summary>
    protected internal virtual void ConfigureAuthentication(HttpClient client, LlmRequest request)
    {
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", request.ApiKey ?? "");
    }

    /// <summary>
    /// Hook for headers specific to one vendor's own concept (e.g. OpenRouter's attribution
    /// headers) rather than the shared chat-completions protocol. No-op by default: sending a
    /// vendor's headers to every other vendor - which is what this used to do unconditionally - is
    /// harmless to OpenRouter itself but leaks an unrelated vendor's identity into every request.
    /// </summary>
    protected internal virtual void ConfigureExtraHeaders(HttpClient client, LlmRequest request)
    {
    }

    /// <summary>
    /// Framework facade properties (see LlmInferenceSettings) that share the Options JObject with
    /// vendor-specific passthrough keys. They are already handled explicitly above, or don't map
    /// to anything in the OpenAI protocol, so they must not be forwarded as raw body fields.
    /// </summary>
    internal static readonly HashSet<string> FrameworkFacadeOptionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Temperature", "TopP", "MaxTokens", "UseStreaming", "JsonSupport", "ToolSupport", "Stop",
        "UseMaxCompletionTokens", "RequestTimeoutSeconds", "StreamingInactivityTimeoutSeconds",
        StreamingNoProgressTimeoutSecondsKey, MaxConcurrentRequestsKey, RetryMaxAttemptsKey, RetryInitialDelaySecondsKey, RetryMaxDelaySecondsKey,
        // Read only by the Azure model listing (AzureRetailPrices), never part of a request.
        AzureRetailPrices.RegionKey, AzureRetailPrices.DeploymentTypeKey
    };

    /// <summary>
    /// Builds the chat-completions URL. Azure OpenAI's shape diverges enough (deployment in the
    /// path, mandatory <c>api-version</c> query string) that <see cref="AzureOpenAILlmService"/>
    /// overrides this rather than branching on vendor here.
    /// </summary>
    protected internal virtual string GetEndpoint(LlmRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.BaseUrl))
            throw new InvalidOperationException($"The provider of service '{Name}' has no BaseUrl: chat completions needs it (see Describe).");
        return $"{request.BaseUrl.TrimEnd('/')}/chat/completions";
    }

    internal static JObject BuildRequestBody(LlmRequest request, bool stream = false)
    {
        var messages = new JArray();

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            messages.Add(new JObject { ["role"] = "system", ["content"] = request.SystemPrompt });

        // Same window the Gemini service applies and the step's trace log shows: sending the raw
        // history ignored UseSlidingWindow entirely, so long tool loops grew the prompt without bound.
        var conversationMessages = request.Conversation.GetMessagesForRequest(
            maxTokens: request.SlidingWindowMaxTokens,
            useSlidingWindow: request.UseSlidingWindow);

        foreach (var msg in conversationMessages)
            messages.Add(msg.ToJObject());

        var body = new JObject
        {
            ["model"]    = request.Model,
            ["messages"] = messages
        };

        if (request.Temperature.HasValue) body["temperature"] = request.Temperature.Value;
        if (request.MaxTokens.HasValue)
        {
            // Same model-name guess as the Responses service (OpenAIReasoningModels): this one missed o4, gpt-6 and
            // any o-series name with a prefix (openai/o3 on OpenRouter), which then got max_tokens and a 400.
            var useMaxCompletion = request.UseMaxCompletionTokens || OpenAIReasoningModels.LooksLikeReasoningModel(request.Model);

            body[useMaxCompletion ? "max_completion_tokens" : "max_tokens"] = request.MaxTokens.Value;
        }
        if (request.TopP.HasValue)        body["top_p"]       = request.TopP.Value;
        if (request.User != null)         body["user"]        = request.User;

        if (request.Stop?.Count > 0)
            body["stop"] = new JArray(request.Stop);

        if (request.ResponseFormat is { Type: ResponseFormatType.JsonObject, JsonSchema: null })
        {
            body["response_format"] = new JObject { ["type"] = "json_object" };
        }
        else if (request.ResponseFormat is { Type: ResponseFormatType.JsonObject, JsonSchema: { } jsonSchema })
        {
            var (schema, strict) = StrictJsonSchema.For(jsonSchema);
            body["response_format"] = new JObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JObject
                {
                    ["name"]   = "custom_schema",
                    ["strict"] = strict,
                    ["schema"] = schema
                }
            };
        }

        if (request.Tools?.Count > 0)
            body["tools"] = new JArray(request.Tools.Select(t => t.ToJObject()));

        // Custom parameters: no AsyncLocal, no pipeline policy, no re-serialization.
        // Any vendor-specific field (thinking, provider, etc.) goes straight in here.
        // The framework's facade keys (Temperature, JsonSupport, ...) live in the same
        // JObject as the provider options (LlmInferenceSettings) but are already translated above
        // into their OpenAI fields (or do not apply to the protocol), so they are excluded
        // here so they are not forwarded raw - some endpoints (OpenRouter, Gemini compat)
        // reject them with a 400 because they do not recognise them.
        foreach (var prop in request.Options.Properties())
            if (!FrameworkFacadeOptionKeys.Contains(prop.Name))
                body[prop.Name] = prop.Value.DeepClone();

        if (stream)
        {
            body["stream"] = true;
            // OpenAI-compatible endpoints (Ollama included) only send the `usage` block
            // when streaming if it is asked for explicitly. Without this, total_tokens never
            // arrives and TokensUsed stays at 0.
            body["stream_options"] = new JObject { ["include_usage"] = true };
        }

        return body;
    }

    // -------------------------------------------------------------------------
    // InvokeAsync
    // -------------------------------------------------------------------------

    /// <summary>
    /// Sends the request, retrying transient failures with exponential backoff.
    /// </summary>
    /// <remarks>
    /// The retry lives here because this service converts transport failures into a failed
    /// <see cref="LlmResult"/> instead of letting them surface as exceptions, so an
    /// exception-driven policy would never see them.
    /// Each attempt has its own deadline (<see cref="RequestTimeoutOf"/>), linked to the caller's token: an attempt
    /// that outlives it is a retriable <see cref="TimeoutException"/> naming the setting, while a cancellation by the
    /// caller still propagates as an <see cref="OperationCanceledException"/>.
    /// </remarks>
    public async Task<LlmResult> InvokeAsync(
        LlmRequest request,
        CancellationToken cancellationToken = default)
    {
        var (maxAttempts, initialDelay, maxDelay) = RetrySettingsOf(request);
        var delay = initialDelay;
        var requestTimeout = RequestTimeoutOf(request);
        var gate = GateOf(request);
        LlmResult result;

        for (var attempt = 1; ; attempt++)
        {
            var info = new AttemptInfo();
            // The slot covers the attempt, not the retry wait: sleeping on a Retry-After must not hold a place that
            // another call could use once the shared pause is over. Queueing is outside the attempt's own deadline.
            using (await EnterGateAsync(gate, request, cancellationToken))
                result = await InvokeAttemptAsync(request, info, requestTimeout, cancellationToken);
            if (!result.IsSuccess) ReportThrottle(gate, info.StatusCode, info.RetryAfter, maxDelay);

            if (result.IsSuccess || !result.IsRetriable || attempt >= maxAttempts)
            {
                if (!result.IsSuccess && result.IsRetriable && attempt >= maxAttempts)
                {
                    _logger.LogError(
                        "Giving up after {Attempts} attempts for model {Model}.",
                        attempt, request.Model);
                }

                return result;
            }

            var throttled = info.StatusCode is 429 or 503;
            var wait = throttled
                ? ThrottleRetryDelay(attempt, info.RetryAfter, initialDelay, maxDelay)
                : NextRetryDelay(delay, info.RetryAfter, maxDelay);
            // The wait is also the shared pause: calls of the same gate do not go out before this one would retry.
            if (throttled) gate.ReportThrottle(wait);
            _logger.LogWarning(
                "Attempt {Attempt}/{MaxAttempts} failed for model {Model}, retrying in {Delay}ms{RetryAfter}. Reason: {Reason}",
                attempt, maxAttempts, request.Model, wait.TotalMilliseconds,
                info.RetryAfter is { } hinted ? $" (Retry-After {hinted.TotalMilliseconds}ms)" : string.Empty,
                result.Error?.Message);

            await Task.Delay(wait, cancellationToken);
            delay = TimeSpan.FromMilliseconds(
                Math.Min(delay.TotalMilliseconds * 2, maxDelay.TotalMilliseconds));
        }
    }

    /// <summary>
    /// One attempt under its own deadline. Its token is the caller's plus the deadline, so the deadline expiring is told
    /// apart from the caller cancelling by which token fired, whatever exception (or swallowed failure) the transport
    /// turned the cancellation into. A success that raced the deadline is kept.
    /// </summary>
    private async Task<LlmResult> InvokeAttemptAsync(
        LlmRequest request, AttemptInfo info, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        if (timeout is not { } limit)
            return await InvokeOnceAsync(request, info, cancellationToken);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        bool Expired() => deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested;

        LlmResult? result;
        try
        {
            result = await InvokeOnceAsync(request, info, deadline.Token);
        }
        catch (Exception) when (Expired())
        {
            result = null;
        }

        if (result is { IsSuccess: true } || !Expired())
            return result!;

        var ex = new TimeoutException(
            $"The request to model '{request.Model}' got no response within the per-attempt limit of {FormatSeconds(limit)} s " +
            "(RequestTimeoutSeconds); raise it or set 0 to remove it.");
        _logger.LogError(ex, "LLM attempt timed out for model {Model}", request.Model);
        return LlmResult.Failure(ex, isRetriable: true);
    }

    /// <summary>What a single attempt learned beyond its result: the HTTP status and the provider's retry hint, if any.</summary>
    internal sealed class AttemptInfo
    {
        public TimeSpan? RetryAfter { get; set; }
        public int StatusCode { get; set; }
    }

    /// <summary>Retry settings of a call: the request's options when present, else the service's policy.</summary>
    internal (int MaxAttempts, TimeSpan InitialDelay, TimeSpan MaxDelay) RetrySettingsOf(LlmRequest request)
    {
        var attempts = request.GetOption<int?>(RetryMaxAttemptsKey) is { } a && a > 0 ? a : _retryMaxAttempts;
        var initial = request.GetOption<double?>(RetryInitialDelaySecondsKey) is { } i && i > 0
            ? TimeSpan.FromSeconds(i) : _retryInitialDelay;
        var max = request.GetOption<double?>(RetryMaxDelaySecondsKey) is { } m && m > 0
            ? TimeSpan.FromSeconds(m) : _retryMaxDelay;
        return (attempts, initial, max < initial ? initial : max);
    }

    /// <summary>
    /// Wait after a 429/503: the larger of the provider's hint and an exponential backoff with a floor
    /// (<c>initialDelay * 2^(attempt-1)</c>), capped at <paramref name="maxDelay"/>. A token-per-minute quota recovers over a
    /// window of a minute, so three quick retries only burn attempts.
    /// </summary>
    internal static TimeSpan ThrottleRetryDelay(int attempt, TimeSpan? retryAfter, TimeSpan initialDelay, TimeSpan maxDelay)
    {
        var backoffMs = initialDelay.TotalMilliseconds * Math.Pow(2, Math.Max(attempt - 1, 0));
        var wait = TimeSpan.FromMilliseconds(Math.Min(backoffMs, maxDelay.TotalMilliseconds));
        if (retryAfter is { } hint && hint > wait) wait = hint;
        return wait < maxDelay ? wait : maxDelay;
    }

    /// <summary>
    /// Wait before the next attempt: the provider's <c>Retry-After</c> when it sends one (a 429 or 503 usually does),
    /// capped at <paramref name="maxDelay"/>, or the exponential <paramref name="backoff"/> otherwise. Retrying a
    /// rate-limited request before the window the provider asked for only burns another attempt on a second 429.
    /// </summary>
    internal static TimeSpan NextRetryDelay(TimeSpan backoff, TimeSpan? retryAfter, TimeSpan maxDelay) =>
        retryAfter is { } wait && wait > TimeSpan.Zero ? (wait < maxDelay ? wait : maxDelay) : backoff;

    /// <summary>
    /// The response's retry hint: <c>retry-after-ms</c> (Azure OpenAI), else <c>Retry-After</c> in seconds or as an HTTP
    /// date relative to <paramref name="now"/>. Null when there is none or it cannot be read.
    /// </summary>
    internal static TimeSpan? RetryAfterOf(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.Headers.TryGetValues("retry-after-ms", out var values)
            && double.TryParse(values.FirstOrDefault(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms >= 0)
            return TimeSpan.FromMilliseconds(ms);

        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
            return delta;
        if (header?.Date is { } date)
            return date > now ? date - now : TimeSpan.Zero;
        return null;
    }

    internal virtual async Task<LlmResult> InvokeOnceAsync(
        LlmRequest request,
        AttemptInfo info,
        CancellationToken cancellationToken)
    {
        var client   = GetOrCreateClient(request);
        string endpoint;
        JObject body;
        try
        {
            endpoint = GetEndpoint(request);
            body = BuildRequestBody(request);
        }
        catch (NotSupportedException ex)
        {
            // The request itself is unsupported (e.g. a PDF over chat completions): sending it again changes nothing.
            _logger.LogError(ex, "Request not supported by {Provider}", Name);
            return LlmResult.Failure(ex, isRetriable: false);
        }
        catch (InvalidOperationException ex)
        {
            // The provider's configuration cannot address the call (Azure without BaseUrl, deployment or ApiVersion):
            // a failed result like any other provider failure, not an exception, and not worth repeating.
            _logger.LogError(ex, "Request cannot be addressed by {Provider}", Name);
            return LlmResult.Failure(ex, isRetriable: false);
        }

        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("Invoking {Model} ({Provider}) to {Endpoint} with body: {Body}",
                request.Model, Name, endpoint, AttachmentWire.LogSafe(body).ToString(Formatting.Indented));
        }
        else if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Invoking {Model} ({Provider}) to {Endpoint}",
                request.Model, Name, endpoint);
        }

        string rawJson;
        var elapsed = TimeSpan.Zero;
        try
        {
            var httpContent = new StringContent(
                body.ToString(Formatting.None), Encoding.UTF8, "application/json");

            var clock = Stopwatch.StartNew();
            using var httpResponse = await client.PostAsync(endpoint, httpContent, cancellationToken);
            rawJson = await httpResponse.Content.ReadAsStringAsync(cancellationToken);
            elapsed = clock.Elapsed;

            if (!httpResponse.IsSuccessStatusCode)
            {
                var statusCode = (int)httpResponse.StatusCode;
                info.StatusCode = statusCode;
                info.RetryAfter = RetryAfterOf(httpResponse, DateTimeOffset.UtcNow);
                // With the status: the step reads it to keep client errors (401, 400...) out of the circuit breaker.
                var ex = new HttpRequestException($"HTTP {statusCode}: {rawJson}", null, httpResponse.StatusCode);
                _logger.LogError(ex, "API error. Retriable: {Retriable}", IsRetriable(statusCode));
                return LlmResult.Failure(ex, IsRetriable(statusCode));
            }
        }
        // Any cancellation propagates, not only a TaskCanceledException: whether it was the caller or the attempt's
        // deadline is decided by InvokeAttemptAsync from the tokens.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "HTTP request failed");
            return LlmResult.Failure(ex, isRetriable: true);
        }

        JObject root;
        try
        {
            root = JObject.Parse(rawJson);
        }
        catch (Exception ex)
        {
            // A 2xx status does not guarantee a JSON body: rate-limited free-tier models and
            // gateway hiccups can return an HTML page here, and without the body there is no way
            // to tell those apart from a genuine malformed response after the fact.
            _logger.LogError(
                ex,
                "Failed to parse API response JSON for model {Model}. Raw body: {Body}",
                request.Model, Truncate(rawJson, RawBodyLogLimit));
            return LlmResult.Failure(ex, isRetriable: false);
        }

        // A 200 with no usable choices is not a success: providers signal upstream failures and
        // free-tier limits this way, with the reason only present in the body. Returning success
        // here would discard the one piece of evidence about what went wrong.
        if (root["choices"] is not JArray { Count: > 0 })
        {
            var ex = new HttpRequestException(
                $"Response contained no choices. Body: {Truncate(rawJson, RawBodyLogLimit)}");
            _logger.LogError(
                "Response contained no choices for model {Model}. Raw body: {Body}",
                request.Model, Truncate(rawJson, RawBodyLogLimit));
            return LlmResult.Failure(ex, isRetriable: true);
        }

        var choicesRaw = (JArray)root["choices"]!;
        // "as JObject", not a plain indexer: a provider that sends an explicit `"usage": null`
        // (common - some only populate usage on the last streaming chunk, or omit it entirely
        // in error/content-filtered responses) hands back a non-null JValue wrapping JSON null,
        // not a C# null. Indexing into that JValue with usageRaw?["total_tokens"] would then throw
        // "Cannot access child value on Newtonsoft.Json.Linq.JValue" instead of the `?.` short-
        // circuiting - the cast turns anything that isn't really an object into a real C# null.
        var usageRaw   = root["usage"] as JObject;
        var model      = root["model"]?.Value<string>() ?? request.Model;

        var normCtx    = new NormalizationContext(Name, request.Tools?.Select(t => t.Name).ToList());
        var candidates = choicesRaw
            .Select(choice => ProcessChoice(choice, normCtx))
            .ToList();

        if (_logger.IsEnabled(LogLevel.Trace))
            TraceResponse(model, elapsed, choicesRaw, candidates, usageRaw);

        return LlmResult.Success(
            candidates,
            tokensUsed:       usageRaw?["total_tokens"]?.Value<int?>(),
            promptTokens:     usageRaw?["prompt_tokens"]?.Value<int?>(),
            completionTokens: usageRaw?["completion_tokens"]?.Value<int?>(),
            model:            model,
            nativeResponse:   root,
            reasoningTokens:  ReasoningTokensOf(usageRaw),
            cachedPromptTokens: CachedTokensOf(usageRaw));
    }

    /// <summary>
    /// Processes one choice of the response JSON's <c>choices</c> array.
    /// Single data source: the raw JSON, never mixed with SDK types.
    /// </summary>
    internal LlmResponse ProcessChoice(JToken choiceToken, NormalizationContext normCtx)
    {
        var index     = choiceToken["index"]?.Value<int>() ?? 0;
        // "as JObject": see the comment on usageRaw above - a choice with an explicit
        // `"message": null` (a content-filtered choice, some error responses) must not crash
        // when message?["content"] indexes into it.
        var message   = choiceToken["message"] as JObject;
        var finishStr = choiceToken["finish_reason"]?.Value<string>() ?? string.Empty;

        var content      = message?["content"]?.Value<string>() ?? string.Empty;
        var reasoning    = (message?["reasoning_content"] ?? message?["reasoning"])?.Value<string>();
        var toolCallsRaw = message?["tool_calls"] as JArray;

        (var finishReason, var rawFinishReason) = FinishReasonExtensions.Parse(finishStr);

        var response = new LlmResponse
        {
            Index     = index,
            Content   = content,
            Reasoning = reasoning,
            ToolCalls = toolCallsRaw?.Select(t => t.ToFrameworkToolCall()).ToList()
        };

        // Phase 1: reasoning extraction (<think> tags, etc.)
        response = OpenAiPluginRegistry.ApplyExtractors(response);

        // Phase 2: normalization (XML tool calls, formats, etc.)
        response = OpenAiPluginRegistry.ApplyNormalizers(response, normCtx);

        // FinishReason is assigned once, here, with no intermediate copies
        return new LlmResponse
        {
            Index           = response.Index,
            Content         = response.Content,
            Reasoning       = response.Reasoning,
            ToolCalls       = response.ToolCalls,
            FinishReason    = finishReason,
            RawFinishReason = rawFinishReason
        };
    }

    // -------------------------------------------------------------------------
    // InvokeStreamingAsync
    // -------------------------------------------------------------------------

    /// <summary>
    /// <see cref="LlmStreamChunk.RawFinishReason"/> of a choice the provider never closed: the stream ended (end of the
    /// body, <c>[DONE]</c> with no final chunk, a read error) before its <c>finish_reason</c>. It comes with
    /// <see cref="FinishReason.Other"/>, so the answer is not taken for a normal <c>Stop</c>.
    /// </summary>
    public const string StreamClosedWithoutFinishReason = "stream_closed_without_finish_reason";

    /// <inheritdoc />
    public virtual async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Without Trace nothing is accumulated or formatted: the chunks pass straight through.
        if (!_logger.IsEnabled(LogLevel.Trace))
        {
            await foreach (var passthrough in InvokeStreamingCoreAsync(request, null, cancellationToken))
                yield return passthrough;
            yield break;
        }

        var trace = new StreamTrace();
        try
        {
            await foreach (var chunk in InvokeStreamingCoreAsync(request, trace, cancellationToken))
            {
                trace.Observe(chunk);
                yield return chunk;
            }
        }
        finally
        {
            // In a finally so a stream that fails or is abandoned halfway still leaves what it received.
            LogStreamTrace(request.Model, trace);
        }
    }

   private async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingCoreAsync(
    LlmRequest request,
    StreamTrace? trace,
    [EnumeratorCancellation] CancellationToken cancellationToken)
{
    // The slot is held for the whole stream (it is the call in flight until the last chunk) and released by the
    // iterator's disposal, so a caller that abandons or fails halfway does not leak it.
    var gate = GateOf(request);
    using var slot = await EnterGateAsync(gate, request, cancellationToken);

    var client   = GetOrCreateClient(request);
    var endpoint = GetEndpoint(request);
    var body     = BuildRequestBody(request, stream: true);

    if (trace != null)
    {
        _logger.LogTrace("Invoking {Model} ({Provider}) to {Endpoint} (streaming) with body: {Body}",
            request.Model, Name, endpoint, AttachmentWire.LogSafe(body).ToString(Formatting.Indented));
    }
    else if (_logger.IsEnabled(LogLevel.Information))
    {
        _logger.LogInformation("Invoking {Model} ({Provider}) to {Endpoint} (streaming)", request.Model, Name, endpoint);
    }

    var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
    {
        Content = new StringContent(
            body.ToString(Formatting.None), Encoding.UTF8, "application/json")
    };

    // Inactivity limit: armed while waiting for the response, its body and each line, disarmed while the caller
    // processes what was yielded, so only the provider's silence counts. The no-progress limit is armed with it for each
    // line but restarts only with a useful chunk. The token is the caller's plus the limits; which one fired tells a
    // stalled stream (TimeoutException, retriable upstream) from a cancellation by the caller (see StreamWatchdog).
    using var watch = new StreamWatchdog(
        StreamingInactivityTimeoutOf(request), StreamingNoProgressTimeoutOf(request), _logger, request.Model, cancellationToken);

    HttpResponseMessage httpResponse;
    watch.ArmInactivity();
    try
    {
        httpResponse = await client.SendAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, watch.Token);
    }
    catch (Exception) when (watch.Stalled)
    {
        throw watch.StalledError("before the response headers arrived");
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        _logger.LogError(ex, "Streaming HTTP request failed");
        throw;
    }
    finally
    {
        watch.Disarm();
    }

    trace?.MarkHeaders();
    watch.HeadersReceived((int)httpResponse.StatusCode);

    // Disposed with the iterator, like the stream read from it: only the stream was, so the response was left to the GC.
    using var response = httpResponse;

    if (!httpResponse.IsSuccessStatusCode)
    {
        ReportThrottle(gate, (int)httpResponse.StatusCode, RetryAfterOf(httpResponse, DateTimeOffset.UtcNow), RetrySettingsOf(request).MaxDelay);
        var errBody = await ReadErrorBodyAsync(httpResponse, watch);
        watch.Outcome = $"failed with HTTP {(int)httpResponse.StatusCode}";
        _logger.LogError("Streaming API error {Status}: {Body}",
            (int)httpResponse.StatusCode, errBody);
        throw new HttpRequestException(
            $"Provider returned HTTP {(int)httpResponse.StatusCode}: {errBody}",
            null,
            httpResponse.StatusCode);
    }

    // One extraction context per choiceIndex, so choices do not share one
    var extractorContexts = new Dictionary<int, TagExtractionContext>();

    TagExtractionContext GetExtractorCtx(int idx)
    {
        if (!extractorContexts.TryGetValue(idx, out var ctx))
            extractorContexts[idx] = ctx = new TagExtractionContext();
        return ctx;
    }

    // Buffer for tool calls embedded in content (JSON-in-content, e.g. Nemotron; GLM and XML notations from their tag on)
    var embeddedToolCallBuffers = new Dictionary<int, StringBuilder>();

    // Tools offered and the normalization context: the same normalizers as the non-streaming path run when a choice closes.
    var offeredTools  = request.Tools?.Select(t => t.Name).ToList() ?? [];
    var streamNormCtx = new NormalizationContext(Name, offeredTools);

    // Per choice, the text already yielded: the normalizers see it plus what is still buffered.
    var streamedText = new Dictionary<int, StringBuilder>();

    string? Streamed(int idx, string? text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            if (!streamedText.TryGetValue(idx, out var sb))
                streamedText[idx] = sb = new StringBuilder();
            sb.Append(text);
        }

        return string.IsNullOrEmpty(text) ? null : text;
    }

    // Per-choice prefix not yet decided: a '[' (plus whitespace) that may open an array of
    // tool calls or be plain text ("[V] ...", "[link](...)"). The next chunk decides.
    var undecidedPrefixBuffers = new Dictionary<int, string>();

    // Choices that have already yielded text: per choice, because one choice's text says nothing about
    // another's prefix (with n>1, one choice can start with text and another with a tool call).
    var textYieldedChoices   = new HashSet<int>();
    bool hasYieldedToolCalls = false;

    // Choices closed by their finish_reason; those still open when the stream ends are closed afterwards.
    var finishedChoices = new HashSet<int>();

    // Accumulated name and arguments of the native tool calls, by choice and index. The provider
    // forwards them as they arrive and the consumer assembles them; this only serves to warn about those
    // left with truncated arguments if the stream closes without a finish_reason.
    var nativeToolCalls = new Dictionary<int, Dictionary<int, (string? Name, StringBuilder Args)>>();

    // Decides where content already stripped of <think> goes: returns the text to yield now
    // (including the held prefix, in order) or null if it is held. With endOfStream,
    // an undecided prefix is resolved as text so no content is lost.
    string? RouteContent(int idx, string content, bool endOfStream)
    {
        if (embeddedToolCallBuffers.TryGetValue(idx, out var tcBuf))
        {
            // Already buffering for this choice - keep accumulating
            tcBuf.Append(content);
            return null;
        }

        if (offeredTools.Count == 0 && textYieldedChoices.Contains(idx) && !undecidedPrefixBuffers.ContainsKey(idx))
            return Streamed(idx, content);

        var candidate = undecidedPrefixBuffers.Remove(idx, out var pending) ? pending + content : content;

        // Decided on the accumulated prefix, not on the single chunk (RF-111)
        if (!textYieldedChoices.Contains(idx))
        {
            switch (ClassifyContentPrefix(candidate))
            {
                case ContentPrefixKind.ToolCall:
                    embeddedToolCallBuffers[idx] = new StringBuilder(candidate);
                    return null;
                case ContentPrefixKind.Undecided when !endOfStream:
                    undecidedPrefixBuffers[idx] = candidate;
                    return null;
            }
        }

        if (offeredTools.Count == 0 || endOfStream)
            return Streamed(idx, candidate);

        // With tools offered, a GLM or XML call may start anywhere in the text: the text before it streams, the call
        // and what follows it are buffered until the choice closes, and a tag still being written is held until the
        // next chunk says whether it names a tool. Trailing whitespace waits too, as the non-streaming path trims the
        // text around a call it removes.
        var (start, kind) = FindToolCallMarkup(candidate, offeredTools);
        var before = kind == ContentPrefixKind.Text ? candidate : candidate[..start];
        var text   = before.TrimEnd();
        var rest   = candidate[text.Length..];
        if (kind == ContentPrefixKind.ToolCall)
            embeddedToolCallBuffers[idx] = new StringBuilder(rest);
        else if (rest.Length > 0)
            undecidedPrefixBuffers[idx] = rest;

        return Streamed(idx, text);
    }

    // Stream token accumulator. The `usage` block may arrive in the finish_reason
    // chunk or, with providers such as Ollama, in a separate final chunk with
    // `choices: []` (which would be dropped further down). That is why it is read before the `continue`.
    int? totalTokens = null;
    // Prompt/completion split of the `usage` block. Needed to detect context
    // truncation: when the prompt reaches the window cap (e.g. 32768 in Ollama),
    // prompt_tokens sticks at the cap and completion_tokens stays at ~0.
    int? promptTokens = null;
    int? completionTokens = null;
    // reasoning_tokens of completion_tokens_details, when the provider reports it.
    int? reasoningTokens = null;
    // cached_tokens of prompt_tokens_details (prompt cache hits), when the provider reports it.
    int? cachedPromptTokens = null;
    // True once a chunk with the token count has been yielded, so it is not yielded again
    // when the `usage` block arrives in the same chunk as the finish_reason.
    bool tokensReported = false;

    // Closes a choice: flushes the <think> PendingBuffer, resolves the held prefix, drains the
    // embedded tool-call buffer and yields the final chunk. Used by its finish_reason and, with
    // streamClosed, by the end of a stream without finish_reason; in that case an embedded tool call with
    // truncated JSON is dropped with a warning instead of going out as text (it is not an answer, it is a
    // half-written call), and native tool calls left with truncated arguments are warned about.
    IEnumerable<LlmStreamChunk> CloseChoice(
        int idx, FinishReason finishReason, string? rawFinishReason, bool streamClosed)
    {
        // Flush the PendingBuffer before closing, so the final content is not lost
        var flushed = OpenAiPluginRegistry.FlushStream(GetExtractorCtx(idx));

        if (flushed.HasReasoning)
        {
            trace?.ThinkReasoning.Append(flushed.Reasoning);
            yield return new LlmStreamChunk
            {
                ChoiceIndex = idx,
                Delta       = flushed.Reasoning,
                IsThinking  = true
            };
        }

        // An undecided prefix is resolved here even when the flush is empty
        if (flushed.HasContent || undecidedPrefixBuffers.ContainsKey(idx))
        {
            var text = RouteContent(idx, flushed.Content, endOfStream: true);
            if (!string.IsNullOrEmpty(text))
            {
                textYieldedChoices.Add(idx);
                yield return new LlmStreamChunk
                {
                    ChoiceIndex = idx,
                    Delta       = text,
                    IsThinking  = false
                };
            }
        }

        // ── Normalize the choice and drain the buffer of tool calls embedded in content (RF-111) ─────────
        // The registered normalizers (the XML/GLM/JSON tool-call one first) see what the non-streaming path would:
        // the text already yielded plus what is buffered. Only text that was not yielded yet can still change.
        var bufferedContent = embeddedToolCallBuffers.Remove(idx, out var embeddedBuf) ? embeddedBuf.ToString() : string.Empty;
        var alreadyStreamed = streamedText.TryGetValue(idx, out var streamedSb) ? streamedSb.ToString() : string.Empty;
        List<ToolCall> embeddedCalls = [];
        var remainingText = bufferedContent;
        if (!nativeToolCalls.ContainsKey(idx))
        {
            var full       = alreadyStreamed + bufferedContent;
            var normalized = OpenAiPluginRegistry.ApplyNormalizers(new LlmResponse { Index = idx, Content = full }, streamNormCtx);
            embeddedCalls  = normalized.ToolCalls ?? [];
            if (!string.Equals(normalized.Content, full, StringComparison.Ordinal))
            {
                if (normalized.Content.StartsWith(alreadyStreamed, StringComparison.Ordinal))
                    remainingText = normalized.Content[alreadyStreamed.Length..];
                else if (normalized.Content.StartsWith(alreadyStreamed.TrimStart(), StringComparison.Ordinal))
                    remainingText = normalized.Content[alreadyStreamed.TrimStart().Length..];
                else if (_logger.IsEnabled(LogLevel.Warning))
                    _logger.LogWarning(
                        "A response normalizer changed text of choice {Choice} from model {Model} that had already been streamed: " +
                        "the streamed text stays as it was sent.",
                        idx, request.Model);
            }
        }

        if (embeddedCalls.Count > 0)
        {
            if (remainingText.Length > 0)
            {
                textYieldedChoices.Add(idx);
                Streamed(idx, remainingText);
                yield return new LlmStreamChunk
                {
                    ChoiceIndex = idx,
                    Delta       = remainingText,
                    IsThinking  = false
                };
            }

            hasYieldedToolCalls = true;
            yield return new LlmStreamChunk
            {
                ChoiceIndex     = idx,
                Delta           = string.Empty,
                ToolCallUpdates = [.. embeddedCalls.Select((tc, i) => new ToolCallUpdate
                {
                    Index                   = i,
                    ToolCallId              = tc.Id,
                    FunctionName            = tc.Name,
                    FunctionArgumentsUpdate = tc.Arguments
                })]
            };
        }
        else if (bufferedContent.Length > 0)
        {
            if (streamClosed && offeredTools.Count > 0 && IsIncompleteToolCall(bufferedContent))
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                    _logger.LogWarning(
                        "The stream from model {Model} ended in the middle of an embedded tool call of choice {Choice}: " +
                        "its JSON is incomplete, so it was discarded instead of guessed. Content: {Content}",
                        request.Model, idx, Truncate(bufferedContent, RawBodyLogLimit));
            }
            else
            {
                // Not tool calls - yield as text (fallback)
                if (remainingText.Length > 0)
                {
                    textYieldedChoices.Add(idx);
                    Streamed(idx, remainingText);
                    yield return new LlmStreamChunk
                    {
                        ChoiceIndex = idx,
                        Delta       = remainingText,
                        IsThinking  = false
                    };
                }
            }
        }

        if (streamClosed && nativeToolCalls.TryGetValue(idx, out var calls))
        {
            foreach (var (callIndex, (name, args)) in calls)
            {
                if (args.Length > 0 && IsIncompleteToolCall(args.ToString()) && _logger.IsEnabled(LogLevel.Warning))
                    _logger.LogWarning(
                        "The stream from model {Model} ended while the arguments of tool call {CallIndex} ('{Tool}') of " +
                        "choice {Choice} were incomplete: the step receives them cut, as they arrived. " +
                        "Arguments: {Arguments}",
                        request.Model, callIndex, name, idx, Truncate(args.ToString(), RawBodyLogLimit));
            }
        }

        yield return new LlmStreamChunk
        {
            ChoiceIndex     = idx,
            Delta           = string.Empty,
            IsComplete      = true,
            FinishReason    = finishReason,
            RawFinishReason = rawFinishReason,
            // Uses the stream's accumulated count: the `usage` block may come in the same chunk as the
            // finish_reason (some providers) or have been read in an earlier chunk.
            TokensUsed       = totalTokens,
            PromptTokens     = promptTokens,
            CompletionTokens = completionTokens,
            ReasoningTokens  = reasoningTokens,
            CachedPromptTokens = cachedPromptTokens
        };
        if (totalTokens.HasValue) tokensReported = true;
    }

    using var stream = await OpenBodyAsync(httpResponse, watch);
    using var reader = new StreamReader(stream, Encoding.UTF8);

    while (!cancellationToken.IsCancellationRequested)
    {
        string? line;
        // Any line counts as activity, blank keep-alives and SSE comments included; only a useful chunk counts as progress.
        watch.ArmLine();
        try
        {
            line = await reader.ReadLineAsync(watch.Token);
            if (line == null) break;
        }
        catch (Exception) when (watch.Stalled)
        {
            throw watch.StalledError("while waiting for the next chunk");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error reading SSE stream");
            watch.Outcome = "ended by a read error";
            break;
        }
        finally
        {
            watch.Disarm();
        }
        watch.LineRead();

        // Lenient SSE parsing: accepts "data:" with or without a space after the colon
        if (string.IsNullOrEmpty(line) || !line.StartsWith("data:"))
            continue;

        var data = line["data:".Length..].TrimStart();
        if (data == "[DONE]") { watch.Progress(); break; }

        JObject chunk;
        try { chunk = JObject.Parse(data); }
        catch (JsonException ex)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning(ex, "Skipping a stream line from model {Model} that is not JSON: {Line}",
                    request.Model, Truncate(data, RawBodyLogLimit));
            continue;
        }

        // A provider error in the middle of a 200 stream arrives as `data: {"error":{...}}`. Without
        // choices it used to be dropped below and the call ended as an empty or truncated success.
        if (chunk["error"] is JObject streamError)
        {
            var errorMessage = streamError["message"]?.Value<string>() ?? streamError.ToString(Formatting.None);
            _logger.LogError("Stream error from model {Model}: {Error}", request.Model, errorMessage);
            throw new HttpRequestException($"Provider stream error: {errorMessage}");
        }

        // The `usage` block may come in any chunk (including the final one with
        // empty choices). Read it here, before chunks without choices are dropped.
        // "as JObject": with stream_options.include_usage (set below in BuildRequestBody), OpenAI
        // sends an explicit `"usage": null` on every chunk except the last - indexing into that
        // JValue directly throws "Cannot access child value on Newtonsoft.Json.Linq.JValue".
        var usage = chunk["usage"] as JObject;
        if (IsChatCompletionsProgress(chunk, usage)) watch.Progress();
        if (trace != null)
        {
            trace.SseChunks++;
            if (usage != null) trace.Usage = usage;
        }
        var usageReasoning = ReasoningTokensOf(usage);
        if (usageReasoning.HasValue) reasoningTokens = usageReasoning.Value;
        var usageCached = CachedTokensOf(usage);
        if (usageCached.HasValue) cachedPromptTokens = usageCached.Value;
        var usageTokens = usage?["total_tokens"]?.Value<int?>();
        if (usageTokens.HasValue) totalTokens = usageTokens.Value;
        var usagePrompt = usage?["prompt_tokens"]?.Value<int?>();
        if (usagePrompt.HasValue) promptTokens = usagePrompt.Value;
        var usageCompletion = usage?["completion_tokens"]?.Value<int?>();
        if (usageCompletion.HasValue) completionTokens = usageCompletion.Value;

        if (chunk["choices"] is not JArray choices || choices.Count == 0)
            continue;

        foreach (var choice in choices)
        {
            var choiceIndex = choice["index"]?.Value<int>() ?? 0;
            // "as JObject": the final delta of a choice (once finish_reason is set) commonly
            // arrives as `"delta": {}` but some providers send `"delta": null` instead - same
            // JValue-indexing crash as usage/message above.
            var delta       = choice["delta"] as JObject;
            var extractCtx  = GetExtractorCtx(choiceIndex);

            // ── Native reasoning (DeepSeek, etc.) ────────────────────────────
            // Yielded directly. When there is native reasoning, the tag extractor
            // is bypassed for this same chunk's content
            // to avoid duplicates.
            var reasoningDelta  = (delta?["reasoning_content"] ?? delta?["reasoning"])
                ?.Value<string>();
            var hasNativeReasoning = !string.IsNullOrEmpty(reasoningDelta);

            if (hasNativeReasoning)
            {
                trace?.NativeReasoning.Append(reasoningDelta);
                yield return new LlmStreamChunk
                {
                    ChoiceIndex = choiceIndex,
                    Delta       = reasoningDelta!,
                    IsThinking  = true
                };
            }

            // ── Content with <think> extraction ────────────────────────────
            var textDelta = delta?["content"]?.Value<string>();
            if (!string.IsNullOrEmpty(textDelta))
            {
                if (hasNativeReasoning)
                {
                    // The provider already split the reasoning - the clean content skips the <think> extractor
                    // but is routed like any other, so a held prefix is neither lost nor reordered and a tool
                    // call written in it is still recognised
                    var nativeText = RouteContent(choiceIndex, textDelta, endOfStream: false);
                    if (nativeText != null)
                    {
                        textYieldedChoices.Add(choiceIndex);
                        yield return new LlmStreamChunk
                        {
                            ChoiceIndex = choiceIndex,
                            Delta       = nativeText,
                            IsThinking  = false
                        };
                    }
                }
                else
                {
                    // Extract <think> from the content
                    var result = OpenAiPluginRegistry.ProcessStreamChunk(textDelta, extractCtx);

                    if (result.HasReasoning)
                    {
                        trace?.ThinkReasoning.Append(result.Reasoning);
                        yield return new LlmStreamChunk
                        {
                            ChoiceIndex = choiceIndex,
                            Delta       = result.Reasoning,
                            IsThinking  = true
                        };
                    }

                    if (result.HasContent)
                    {
                        // If no text has been yielded yet and the content looks like tool-call
                        // JSON (Nemotron, Llama, etc.), buffer it instead of
                        // yielding it - it is resolved when finish_reason arrives (RF-111).
                        var text = RouteContent(choiceIndex, result.Content, endOfStream: false);
                        if (text != null)
                        {
                            textYieldedChoices.Add(choiceIndex);
                            yield return new LlmStreamChunk
                            {
                                ChoiceIndex = choiceIndex,
                                Delta       = text,
                                IsThinking  = false
                            };
                        }
                    }
                }
            }

            // ── Tool call deltas ──────────────────────────────────────────────
            if (delta?["tool_calls"] is JArray toolUpdates && toolUpdates.Count > 0)
            {
                List<ToolCallUpdate> updates = [.. toolUpdates.Select(t => t.ToFrameworkToolCallUpdate())];

                if (!nativeToolCalls.TryGetValue(choiceIndex, out var calls))
                    nativeToolCalls[choiceIndex] = calls = [];
                foreach (var update in updates)
                {
                    var call = calls.TryGetValue(update.Index, out var known) ? known : (null, new StringBuilder());
                    if (update.FunctionName != null) call.Name = update.FunctionName;
                    call.Args.Append(update.FunctionArgumentsUpdate);
                    calls[update.Index] = call;
                }

                hasYieldedToolCalls = true;
                yield return new LlmStreamChunk
                {
                    ChoiceIndex     = choiceIndex,
                    Delta           = string.Empty,
                    ToolCallUpdates = updates
                };
            }

            // ── Finish ────────────────────────────────────────────────────────
            var finishStr = choice["finish_reason"]?.Value<string>();
            if (!string.IsNullOrEmpty(finishStr))
            {
                finishedChoices.Add(choiceIndex);
                (var finishReason, var rawFinishReason) = ParseFinishReasonSafe(finishStr);
                foreach (var closing in CloseChoice(choiceIndex, finishReason, rawFinishReason, streamClosed: false))
                    yield return closing;
            }
        }
    }

    // A cancellation by the caller flushes nothing: it is still a cancellation, not an end of stream.
    cancellationToken.ThrowIfCancellationRequested();
    watch.Outcome ??= "completed";

    // Stream closed (EOF, [DONE] with no final chunk, or a read error) with choices lacking a finish_reason:
    // they are closed as their finish_reason would close them so nothing held is lost (text of a half-open tag,
    // undecided prefix, embedded tool call), but with FinishReason.Other, because the ending is abnormal.
    foreach (var idx in extractorContexts.Keys.Where(k => !finishedChoices.Contains(k)).Order().ToList())
    {
        if (_logger.IsEnabled(LogLevel.Warning))
            _logger.LogWarning(
                "The stream from model {Model} closed without a finish_reason for choice {Choice}: what it held is " +
                "flushed and the choice ends with FinishReason.Other ('{RawFinishReason}').",
                request.Model, idx, StreamClosedWithoutFinishReason);

        foreach (var closing in CloseChoice(idx, FinishReason.Other, StreamClosedWithoutFinishReason, streamClosed: true))
            yield return closing;
    }

    // Ollama (and others) send the `usage` block in a final chunk with `choices: []`,
    // after the finish_reason chunk. In that case the tokens have not been reported
    // yet: a closing chunk that only carries the count is yielded.
    if (totalTokens.HasValue && !tokensReported)
    {
        yield return new LlmStreamChunk
        {
            ChoiceIndex      = 0,
            Delta            = string.Empty,
            IsComplete       = true,
            TokensUsed       = totalTokens.Value,
            PromptTokens     = promptTokens,
            CompletionTokens = completionTokens,
            ReasoningTokens  = reasoningTokens,
            CachedPromptTokens = cachedPromptTokens
        };
    }

    // Context truncation detector: if the model produced neither text nor tool calls but did
    // consume prompt and the output was ~0, the prompt most likely filled the context
    // window (e.g. Ollama's 32768 cap over /v1) leaving no room to generate.
    // Ollama's front-truncation also drops the system prompt and the oldest messages.
    if (textYieldedChoices.Count == 0 && !hasYieldedToolCalls)
    {
        if ((completionTokens ?? 0) <= 1 && (promptTokens ?? 0) > 0 && _logger.IsEnabled(LogLevel.Warning))
            _logger.LogWarning(
                "Empty completion for model {Model}: prompt_tokens={Prompt}, completion_tokens={Completion}, total={Total}. " +
                "Possible CONTEXT TRUNCATION: the prompt filled the window (the provider's cap) and left no room to generate; " +
                "the system prompt and the oldest messages may have been dropped.",
                request.Model, promptTokens, completionTokens, totalTokens);
        else if (_logger.IsEnabled(LogLevel.Warning))
            _logger.LogWarning(
                "Streaming completed without yielding any text content for model {Model} (prompt_tokens={Prompt}, completion_tokens={Completion})",
                request.Model, promptTokens, completionTokens);
    }
}

    /// <summary>
    /// Whether a chat-completions chunk shows progress: a content, reasoning or tool-call delta, a finish_reason, or the
    /// usage block of the final chunk. A role-only or empty delta does not (a gateway can send those as keep-alives).
    /// </summary>
    internal static bool IsChatCompletionsProgress(JObject chunk, JObject? usage)
    {
        if (usage != null) return true;
        if (chunk["choices"] is not JArray choices) return false;
        foreach (var choice in choices)
        {
            if (!string.IsNullOrEmpty(choice["finish_reason"]?.Value<string>())) return true;
            if (choice["delta"] is not JObject delta) continue;
            if (!string.IsNullOrEmpty(delta["content"]?.Value<string>())
                || !string.IsNullOrEmpty((delta["reasoning_content"] ?? delta["reasoning"])?.Value<string>())
                || delta["tool_calls"] is JArray { Count: > 0 })
                return true;
        }
        return false;
    }

    /// <summary>
    /// The error body of a non-2xx streamed answer, under the inactivity limit: a body that never ends is cut, and the
    /// call fails with its status (so the retry decision stays the status's) and a note instead of hanging.
    /// </summary>
    internal static async Task<string> ReadErrorBodyAsync(HttpResponseMessage response, StreamWatchdog watch)
    {
        watch.ArmInactivity();
        try
        {
            return await response.Content.ReadAsStringAsync(watch.Token);
        }
        catch (Exception) when (watch.Stalled)
        {
            return $"(the error body did not arrive within {FormatSeconds(watch.InactivityLimit!.Value)} s: StreamingInactivityTimeoutSeconds)";
        }
        finally
        {
            watch.Disarm();
        }
    }

    /// <summary>The body of a streamed answer, opened under the inactivity limit.</summary>
    internal static async Task<Stream> OpenBodyAsync(HttpResponseMessage response, StreamWatchdog watch)
    {
        watch.ArmInactivity();
        try
        {
            return await response.Content.ReadAsStreamAsync(watch.Token);
        }
        catch (Exception) when (watch.Stalled)
        {
            throw watch.StalledError("while opening the response body");
        }
        finally
        {
            watch.Disarm();
        }
    }

    // -------------------------------------------------------------------------
    // Trace
    // -------------------------------------------------------------------------

    /// <summary><c>usage.completion_tokens_details.reasoning_tokens</c>, or null when the provider does not send it.</summary>
    internal static int? ReasoningTokensOf(JObject? usage) =>
        (usage?["completion_tokens_details"] as JObject)?["reasoning_tokens"]?.Value<int?>();

    /// <summary><c>usage.prompt_tokens_details.cached_tokens</c>, or null when the provider does not send it.</summary>
    internal static int? CachedTokensOf(JObject? usage) =>
        (usage?["prompt_tokens_details"] as JObject)?["cached_tokens"]?.Value<int?>();

    /// <summary>
    /// What a streamed call received, accumulated only while Trace is enabled. It never holds the request
    /// headers or the API key: only the model's output and the timings of the stream.
    /// </summary>
    private sealed class StreamTrace
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly SortedDictionary<string, (string? Name, StringBuilder Args)> _toolCalls = [];

        public TimeSpan? HeadersAt { get; private set; }
        public TimeSpan? FirstDeltaAt { get; private set; }
        public TimeSpan? LastDeltaAt { get; private set; }
        public int Deltas { get; private set; }
        public int SseChunks { get; set; }
        public JObject? Usage { get; set; }
        public string? FinishReason { get; private set; }
        public StringBuilder Content { get; } = new();
        public StringBuilder NativeReasoning { get; } = new();
        public StringBuilder ThinkReasoning { get; } = new();
        public TimeSpan Elapsed => _clock.Elapsed;
        public IEnumerable<string> ToolCalls =>
            _toolCalls.Select(kv => $"{kv.Value.Name}({kv.Value.Args})");

        public void MarkHeaders() => HeadersAt = _clock.Elapsed;

        public void Observe(LlmStreamChunk chunk)
        {
            var hasDelta = chunk.Delta.Length > 0 || chunk.ToolCallUpdates is { Count: > 0 };
            if (hasDelta)
            {
                var now = _clock.Elapsed;
                FirstDeltaAt ??= now;
                LastDeltaAt = now;
                Deltas++;
            }

            if (!chunk.IsThinking) Content.Append(chunk.Delta);

            if (chunk.ToolCallUpdates != null)
            {
                foreach (var update in chunk.ToolCallUpdates)
                {
                    var key = $"{chunk.ChoiceIndex}.{update.Index}";
                    var call = _toolCalls.TryGetValue(key, out var known) ? known : (null, new StringBuilder());
                    if (update.FunctionName != null) call.Name = update.FunctionName;
                    call.Args.Append(update.FunctionArgumentsUpdate);
                    _toolCalls[key] = call;
                }
            }

            if (chunk.IsComplete && (chunk.RawFinishReason ?? chunk.FinishReason?.ToString()) is { } finish) FinishReason = finish;
        }
    }

    private void LogStreamTrace(string model, StreamTrace trace)
    {
        // Timings are from the start of the call; first == last means the server sent everything at once.
        _logger.LogTrace(
            "Streamed response from {Model}: finish_reason={FinishReason}, deltas={Deltas}, sse_chunks={SseChunks}, " +
            "headers_ms={HeadersMs}, first_delta_ms={FirstDeltaMs}, last_delta_ms={LastDeltaMs}, total_ms={TotalMs}\n" +
            "[Content]: {Content}\n[Reasoning native]: {NativeReasoning}\n[Reasoning <think>]: {ThinkReasoning}\n" +
            "[ToolCalls]: {ToolCalls}\n[Usage]: {Usage}\n" +
            "reasoning_tokens={ReasoningTokens}, cached_tokens={CachedTokens}",
            model, trace.FinishReason, trace.Deltas, trace.SseChunks,
            Ms(trace.HeadersAt), Ms(trace.FirstDeltaAt), Ms(trace.LastDeltaAt), (long)trace.Elapsed.TotalMilliseconds,
            trace.Content.ToString(), trace.NativeReasoning.ToString(), trace.ThinkReasoning.ToString(),
            string.Join(", ", trace.ToolCalls), trace.Usage?.ToString(Formatting.None),
            ReasoningTokensOf(trace.Usage), CachedTokensOf(trace.Usage));
    }

    private static long? Ms(TimeSpan? value) => value is { } v ? (long)v.TotalMilliseconds : null;

    private void TraceResponse(
        string model, TimeSpan elapsed, JArray choicesRaw, List<LlmResponse> candidates, JObject? usage)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var message   = choicesRaw[i]["message"] as JObject;
            var native    = (message?["reasoning_content"] ?? message?["reasoning"])?.Value<string>();
            _logger.LogTrace(
                "Response from {Model} (choice {Choice}): finish_reason={FinishReason}, total_ms={TotalMs}\n" +
                "[Content]: {Content}\n[Reasoning native]: {NativeReasoning}\n[Reasoning after <think> extraction]: {Reasoning}\n" +
                "[ToolCalls]: {ToolCalls}",
                model, candidate.Index, choicesRaw[i]["finish_reason"]?.Value<string>(), (long)elapsed.TotalMilliseconds,
                candidate.Content, native, candidate.Reasoning,
                string.Join(", ", (candidate.ToolCalls ?? []).Select(tc => $"{tc.Name}({tc.Arguments})")));
        }

        _logger.LogTrace(
            "Usage from {Model}: {Usage}, reasoning_tokens={ReasoningTokens}, cached_tokens={CachedTokens}",
            model, usage?.ToString(Formatting.None), ReasoningTokensOf(usage), CachedTokensOf(usage));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    internal enum ContentPrefixKind { Text, ToolCall, Undecided }

    /// <summary>
    /// Heuristic on the accumulated content prefix of a choice: if it suggests tool-call JSON
    /// embedded in content (not in tool_calls) it is buffered (RF-111). A '[' only
    /// opens a tool-call array if the next non-whitespace character is '{'; "[V] ..." or "[link](...)"
    /// are text. A '[' followed only by whitespace stays undecided until the next chunk.
    /// A leading '{' or &lt;tool_call is a tool call; any other '&lt;' is text here (StreamingTagParser handles tags).
    /// </summary>
    internal static ContentPrefixKind ClassifyContentPrefix(string content)
    {
        var t = content.AsSpan().TrimStart();
        if (t.Length == 0) return ContentPrefixKind.Text;
        if (t[0] == '{' || t.StartsWith("<tool_call", StringComparison.OrdinalIgnoreCase))
            return ContentPrefixKind.ToolCall;
        if (t[0] != '[') return ContentPrefixKind.Text;

        var rest = t[1..].TrimStart();
        if (rest.Length == 0) return ContentPrefixKind.Undecided;
        return rest[0] == '{' ? ContentPrefixKind.ToolCall : ContentPrefixKind.Text;
    }

    /// <summary>
    /// Where the first tool call written as markup starts in streamed text, for the tools offered: <c>&lt;tool_call</c>,
    /// GLM's <c>&lt;|tool&gt;</c> or an XML tag named after a tool (case and <c>-</c>/<c>_</c> ignored, as
    /// <see cref="ToolCallXmlParser"/> matches them). <see cref="ContentPrefixKind.Undecided"/> when the text ends in a
    /// tag still being written that may name one; <see cref="ContentPrefixKind.Text"/> (start unused) when there is none.
    /// </summary>
    internal static (int Start, ContentPrefixKind Kind) FindToolCallMarkup(string text, IReadOnlyCollection<string> toolNames)
    {
        for (var i = text.IndexOf('<'); i >= 0; i = text.IndexOf('<', i + 1))
        {
            var nameStart = i + 1;
            if (nameStart < text.Length && text[nameStart] == '|')
                nameStart++;

            var nameEnd = nameStart;
            while (nameEnd < text.Length && (char.IsLetterOrDigit(text[nameEnd]) || text[nameEnd] is '_' or '-' or '.'))
                nameEnd++;

            var name = NormalizeToolName(text[nameStart..nameEnd]);
            if (nameEnd == text.Length)
            {
                // The tag is still being written: held while it may become a tool's name.
                if (name.Length == 0 || "tool_call".StartsWith(name, StringComparison.Ordinal)
                    || toolNames.Any(t => NormalizeToolName(t).StartsWith(name, StringComparison.Ordinal)))
                    return (i, ContentPrefixKind.Undecided);
                continue;
            }

            if (name.Length > 0 && (name == "tool_call" || toolNames.Any(t => NormalizeToolName(t) == name)))
                return (i, ContentPrefixKind.ToolCall);
        }

        return (0, ContentPrefixKind.Text);
    }

    private static string NormalizeToolName(string name) => name.ToLowerInvariant().Replace('-', '_');

    /// <summary>
    /// Whether a tool call (embedded in content, or a native call's arguments) was cut off: a
    /// &lt;tool_call&gt; without its closing tag, or JSON with an unclosed string or object/array. It only
    /// looks at structure, not at validity: complete but malformed JSON is not a cut.
    /// </summary>
    internal static bool IsIncompleteToolCall(string content)
    {
        var t = content.AsSpan().Trim();
        if (t.StartsWith("<tool_call", StringComparison.OrdinalIgnoreCase))
            return t.IndexOf("</tool_call>", StringComparison.OrdinalIgnoreCase) < 0;

        var depth    = 0;
        var inString = false;
        var escaped  = false;
        foreach (var c in t)
        {
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }

            switch (c)
            {
                case '"':        inString = true; break;
                case '{' or '[': depth++;         break;
                case '}' or ']': depth--;         break;
            }
        }

        return inString || depth > 0;
    }

    private (FinishReason Reason, string? Raw) ParseFinishReasonSafe(string rawFinish)
    {
        try
        {
            return FinishReasonExtensions.Parse(rawFinish);
        }
        catch (Exception ex)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning(
                    "Unknown finish_reason: '{Reason}'. Exception: {Message}",
                    rawFinish, ex.Message);

            return (FinishReason.Other, rawFinish);
        }
    }

    /// <inheritdoc />
    public int EstimateTokenCount(string text) => (int)Math.Ceiling(text.Length / 4.0);

    /// <inheritdoc />
    public int GetMaxContextTokens(string? model = null) => 8_192;
}