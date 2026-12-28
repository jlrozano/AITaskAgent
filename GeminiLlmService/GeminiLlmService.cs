using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using LlmFinishReason = AITaskAgent.LLM.Constants.FinishReason;
using AITaskAgent.Resilience;
using Google.GenAI;
using Google.GenAI.Types;
using Microsoft.Extensions.Logging;
using NJsonSchema;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GeminiLlmService;

/// <summary>
/// Gemini implementation of ILlmService using the official Google.GenAI SDK.
/// Supports Context Caching, the Files API and Google Search Grounding.
/// </summary>
public sealed class GeminiLlmService : ILlmService
{
    private readonly ConcurrentDictionary<string, Client> _clients = new();
    private readonly ILogger<GeminiLlmService> _logger;
    private readonly RateLimiter? _rateLimiter;
    private readonly RetryPolicy _retryPolicy;
    private readonly int _retryMaxAttempts;
    private readonly TimeSpan _retryInitialDelay;
    private readonly TimeSpan _retryMaxDelay;

    /// <summary>Option (provider's or profile's <c>Inference</c>): attempts per call, first one included. Overrides the service's policy. Same key as <c>OpenAILlmService</c>.</summary>
    public const string RetryMaxAttemptsKey = "RetryMaxAttempts";

    /// <summary>
    /// Option: seconds of the first backoff, and the floor of every wait after a 429/503 (the wait is never below
    /// <c>floor * 2^(attempt-1)</c>, even when the server's <c>RetryInfo.retryDelay</c> is shorter). Same key as <c>OpenAILlmService</c>.
    /// </summary>
    public const string RetryInitialDelaySecondsKey = "RetryInitialDelaySeconds";

    /// <summary>Option: ceiling in seconds of a retry wait. Same key as <c>OpenAILlmService</c>.</summary>
    public const string RetryMaxDelaySecondsKey = "RetryMaxDelaySeconds";

    /// <summary>Attempts when neither the option nor the injected policy say otherwise (the same as <c>OpenAILlmService</c>).</summary>
    public const int DefaultRetryMaxAttempts = 7;
    /// <summary>First backoff and 429/503 floor when nothing else is set.</summary>
    public static readonly TimeSpan DefaultRetryInitialDelay = TimeSpan.FromSeconds(5);
    /// <summary>Retry wait ceiling when nothing else is set.</summary>
    public static readonly TimeSpan DefaultRetryMaxDelay = TimeSpan.FromSeconds(60);

    /// <summary>The wait between attempts; tests swap it to record the waits instead of sleeping them.</summary>
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = Task.Delay;

    // Keyed the same way as _clients ("BaseUrl|ApiKey"), so two different Gemini API keys each get
    // their own manager instead of every credential silently sharing whichever client was created
    // first.
    private readonly ConcurrentDictionary<string, GeminiCacheManager> _cacheManagers = new();
    private readonly ConcurrentDictionary<string, GeminiFileManager> _fileManagers = new();
    private string? _lastCacheKey;

    /// <summary>
    /// Manager for Context Caching operations, for the credentials used by the most recent request.
    /// </summary>
    /// <remarks>
    /// Both managers need a <c>Client</c>, and the client is built from the credentials carried by
    /// each request - so neither exists until the service has been invoked at least once. Accessing
    /// this before that used to throw a bare NullReferenceException; it now says what is wrong.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The service has not been invoked yet.</exception>
    public GeminiCacheManager CacheManager =>
        _lastCacheKey != null && _cacheManagers.TryGetValue(_lastCacheKey, out var manager)
            ? manager
            : throw NotReady(nameof(CacheManager));

    /// <summary>
    /// Manager for Files API operations. Same lifecycle as <see cref="CacheManager"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The service has not been invoked yet.</exception>
    public GeminiFileManager FileManager =>
        _lastCacheKey != null && _fileManagers.TryGetValue(_lastCacheKey, out var manager)
            ? manager
            : throw NotReady(nameof(FileManager));

    private static InvalidOperationException NotReady(string member) => new(
        $"{member} is not available yet. It is created from the credentials of the first request, " +
        "so invoke the service once before using it.");

    /// <summary>
    /// Creates a new Gemini LLM service instance.
    /// </summary>
    /// <param name="logger">Logger instance</param>
    /// <param name="rateLimiter">Optional rate limiter for request throttling</param>
    /// <param name="retryPolicy">
    /// Optional retry settings for transient failures (408, 429, 5xx, network). Only the attempt count, the delays
    /// and the backoff multiplier are used: whether a failure is transient is decided by the service. The request's
    /// <see cref="RetryMaxAttemptsKey"/>, <see cref="RetryInitialDelaySecondsKey"/> and <see cref="RetryMaxDelaySecondsKey"/>
    /// options override it per call. Without one: <see cref="DefaultRetryMaxAttempts"/> attempts, 5 s floor, 60 s ceiling.
    /// </param>
    public GeminiLlmService(
        ILogger<GeminiLlmService> logger,
        RateLimiter? rateLimiter = null,
        RetryPolicy? retryPolicy = null)
    {
        _logger = logger;
        _rateLimiter = rateLimiter;
        _retryPolicy = retryPolicy ?? new RetryPolicy
        {
            MaxAttempts = DefaultRetryMaxAttempts,
            InitialDelay = DefaultRetryInitialDelay,
            MaxDelay = DefaultRetryMaxDelay,
            BackoffMultiplier = 2.0,
            ShouldRetry = IsTransientError
        };
        _retryMaxAttempts = Math.Max(1, _retryPolicy.MaxAttempts);
        _retryInitialDelay = _retryPolicy.InitialDelay;
        _retryMaxDelay = _retryPolicy.MaxDelay;

        _logger.LogInformation("GeminiLlmService initialized. LLM configuration comes from request profiles.");
    }

    private (Client Client, string Model) GetClientAndModelForRequest(LlmRequest request)
    {
        var model = request.Model;
        var cacheKey = $"{request.BaseUrl}|{request.ApiKey}";

        _logger.LogDebug("Getting client for model: {Model}, baseUrl: {BaseUrl}",
            model, request.BaseUrl);

        if (_clients.TryGetValue(cacheKey, out var cachedClient))
        {
            _logger.LogDebug("Using cached client for {Model}", model);
            _lastCacheKey = cacheKey;
            return (cachedClient, model);
        }

        _logger.LogInformation("Creating new Gemini client for model: {Model}", model);

        // Map BaseUrl and ApiVersion if provided
        HttpOptions? httpOptions = null;
        if (!string.IsNullOrEmpty(request.BaseUrl) || !string.IsNullOrEmpty(request.ApiVersion))
        {
            httpOptions = new HttpOptions
            {
                BaseUrl = string.IsNullOrEmpty(request.BaseUrl) ? null : request.BaseUrl,
                ApiVersion = string.IsNullOrEmpty(request.ApiVersion) ? null : request.ApiVersion
            };
        }

        var newClient = new Client(apiKey: request.ApiKey, httpOptions: httpOptions);

        // Two first calls racing for the same credentials both get here: the one stored wins, and the other's client
        // is neither returned nor wrapped by the managers below.
        var client = _clients.GetOrAdd(cacheKey, newClient);

        // Initialize managers for this client's own credentials, not a single global instance -
        // otherwise a second API key would silently operate the cache/file manager against the
        // first key's account.
        _cacheManagers.GetOrAdd(cacheKey, _ => new GeminiCacheManager(client, _logger));
        _fileManagers.GetOrAdd(cacheKey, _ => new GeminiFileManager(client, _logger));

        _lastCacheKey = cacheKey;

        return (client, model);
    }

    /// <inheritdoc/>
    public string Name => "gemini";

    /// <summary>The endpoint of the Gemini API: the one the Google GenAI SDK uses when a request carries no BaseUrl.</summary>
    public const string DefaultBaseUrl = "https://generativelanguage.googleapis.com";

    /// <summary>The API version <see cref="ListModelsAsync(LlmModelListRequest, CancellationToken)"/> asks when neither the BaseUrl nor ApiVersion names one.</summary>
    public const string DefaultListApiVersion = "v1beta";

    /// <summary>
    /// The properties of a Gemini provider: <c>BaseUrl</c> optional (<see cref="DefaultBaseUrl"/>), <c>ApiKey</c> an
    /// optional secret (the listing needs it), <c>ApiVersion</c> optional, and the inference options
    /// <see cref="BuildGenerateContentConfig"/> and the retry loop read. Any other key of <c>Inference.Options</c> is
    /// ignored with a warning (<see cref="WarnOnUnrecognizedOptions"/>).
    /// </summary>
    public LlmProviderDescription Describe()
    {
        JsonSchema schema = LlmProviderSchema.Create(
                "Google Gemini API (Google GenAI SDK). Any Inference.Options key not listed here is ignored with a warning.",
                additionalOptions: false)
            .WithTitle("Google Gemini")
            .AddBaseUrl("Endpoint of the Gemini API, without the version segment.", required: false, defaultValue: DefaultBaseUrl)
            .AddApiKey("Gemini API key. Listing the models needs it.")
            .AddApiVersion("API version the SDK calls (for example v1beta). Empty: the SDK's own default.")
            .AddInference(nameof(LlmInferenceSettings.Temperature))
            .AddInference(nameof(LlmInferenceSettings.TopP))
            .AddInference(nameof(LlmInferenceSettings.MaxTokens), description: "Maximum number of tokens of the answer (maxOutputTokens).")
            .AddInference(nameof(LlmInferenceSettings.Stop))
            .AddInference(nameof(LlmInferenceSettings.UseStreaming))
            .AddInference(nameof(LlmInferenceSettings.JsonSupport));

        schema.AddOption(GeminiOptionKeys.TopK, JsonObjectType.Integer, "Top-K sampling.", LlmProviderSchema.AllScopes);
        JsonSchemaProperty thinking = schema.AddOption(GeminiOptionKeys.ThinkingConfig, JsonObjectType.Object,
            "Thinking configuration, spelled as the Gemini API spells it. It wins over EnableThinking and ThinkingBudget.",
            LlmProviderSchema.AllScopes);
        thinking.Properties[GeminiOptionKeys.IncludeThoughts] = new JsonSchemaProperty
        {
            Type = JsonObjectType.Boolean,
            Description = "Turn thinking on (with its thoughts in the answer) or off. Absent: decided from the model name."
        };
        thinking.Properties[GeminiOptionKeys.ThinkingBudget] = new JsonSchemaProperty
        {
            Type = JsonObjectType.Integer,
            Description = "Thinking budget, in tokens."
        };
        schema.AddOption(GeminiOptionKeys.EnableThinking, JsonObjectType.Boolean,
            "Flat alias of ThinkingConfig.IncludeThoughts. Absent: decided from the model name.", LlmProviderSchema.AllScopes);
        // The reasoning option is the switch, not the budget: the budget only applies once thinking is on, and the service
        // documents no levels for it.
        schema.MarkReasoning(GeminiOptionKeys.EnableThinking);
        schema.AddOption(GeminiOptionKeys.ThinkingBudget, JsonObjectType.Integer,
            "Flat alias of ThinkingConfig.ThinkingBudget: thinking budget, in tokens.", LlmProviderSchema.AllScopes);
        schema.AddOption(GeminiOptionKeys.ChoiceCount, JsonObjectType.Integer, "Number of candidates asked (candidateCount).", LlmProviderSchema.AllScopes);
        schema.AddOption(RetryMaxAttemptsKey, JsonObjectType.Integer,
            "Attempts per call, the first one included. The default is the one of the service's retry policy, which a host can replace when it creates the service.",
            LlmProviderSchema.AllScopes, DefaultRetryMaxAttempts);
        schema.AddOption(RetryInitialDelaySecondsKey, JsonObjectType.Number,
            "Seconds of the first backoff and floor of every wait after a 429 or 503. The default is the one of the service's retry policy.",
            LlmProviderSchema.AllScopes, DefaultRetryInitialDelay.TotalSeconds);
        schema.AddOption(RetryMaxDelaySecondsKey, JsonObjectType.Number,
            "Ceiling, in seconds, of a retry wait. The default is the one of the service's retry policy.",
            LlmProviderSchema.AllScopes, DefaultRetryMaxDelay.TotalSeconds);

        return new LlmProviderDescription(schema, CanListModels: true);
    }

    /// <summary>
    /// The models of the provider that generate content: <c>models.list</c> (<c>GET {BaseUrl}/{version}/models</c>, paged)
    /// with the key in <c>x-goog-api-key</c>. The API reports each model's input token limit, returned as its context
    /// window, and no prices.
    /// </summary>
    /// <exception cref="LlmModelListException">
    /// <see cref="LlmModelListException.NoKey"/> without a key; otherwise see <see cref="LlmModelListHttp"/>.
    /// </exception>
    public async Task<LlmModelList> ListModelsAsync(LlmModelListRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string label = LlmModelListHttp.LabelOf(request, Name);
        Uri root = LlmModelListHttp.RequireHttpUrl(string.IsNullOrWhiteSpace(request.BaseUrl) ? DefaultBaseUrl : request.BaseUrl, label);
        string apiKey = request.ApiKey?.Trim() ?? string.Empty;
        if (apiKey.Length == 0)
        {
            throw new LlmModelListException(LlmModelListException.NoKey, $"Provider '{label}' has no API key: Gemini needs one to list models.");
        }

        string path = root.ToString().TrimEnd('/');
        string baseUrl = path.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? path
            : path + "/" + (string.IsNullOrWhiteSpace(request.ApiVersion) ? DefaultListApiVersion : Uri.EscapeDataString(request.ApiVersion.Trim()));

        List<LlmModelInfo> models = [];
        string? pageToken = null;
        for (int page = 0; page < LlmModelListHttp.MaxPages; page++)
        {
            string query = "?pageSize=1000" + (pageToken == null ? string.Empty : "&pageToken=" + Uri.EscapeDataString(pageToken));
            JToken body = await LlmModelListHttp.GetJsonAsync(
                request, new Uri(baseUrl + "/models" + query), message => message.Headers.Add("x-goog-api-key", apiKey), cancellationToken).ConfigureAwait(false);

            foreach (JToken item in (body as JObject)?["models"] as JArray ?? [])
            {
                string? name = LlmModelListHttp.Text((item as JObject)?["name"]);
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                // Only the models that generate content are usable as a profile's model (embedding and others are not).
                if (item["supportedGenerationMethods"] is JArray methods && !methods.Any(m => LlmModelListHttp.Text(m) == "generateContent"))
                {
                    continue;
                }

                string id = name.StartsWith("models/", StringComparison.Ordinal) ? name["models/".Length..] : name;
                string? display = LlmModelListHttp.Text(item["displayName"]);
                models.Add(new LlmModelInfo(
                    id,
                    string.IsNullOrWhiteSpace(display) || display == id ? null : display,
                    LlmModelListHttp.Tokens(item["inputTokenLimit"])));
            }

            pageToken = LlmModelListHttp.Text((body as JObject)?["nextPageToken"]);
            if (string.IsNullOrEmpty(pageToken) || models.Count >= LlmModelListHttp.MaxModels)
            {
                break;
            }
        }

        return new LlmModelList(LlmModelListHttp.Sorted(models), LlmModelList.SourceApi);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Provider-level failures (a bad API response, a transport error, a timeout) are always
    /// reported as <see cref="LlmResult.Failure(Exception, bool)"/>, never thrown - matching
    /// <c>OpenAILlmService</c>. Only genuine programming errors (null arguments, etc.) still throw.
    /// Retrying is done here with a manual loop rather than <see cref="_retryPolicy"/>'s
    /// exception-driven <c>ExecuteAsync</c>, for the same reason <c>OpenAILlmService</c> does its
    /// own retry loop: an API error no longer throws, so an exception-catching retry would never
    /// see it. A 429 or 503 waits the larger of the server's <c>RetryInfo.retryDelay</c> and
    /// <c>floor * 2^(attempt-1)</c>, capped (<see cref="ThrottleRetryDelay"/>); other transient failures use the
    /// exponential backoff. Attempts and delays come from <see cref="RetrySettingsOf"/>. Once the attempts run out,
    /// the last failure is returned as it came (still retriable), as <c>OpenAILlmService</c> does.
    /// </remarks>
    public async Task<LlmResult> InvokeAsync(
        LlmRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_rateLimiter != null)
        {
            await _rateLimiter.WaitAsync(cancellationToken);
        }

        (var client, var model) = GetClientAndModelForRequest(request);

        _logger.LogDebug("Invoking Gemini model {Model} with conversation of {MessageCount} total messages",
            model, request.Conversation.History.Messages.Count);

        var contents = BuildContents(request);
        var config = BuildGenerateContentConfig(request);

        var (maxAttempts, initialDelay, maxDelay) = RetrySettingsOf(request);
        var delay = initialDelay;
        LlmResult result;

        for (var attempt = 1; ; attempt++)
        {
            result = await InvokeOnceAsync(client, model, contents, config, cancellationToken);

            if (result.IsSuccess || !result.IsRetriable || attempt >= maxAttempts)
            {
                if (!result.IsSuccess && result.IsRetriable && attempt >= maxAttempts)
                {
                    _logger.LogError(
                        "Giving up after {Attempts} attempts for Gemini model {Model}.",
                        attempt, model);
                }

                return result;
            }

            await WaitBeforeRetryAsync(result.Error!, attempt, maxAttempts, model, delay, initialDelay, maxDelay, cancellationToken);
            delay = NextBackoff(delay, maxDelay);
        }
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

    private TimeSpan NextBackoff(TimeSpan delay, TimeSpan maxDelay) => TimeSpan.FromMilliseconds(
        Math.Min(delay.TotalMilliseconds * _retryPolicy.BackoffMultiplier, maxDelay.TotalMilliseconds));

    /// <summary>
    /// Sleeps before the next attempt: after a 429/503 the larger of the server's hint and the floored exponential
    /// backoff (<see cref="ThrottleRetryDelay"/>), otherwise the plain <paramref name="backoff"/>.
    /// </summary>
    private async Task WaitBeforeRetryAsync(
        Exception error, int attempt, int maxAttempts, string model,
        TimeSpan backoff, TimeSpan initialDelay, TimeSpan maxDelay, CancellationToken cancellationToken)
    {
        var hint = RetryDelayOf(error);
        var wait = HttpStatusOf(error) is 429 or 503
            ? ThrottleRetryDelay(attempt, hint, initialDelay, maxDelay)
            : backoff;
        _logger.LogWarning(
            "Gemini attempt {Attempt}/{MaxAttempts} failed for model {Model}, retrying in {Delay}ms{RetryAfter}. Reason: {Reason}",
            attempt, maxAttempts, model, wait.TotalMilliseconds,
            hint is { } hinted ? $" (retryDelay {hinted.TotalMilliseconds}ms)" : string.Empty,
            error.Message);
        await DelayAsync(wait, cancellationToken);
    }

    /// <summary>
    /// Wait after a 429/503: the larger of the server's hint and an exponential backoff with a floor
    /// (<c>initialDelay * 2^(attempt-1)</c>), capped at <paramref name="maxDelay"/>. Same rule as <c>OpenAILlmService</c>.
    /// </summary>
    internal static TimeSpan ThrottleRetryDelay(int attempt, TimeSpan? retryAfter, TimeSpan initialDelay, TimeSpan maxDelay)
    {
        var backoffMs = initialDelay.TotalMilliseconds * Math.Pow(2, Math.Max(attempt - 1, 0));
        var wait = TimeSpan.FromMilliseconds(Math.Min(backoffMs, maxDelay.TotalMilliseconds));
        if (retryAfter is { } hint && hint > wait) wait = hint;
        return wait < maxDelay ? wait : maxDelay;
    }

    private async Task<LlmResult> InvokeOnceAsync(
        Client client,
        string model,
        List<Content> contents,
        GenerateContentConfig config,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The SDK (Google.GenAI 0.10.0) takes no CancellationToken: without WaitAsync a cancelled step, or one
            // whose timeout fired, kept waiting for the HTTP call. The call itself is abandoned, not aborted.
            var response = await client.Models.GenerateContentAsync(
                model: model,
                contents: contents,
                config: config).WaitAsync(cancellationToken);

            if (BlockedPrompt(response) is { } blocked)
            {
                // A prompt blocked by the safety filters comes back as a 200 with no candidates: sending it again
                // gets the same answer, so it is a failure that is not retried.
                _logger.LogError("Gemini blocked the prompt for model {Model}: {Reason}", model, blocked.Message);
                return LlmResult.Failure(blocked, isRetriable: false);
            }

            var usageMetadata = response.UsageMetadata;
            var usage = UsageOf(usageMetadata);

            // Every Gemini candidate becomes an LlmResponse; LlmResult wraps the set along
            // with the usage that applies to the call as a whole.
            var candidates = response.Candidates?.Select(c => new LlmResponse
            {
                Index = c.Index ?? 0,
                Content = ExtractTextContent(c),
                Reasoning = ExtractReasoningContent(c),
                ToolCalls = ExtractToolCalls(c),
                FinishReason = MapFinishReason(c.FinishReason),
                RawFinishReason = c.FinishReason?.ToString()
            }).ToList() ?? [];

            var llmResult = LlmResult.Success(
                candidates,
                tokensUsed: usageMetadata?.TotalTokenCount,
                promptTokens: usage.Prompt,
                completionTokens: usage.Completion,
                model: model,
                nativeResponse: response,
                reasoningTokens: usage.Reasoning,
                cachedPromptTokens: usage.Cached);

            _logger.LogInformation(
                "Gemini response: {Tokens} tokens, candidates: {CandidateCount}, finish: {Reason}",
                llmResult.TokensUsed, candidates.Count, llmResult.FinishReason);

            return llmResult;
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException
            or Google.GenAI.ClientError or Google.GenAI.ServerError)
            && !cancellationToken.IsCancellationRequested)
        {
            var isRetriable = IsTransientError(ex);
            _logger.LogError(ex, "Gemini API error. Retriable: {Retriable}", isRetriable);
            return LlmResult.Failure(
                new InvalidOperationException($"Failed to call Gemini API: {ex.Message}", WithHttpStatus(ex)),
                isRetriable);
        }
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_rateLimiter != null)
        {
            await _rateLimiter.WaitAsync(cancellationToken);
        }

        (var client, var model) = GetClientAndModelForRequest(request);

        var contents = BuildContents(request);
        var config = BuildGenerateContentConfig(request);

        var (enumerator, firstChunk) = await StartStreamWithRetryAsync(request, client, model, contents, config, cancellationToken);

        if (enumerator == null)
        {
            yield break;
        }

        // A read abandoned by a cancellation is still running inside the SDK: the enumerator is disposed once it ends, never under it.
        Task<bool>? abandonedRead = null;
        try
        {
            // Process first chunk if exists
            var toolCallCounters = new Dictionary<int, int>();
            if (firstChunk != null)
            {
                foreach (var chunk in ProcessStreamChunk(firstChunk, toolCallCounters))
                {
                    yield return chunk;
                }
            }
            else
            {
                yield break;
            }

            // Continue with remaining chunks. The SDK's iterator (Google.GenAI 0.10.0) does not take the token, so the wait for
            // each chunk is bounded by it here: a cancelled stream ends at once, even one that stalls before its next chunk.
            while (true)
            {
                var read = enumerator.MoveNextAsync();
                bool hasNext;
                if (read.IsCompleted)
                {
                    hasNext = await read;
                }
                else
                {
                    var pending = read.AsTask();
                    try
                    {
                        hasNext = await pending.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        abandonedRead = pending;
                        throw;
                    }
                }

                if (!hasNext)
                {
                    break;
                }

                var response = enumerator.Current;
                foreach (var chunk in ProcessStreamChunk(response, toolCallCounters))
                {
                    yield return chunk;
                }
            }
        }
        finally
        {
            if (abandonedRead == null)
            {
                await enumerator.DisposeAsync();
            }
            else
            {
                _ = abandonedRead.ContinueWith(
                    read =>
                    {
                        _ = read.Exception; // observed: the abandoned read may end in an error nobody waits for
                        return enumerator.DisposeAsync().AsTask();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default).Unwrap().ContinueWith(
                        t => _ = t.Exception, // observed: a failed dispose of an abandoned stream is nobody's error
                        TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// Opens the stream and reads its first chunk, retrying the start like <see cref="InvokeAsync"/> retries a call
    /// (same settings, same 429/503 wait). Once a chunk has been yielded the stream is not retried. A failure that is
    /// not transient, or the last one, is thrown as an <see cref="InvalidOperationException"/> carrying the HTTP status.
    /// </summary>
    private async Task<(IAsyncEnumerator<GenerateContentResponse>? Enumerator, GenerateContentResponse? FirstChunk)> StartStreamWithRetryAsync(
        LlmRequest request,
        Client client,
        string model,
        List<Content> contents,
        GenerateContentConfig config,
        CancellationToken cancellationToken)
    {
        var (maxAttempts, initialDelay, maxDelay) = RetrySettingsOf(request);
        var delay = initialDelay;

        for (var attempt = 1; ; attempt++)
        {
            IAsyncEnumerator<GenerateContentResponse>? enumeratorResult = null;
            Exception error;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var stream = client.Models.GenerateContentStreamAsync(
                    model: model,
                    contents: contents,
                    config: config);

                enumeratorResult = stream.GetAsyncEnumerator(cancellationToken);

                // The SDK (0.10.0) does not honour the token while it waits for the first event: WaitAsync stops waiting
                // when the caller cancels, and the abandoned request ends on its own (as for InvokeAsync).
                if (await enumeratorResult.MoveNextAsync().AsTask().WaitAsync(cancellationToken))
                {
                    return (enumeratorResult, enumeratorResult.Current);
                }

                return (enumeratorResult, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                && !cancellationToken.IsCancellationRequested)
            {
                // A requested cancellation propagates as is, like in InvokeAsync; a TaskCanceledException without one is
                // the HTTP timeout. MoveNextAsync can fail after the enumerator (and its underlying HTTP stream)
                // was already created - without disposing it here, each failed attempt (up to
                // MaxAttempts) leaked a stream/connection instead of just the one from the last try.
                if (enumeratorResult != null)
                {
                    await enumeratorResult.DisposeAsync();
                }

                _logger.LogError(ex, "Gemini Streaming API error: {Message}", ex.Message);
                error = new InvalidOperationException($"Failed to start Gemini stream: {ex.Message}", WithHttpStatus(ex));
            }

            if (attempt >= maxAttempts || !IsTransientError(error))
            {
                throw error;
            }

            await WaitBeforeRetryAsync(error, attempt, maxAttempts, model, delay, initialDelay, maxDelay, cancellationToken);
            delay = NextBackoff(delay, maxDelay);
        }
    }

    /// <inheritdoc/>
    public int EstimateTokenCount(string text)
    {
        // Rough estimation: ~4 characters per token
        // For an exact count, use CountTokensExactAsync (it asks the API)
        return (int)Math.Ceiling(text.Length / 4.0);
    }

    /// <inheritdoc/>
    public int GetMaxContextTokens(string? model = null)
    {
        // Return conservative default - actual limits should be configured per profile
        return 8192;
    }

    /// <summary>
    /// Debug helper: Lists available models for the API key.
    /// </summary>
    public async Task ListModelsAsync(string? apiKey = null, string? apiVersion = null)
    {
        Google.GenAI.Client? client = _clients.Values.FirstOrDefault();

        // If no initialized client, try to create one from provided key
        if (client == null && !string.IsNullOrEmpty(apiKey))
        {
            HttpOptions? httpOptions = null;
            if (!string.IsNullOrEmpty(apiVersion))
            {
                httpOptions = new HttpOptions { ApiVersion = apiVersion };
            }
            try
            {
                client = new Google.GenAI.Client(apiKey: apiKey, httpOptions: httpOptions);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error creating temporary client: {ex.Message}");
                return;
            }
        }

        if (client == null)
        {
            Console.WriteLine("⚠️ No client initialized and no API key provided. Please run a demo (option 1 or 2) first or provide config.");
            return;
        }

        Console.WriteLine($"\nListing models using client...");
        try
        {
            // The SDK typically uses ListAsync for resources. 
            // We pass null for config/params if optional.
            // Note: ListAsync returns a Task<Pager<...>>, so we must await the task first.
            // The Pager object itself is usually IAsyncEnumerable.
            var response = await client.Models.ListAsync();

            await foreach (var model in response)
            {
                // Print basic info to identify the model ID
                Console.WriteLine($"- ID: {model.Name}");
                Console.WriteLine($"  Display: {model.DisplayName}");
                Console.WriteLine($"  Desc: {model.Description}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error querying models: {ex.Message}");
            if (ex.Message.Contains("Not Found"))
            {
                Console.WriteLine("Hint: Check if ApiVersion is set correctly (e.g. 'v1alpha' for experimental models).");
            }
        }
    }

    /// <summary>
    /// Counts tokens exactly using Gemini's CountTokens API.
    /// </summary>
    public async Task<int> CountTokensExactAsync(
        string model,
        string content,
        CancellationToken cancellationToken = default)
    {
        var client = _clients.Values.FirstOrDefault()
            ?? throw new InvalidOperationException("No client available. Make an LLM request first.");

        cancellationToken.ThrowIfCancellationRequested();

        var response = await client.Models.CountTokensAsync(
            model: model,
            contents: content);

        return response.TotalTokens ?? 0;
    }

    /// <summary>
    /// The SDK's <see cref="Google.GenAI.ClientError"/> and <see cref="Google.GenAI.ServerError"/> derive from <see cref="HttpRequestException"/> but
    /// keep the status in their own <c>int StatusCode</c>, which hides the base one and leaves it null: whoever reads
    /// <see cref="HttpRequestException.StatusCode"/> (the circuit breaker of <c>BaseLlmStep</c>, to tell a 401 from a 503)
    /// saw no status. This puts an <see cref="HttpRequestException"/> that carries it between the wrapper and the SDK error,
    /// which stays as its inner exception. Any other exception is returned as is.
    /// </summary>
    internal static Exception WithHttpStatus(Exception ex) => ex switch
    {
        Google.GenAI.ClientError { StatusCode: > 0 } client => new HttpRequestException(client.Message, client, (HttpStatusCode)client.StatusCode),
        Google.GenAI.ServerError { StatusCode: > 0 } server => new HttpRequestException(server.Message, server, (HttpStatusCode)server.StatusCode),
        _ => ex
    };

    /// <summary>
    /// The usage of a response as the framework counts it. Gemini reports the thinking apart
    /// (<c>thoughtsTokenCount</c>, billed as output) and the tool results fed back to the model apart
    /// (<c>toolUsePromptTokenCount</c>, billed as input); <c>totalTokenCount</c> is the sum of all four. Completion
    /// is candidates plus thoughts (reasoning tokens are part of the completion, as in every other service), prompt
    /// includes the tool results, and the cached tokens (already inside <c>promptTokenCount</c>) are reported so the
    /// cached price applies. Reading only <c>candidatesTokenCount</c> left the thinking unpriced.
    /// </summary>
    internal static (int? Prompt, int? Completion, int? Reasoning, int? Cached) UsageOf(GenerateContentResponseUsageMetadata? usage)
    {
        if (usage == null)
        {
            return (null, null, null, null);
        }

        static int? Sum(int? a, int? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
        return (Sum(usage.PromptTokenCount, usage.ToolUsePromptTokenCount),
            Sum(usage.CandidatesTokenCount, usage.ThoughtsTokenCount),
            usage.ThoughtsTokenCount,
            usage.CachedContentTokenCount);
    }

    /// <summary>
    /// The failure of a response whose prompt Gemini refused (<c>promptFeedback.blockReason</c>) and that carries no
    /// candidate; null for any other response.
    /// </summary>
    internal static InvalidOperationException? BlockedPrompt(GenerateContentResponse response)
    {
        if (response.PromptFeedback?.BlockReason is not { } reason || response.Candidates is { Count: > 0 })
        {
            return null;
        }

        var detail = string.IsNullOrWhiteSpace(response.PromptFeedback.BlockReasonMessage)
            ? string.Empty
            : $": {response.PromptFeedback.BlockReasonMessage}";
        return new InvalidOperationException($"Gemini blocked the prompt ({reason}){detail}");
    }

    /// <summary>
    /// Whether a failure is worth retrying. The HTTP status is read along the exception chain (the SDK's
    /// <c>ClientError</c>/<c>ServerError</c> keep it in their own <c>StatusCode</c>; <see cref="WithHttpStatus"/>'s wrapper
    /// carries it in the base one). A 4xx other than 408 and 429 is a request or credential error that a retry cannot fix
    /// (401, 400, 403, 404...), so it is not transient. A 429 is a throttle and is retried (decision of 2026-11-06),
    /// except when the quota itself is zero (<see cref="IsZeroQuota"/>): that is a configuration error no wait fixes.
    /// 408, 5xx and errors without a status (network, timeout) keep being transient.
    /// </summary>
    internal static bool IsTransientError(Exception ex)
    {
        var status = HttpStatusOf(ex);
        if (status == 429)
        {
            return !IsZeroQuota(ex);
        }

        if (status is >= 400 and < 500 && status != 408)
        {
            return false;
        }

        if (ex is InvalidOperationException { InnerException: HttpRequestException })
        {
            return true;
        }

        // The SDK's HTTP timeout arrives as a TaskCanceledException whose inner exception is the TimeoutException
        // (wrapped once more when a stream fails to start).
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is TimeoutException)
            {
                return true;
            }
        }

        return ex is HttpRequestException;
    }

    /// <summary>
    /// <c>"retryDelay": "17s"</c> of the <c>google.rpc.RetryInfo</c> entry in the error's <c>details</c>. The SDK
    /// (Google.GenAI 0.10.0) keeps neither the response nor its headers on <c>ClientError</c>/<c>ServerError</c> (only
    /// <c>StatusCode</c>, <c>Status</c> and the message), but it appends every <c>details</c> entry to the message as
    /// JSON after <c>"Details: "</c>, so the hint is read from there. Null when there is none.
    /// </summary>
    internal static TimeSpan? RetryDelayOf(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is not (Google.GenAI.ClientError or Google.GenAI.ServerError))
            {
                continue;
            }

            var match = RetryDelayPattern.Match(current.Message);
            if (match.Success && double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var seconds))
            {
                return TimeSpan.FromSeconds(seconds);
            }
        }

        return null;
    }

    private static readonly System.Text.RegularExpressions.Regex RetryDelayPattern = new(
        "\"retryDelay\"\\s*:\\s*\"(\\d+(?:\\.\\d+)?)s\"", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// A 429 whose message says the quota is zero (<c>"Quota exceeded for metric: ..., limit: 0, model: ..."</c>, what
    /// the free tier answers for a model it does not include). Waiting cannot fix it, so it fails at once instead of
    /// spending every attempt on "Quota exceeded". A throttle with a non-zero limit (<c>limit: 15</c>) is retried.
    /// </summary>
    internal static bool IsZeroQuota(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is Google.GenAI.ClientError { StatusCode: 429 } client
                && client.Message.Contains("quota", StringComparison.OrdinalIgnoreCase)
                && ZeroLimitPattern.IsMatch(client.Message))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly System.Text.RegularExpressions.Regex ZeroLimitPattern = new(
        "\\blimit:\\s*0(?![\\d.])", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The first HTTP status found along the exception chain, or null when none carries one.</summary>
    private static int? HttpStatusOf(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            switch (current)
            {
                case Google.GenAI.ClientError { StatusCode: > 0 } client:
                    return client.StatusCode;
                case Google.GenAI.ServerError { StatusCode: > 0 } server:
                    return server.StatusCode;
                case HttpRequestException { StatusCode: { } status }:
                    return (int)status;
            }
        }

        return null;
    }

    private List<Content> BuildContents(LlmRequest request)
    {
        List<Content> contents = [];

        var conversationMessages = request.Conversation.GetMessagesForRequest(
            maxTokens: request.SlidingWindowMaxTokens,
            useSlidingWindow: request.UseSlidingWindow);

        contents.AddRange(GeminiTypeConverters.ToGeminiContents(conversationMessages));

        _logger.LogDebug(
            "Built {TotalCount} contents for Gemini: system={HasSystem}, conversation={ConvCount}",
            contents.Count,
            !string.IsNullOrWhiteSpace(request.SystemPrompt),
            conversationMessages.Count);

        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("Full Gemini Request Content:\n{ContentJson}", RedactInlineData(Newtonsoft.Json.Linq.JToken.FromObject(contents)).ToString(Newtonsoft.Json.Formatting.Indented));
        }

        return contents;
    }

    /// <summary>Replaces the base64 of every <c>inlineData.data</c> (images, PDFs) with its length so it never reaches a log.</summary>
    internal static Newtonsoft.Json.Linq.JToken RedactInlineData(Newtonsoft.Json.Linq.JToken token)
    {
        var inlines = ((Newtonsoft.Json.Linq.JContainer)token).Descendants().OfType<Newtonsoft.Json.Linq.JProperty>()
            .Where(p => string.Equals(p.Name, "inlineData", StringComparison.OrdinalIgnoreCase) && p.Value is Newtonsoft.Json.Linq.JObject)
            .Select(p => (Newtonsoft.Json.Linq.JObject)p.Value)
            .ToList();
        foreach (var inline in inlines)
        {
            var data = inline.Properties().FirstOrDefault(p => string.Equals(p.Name, "data", StringComparison.OrdinalIgnoreCase));
            if (data is { Value: Newtonsoft.Json.Linq.JValue { Type: Newtonsoft.Json.Linq.JTokenType.String or Newtonsoft.Json.Linq.JTokenType.Bytes } value })
            {
                // byte[] serializes to a JValue of type Bytes (base64 only when written out).
                var length = value.Value is byte[] bytes ? (bytes.Length + 2) / 3 * 4 : value.ToString().Length;
                data.Value = $"<{length} base64 chars omitted>";
            }
        }

        return token;
    }

    /// <summary>
    /// Option names this service understands, spelled as the Gemini API spells them so a profile's
    /// Inference.Options can be copied straight from Google's docs.
    /// </summary>
    private static class GeminiOptionKeys
    {
        public const string TopK = "TopK";
        public const string ThinkingConfig = "ThinkingConfig";
        public const string IncludeThoughts = "IncludeThoughts";
        public const string ThinkingBudget = "ThinkingBudget";
        public const string EnableThinking = "EnableThinking";
        public const string RetryMaxAttempts = GeminiLlmService.RetryMaxAttemptsKey;
        public const string RetryInitialDelaySeconds = GeminiLlmService.RetryInitialDelaySecondsKey;
        public const string RetryMaxDelaySeconds = GeminiLlmService.RetryMaxDelaySecondsKey;
        public const string ChoiceCount = "ChoiceCount";

        /// <summary>Top-level keys consumed either by this service or by the framework facade.</summary>
        public static readonly HashSet<string> Recognized = new(StringComparer.OrdinalIgnoreCase)
        {
            // Gemini-specific
            TopK, ThinkingConfig, EnableThinking, ThinkingBudget,
            // Retry settings, read by RetrySettingsOf (same keys as OpenAILlmService)
            RetryMaxAttempts, RetryInitialDelaySeconds, RetryMaxDelaySeconds,
            // Read by BuildGenerateContentConfig (candidate count)
            ChoiceCount,
            // Framework facade properties, which persist into the same Options bag. UseMaxCompletionTokens goes on
            // every request BaseLlmStep builds, so leaving it out warned on every call; the timeouts and the
            // concurrency limit belong to other services and mean nothing here.
            "Temperature", "TopP", "MaxTokens", "UseStreaming", "JsonSupport", "ToolSupport", "Stop",
            "UseMaxCompletionTokens", "RequestTimeoutSeconds", "StreamingInactivityTimeoutSeconds", "MaxConcurrentRequests"
        };

        /// <summary>Keys accepted inside a nested ThinkingConfig object.</summary>
        public static readonly HashSet<string> RecognizedThinking = new(StringComparer.OrdinalIgnoreCase)
        {
            IncludeThoughts, ThinkingBudget
        };
    }

    /// <summary>
    /// Fallback when a profile says nothing about thinking: infer it from the model family.
    /// </summary>
    private static bool ModelImpliesThinking(string model) =>
        model.Contains("thinking", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("gemini-2.0-flash", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("gemini-2.5-flash", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("gemini-3", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Logs a warning for every Inference.Options key this service will silently ignore.
    /// Misspelled or misplaced options are otherwise invisible: the call succeeds and the setting
    /// simply never takes effect.
    /// </summary>
    private void WarnOnUnrecognizedOptions(LlmRequest request)
    {
        foreach (var property in request.Options.Properties())
        {
            if (!GeminiOptionKeys.Recognized.Contains(property.Name))
            {
                _logger.LogWarning(
                    "Gemini: ignoring unrecognized inference option '{Option}'. Recognized options: {Recognized}",
                    property.Name, string.Join(", ", GeminiOptionKeys.Recognized));
                continue;
            }

            if (!string.Equals(property.Name, GeminiOptionKeys.ThinkingConfig, StringComparison.OrdinalIgnoreCase)
                || property.Value is not JObject nested)
            {
                continue;
            }

            foreach (var thinkingProperty in nested.Properties())
            {
                if (!GeminiOptionKeys.RecognizedThinking.Contains(thinkingProperty.Name))
                {
                    _logger.LogWarning(
                        "Gemini: ignoring unrecognized ThinkingConfig option '{Option}'. Recognized options: {Recognized}",
                        thinkingProperty.Name, string.Join(", ", GeminiOptionKeys.RecognizedThinking));
                }
            }
        }
    }

    private GenerateContentConfig BuildGenerateContentConfig(LlmRequest request)
    {
        var config = new GenerateContentConfig();
        WarnOnUnrecognizedOptions(request);

        // System instruction
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            config.SystemInstruction = new Content
            {
                Parts = [new Part { Text = request.SystemPrompt }]
            };
        }

        // Generation parameters
        if (request.Temperature.HasValue)
        {
            config.Temperature = request.Temperature.Value;
        }

        if (request.MaxTokens.HasValue)
        {
            config.MaxOutputTokens = request.MaxTokens.Value;
        }

        if (request.TopP.HasValue)
        {
            config.TopP = request.TopP.Value;
        }

        // TopK is Gemini-specific, so it travels in Options rather than as a typed property.
        var topK = request.GetOption<int?>(GeminiOptionKeys.TopK);
        if (topK.HasValue)
        {
            config.TopK = topK.Value;
        }

        if (request.Stop != null && request.Stop.Count > 0)
        {
            config.StopSequences = [.. request.Stop];
        }

        // Response format
        if (request.ResponseFormat != null && request.ResponseFormat.Type == ResponseFormatType.JsonObject)
        {
            config.ResponseMimeType = "application/json";

            if (request.ResponseFormat.JsonSchema != null)
            {
                config.ResponseSchema = BuildSchema(request.ResponseFormat.JsonSchema);
            }
        }

        // Tools (function declarations)
        if (request.Tools != null && request.Tools.Count > 0)
        {
            config.Tools = request.Tools.Select(t => t.ToGeminiTool()).ToList();
        }

        // Context Caching
        // 1. Check if provided in metadata (preferred for conversation-level persistence)
        if (request.Conversation.Metadata.TryGetValue("Gemini.CachedContentName", out var cacheNameObj) &&
            cacheNameObj is string cacheName && !string.IsNullOrEmpty(cacheName))
        {
            config.CachedContent = cacheName;
        }

        // Thinking Configuration
        // Determine if thinking should be enabled based on hierarchy:
        // 1. Explicit request/profile configuration (Standard Framework way)
        // 2. Metadata (Legacy/Provider-specific way)
        // 3. Heuristic based on model name (Fallback for ease of use)

        // Canonical form mirrors the Gemini API itself: Options.ThinkingConfig.IncludeThoughts.
        // EnableThinking stays supported as a flat alias, but the nested form wins.
        JObject? thinkingOptions = request.GetOption<JObject>(GeminiOptionKeys.ThinkingConfig);
        bool? includeThoughtsOption =
            thinkingOptions?.GetValue(GeminiOptionKeys.IncludeThoughts, StringComparison.OrdinalIgnoreCase)?.ToObject<bool?>()
            ?? request.GetOption<bool?>(GeminiOptionKeys.EnableThinking);

        bool enableThinking = includeThoughtsOption ?? ModelImpliesThinking(request.Model);

        // Metadata override
        if (request.Conversation.Metadata.TryGetValue("Gemini.IncludeThoughts", out var includeThoughtsObj) &&
            includeThoughtsObj is bool includeThoughtsOverride)
        {
            enableThinking = includeThoughtsOverride;
        }

        if (enableThinking)
        {
            var thinkingConfig = new ThinkingConfig
            {
                IncludeThoughts = true
            };

            // Budget hierarchy: nested ThinkingConfig -> flat alias -> Metadata
            int? budget =
                thinkingOptions?.GetValue(GeminiOptionKeys.ThinkingBudget, StringComparison.OrdinalIgnoreCase)?.ToObject<int?>()
                ?? request.GetOption<int?>(GeminiOptionKeys.ThinkingBudget);

            if (request.Conversation.Metadata.TryGetValue("Gemini.ThinkingBudget", out var budgetObj) &&
                budgetObj is int budgetOverride)
            {
                budget = budgetOverride;
            }

            if (budget.HasValue)
            {
                thinkingConfig.ThinkingBudget = budget.Value;
            }

            config.ThinkingConfig = thinkingConfig;
        }

        _logger.LogDebug(
            "Gemini thinking resolved: enabled={Enabled}, budget={Budget}, source={Source}, options=[{Options}]",
            enableThinking,
            config.ThinkingConfig?.ThinkingBudget,
            includeThoughtsOption.HasValue ? "explicit" : "model-heuristic",
            string.Join(", ", request.Options.Properties().Select(x => x.Name)));

        // Google Search Grounding (via Metadata)
        if (request.Conversation.Metadata.TryGetValue("Gemini.EnableGoogleSearch", out var searchObj) &&
            searchObj is bool enableSearch && enableSearch)
        {
            config.Tools ??= [];
            // Check if GoogleSearch tool already exists to avoid duplicates (unlikely but safe)
            if (!config.Tools.Any(t => t.GoogleSearch != null))
            {
                config.Tools.Add(new Tool { GoogleSearch = new GoogleSearch() });
            }
        }

        // Choice Count
        config.CandidateCount = request.GetOption<int?>(GeminiOptionKeys.ChoiceCount);

        return config;
    }

    private static Schema? BuildSchema(JsonSchema jsonSchema)
    {
        // Reuses the same JSON-Schema -> Gemini Schema walk as tool parameter conversion
        // (GeminiTypeConverters.ConvertJsonSchemaToGeminiSchema), instead of emitting a bare
        // {Type: OBJECT} with no properties/required - which left the model unconstrained and
        // free to omit required fields (e.g. an empty SelectedOption).
        var schemaObj = JObject.Parse(jsonSchema.ToJson());
        return GeminiTypeConverters.ConvertJsonSchemaToGeminiSchema(schemaObj);
    }

    private static string ExtractTextContent(Candidate? candidate)
    {
        if (candidate?.Content?.Parts == null)
        {
            return string.Empty;
        }

        // Thinking parts (Part.Thought == true) go through ExtractReasoningContent instead;
        // mixing them in here corrupted structured-output parsing, since the model's thinking
        // prose would land ahead of (or instead of) the actual JSON answer.
        return string.Concat(
            candidate.Content.Parts
                .Where(p => p.Text != null && p.Thought != true)
                .Select(p => p.Text));
    }

    private static string? ExtractReasoningContent(Candidate? candidate)
    {
        if (candidate?.Content?.Parts == null)
        {
            return null;
        }

        var reasoning = string.Concat(
            candidate.Content.Parts
                .Where(p => p.Text != null && p.Thought == true)
                .Select(p => p.Text));

        return string.IsNullOrEmpty(reasoning) ? null : reasoning;
    }

    private List<ToolCall>? ExtractToolCalls(Candidate? candidate)
    {
        if (candidate?.Content?.Parts == null)
        {
            return null;
        }

        var functionCalls = candidate.Content.Parts
            .Where(p => p.FunctionCall != null)
            .Select(p => p.FunctionCall!)
            .ToList();

        if (functionCalls.Count == 0)
        {
            return null;
        }

        if (_logger.IsEnabled(LogLevel.Trace))
        {
            foreach (var fc in functionCalls)
            {
                // Log argument structure to help debug parsing issues
                // Sanitize args first to avoid "ValueKind" artifacts from JsonElement
                var sanitizedArgs = GeminiTypeConverters.SanitizeArgsDictionary(fc.Args!);
                _logger.LogTrace("Gemini Tool Call: {Name}, Args: {Args}", fc.Name, JsonConvert.SerializeObject(sanitizedArgs));
            }
        }

        return functionCalls.Select(fc => fc.ToFrameworkToolCall()).ToList();
    }

    /// <summary>
    /// Converts one streamed response into framework chunks. <paramref name="toolCallCounters"/> is the
    /// per-stream state (next tool call index per candidate): function calls usually arrive one per
    /// chunk, so the index and id must keep growing across chunks instead of restarting at 0.
    /// </summary>
    internal IEnumerable<LlmStreamChunk> ProcessStreamChunk(
        GenerateContentResponse response, Dictionary<int, int> toolCallCounters)
    {
        var usageMetadata = response.UsageMetadata;
        var usage = UsageOf(usageMetadata);

        if (BlockedPrompt(response) is { } blocked)
        {
            _logger.LogError("Gemini blocked the prompt: {Reason}", blocked.Message);
            throw blocked;
        }

        if (response.Candidates is not { Count: > 0 })
        {
            // A trailing chunk with only usageMetadata: the consumer takes the total from IsComplete chunks.
            if (usageMetadata != null)
            {
                yield return new LlmStreamChunk
                {
                    Delta = string.Empty,
                    IsComplete = true,
                    TokensUsed = usageMetadata.TotalTokenCount,
                    PromptTokens = usage.Prompt,
                    CompletionTokens = usage.Completion,
                    ReasoningTokens = usage.Reasoning,
                    CachedPromptTokens = usage.Cached,
                    ChoiceIndex = 0,
                    NativeChunk = response
                };
            }
            yield break;
        }

        foreach (var candidate in response.Candidates)
        {
            // A candidate without parts still matters when it carries the finish reason (MAX_TOKENS, SAFETY...).
            if (candidate.Content?.Parts == null && !candidate.FinishReason.HasValue) continue;

            var isComplete = candidate.FinishReason.HasValue;
            var choiceIndex = candidate.Index ?? 0;
            var emittedAnyPart = false;

            // Built once per candidate, in the same Part order iterated below, so each entry can
            // be matched to the single Part it describes instead of being attached to every text
            // chunk of the candidate (which used to make the caller's argument accumulator
            // concatenate the same tool-call JSON once per text chunk).
            var toolCallUpdates = ExtractToolCallUpdates(candidate, toolCallCounters, choiceIndex);
            var toolCallUpdateIndex = 0;

            // Process parts individually to separate Thinking from Text
            foreach (var part in candidate.Content?.Parts ?? [])
            {
                // Thinking status, useful when diagnosing a candidate that mixes thinking, text,
                // and function calls.
                _logger.LogDebug("Gemini Part: IsThinking={IsThinking}, HasThoughtProp={HasProperty}, Snippet={Snippet}...",
                   part.Thought ?? false,
                   part.Thought.HasValue,
                   part.Text?.Substring(0, Math.Min(part.Text?.Length ?? 0, 40)).Replace("\n", "\\n"));

                if (!string.IsNullOrEmpty(part.Text))
                {
                    yield return new LlmStreamChunk
                    {
                        Delta = part.Text,
                        IsThinking = part.Thought ?? false,
                        IsComplete = isComplete,
                        FinishReason = MapFinishReason(candidate.FinishReason),
                        RawFinishReason = candidate.FinishReason?.ToString(),
                        TokensUsed = usageMetadata?.TotalTokenCount,
                        PromptTokens = usage.Prompt,
                        CompletionTokens = usage.Completion,
                        ReasoningTokens = usage.Reasoning,
                        CachedPromptTokens = usage.Cached,
                        ChoiceIndex = choiceIndex,
                        NativeChunk = response
                    };
                    emittedAnyPart = true;
                }
                else if (part.FunctionCall != null && toolCallUpdates != null && toolCallUpdateIndex < toolCallUpdates.Count)
                {
                    yield return new LlmStreamChunk
                    {
                        Delta = string.Empty,
                        IsThinking = false,
                        IsComplete = isComplete,
                        FinishReason = MapFinishReason(candidate.FinishReason),
                        RawFinishReason = candidate.FinishReason?.ToString(),
                        TokensUsed = usageMetadata?.TotalTokenCount,
                        PromptTokens = usage.Prompt,
                        CompletionTokens = usage.Completion,
                        ReasoningTokens = usage.Reasoning,
                        CachedPromptTokens = usage.Cached,
                        ToolCallUpdates = [toolCallUpdates[toolCallUpdateIndex]],
                        ChoiceIndex = choiceIndex,
                        NativeChunk = response
                    };
                    toolCallUpdateIndex++;
                    emittedAnyPart = true;
                }
            }

            // Defensive fallback: should not trigger in practice, since every FunctionCall part is
            // now handled above, but avoids silently dropping tool calls if a future SDK shape ever
            // has Parts that ExtractToolCallUpdates counts but the loop above didn't emit.
            if (!emittedAnyPart && toolCallUpdates is { Count: > 0 })
            {
                yield return new LlmStreamChunk
                {
                    Delta = string.Empty,
                    IsThinking = false,
                    IsComplete = isComplete,
                    FinishReason = MapFinishReason(candidate.FinishReason),
                    RawFinishReason = candidate.FinishReason?.ToString(),
                    TokensUsed = usageMetadata?.TotalTokenCount,
                    PromptTokens = usage.Prompt,
                    CompletionTokens = usage.Completion,
                    ReasoningTokens = usage.Reasoning,
                    CachedPromptTokens = usage.Cached,
                    ToolCallUpdates = toolCallUpdates,
                    ChoiceIndex = choiceIndex,
                    NativeChunk = response
                };
                emittedAnyPart = true;
            }

            // The finish reason and usage must not depend on the last chunk carrying text: a closing
            // chunk with no parts (or empty text) used to emit nothing, so the consumer assumed Stop.
            if (isComplete && !emittedAnyPart)
            {
                yield return new LlmStreamChunk
                {
                    Delta = string.Empty,
                    IsThinking = false,
                    IsComplete = true,
                    FinishReason = MapFinishReason(candidate.FinishReason),
                    RawFinishReason = candidate.FinishReason?.ToString(),
                    TokensUsed = usageMetadata?.TotalTokenCount,
                    PromptTokens = usage.Prompt,
                    CompletionTokens = usage.Completion,
                    ReasoningTokens = usage.Reasoning,
                    CachedPromptTokens = usage.Cached,
                    ChoiceIndex = choiceIndex,
                    NativeChunk = response
                };
            }
        }
    }

    private static LlmFinishReason? MapFinishReason(Google.GenAI.Types.FinishReason? reason)
    {
        if (reason == null) return null;

        return reason switch
        {
            Google.GenAI.Types.FinishReason.STOP => LlmFinishReason.Stop,
            Google.GenAI.Types.FinishReason.MAX_TOKENS => LlmFinishReason.Length,
            Google.GenAI.Types.FinishReason.SAFETY => LlmFinishReason.ContentFilter,
            Google.GenAI.Types.FinishReason.RECITATION => LlmFinishReason.ContentFilter,
            Google.GenAI.Types.FinishReason.MALFORMED_FUNCTION_CALL => LlmFinishReason.Other,
            Google.GenAI.Types.FinishReason.UNEXPECTED_TOOL_CALL => LlmFinishReason.Other,
            _ => LlmFinishReason.Other
        };
    }

    private static List<ToolCallUpdate>? ExtractToolCallUpdates(
        Candidate candidate, Dictionary<int, int> toolCallCounters, int choiceIndex)
    {
        if (candidate.Content?.Parts == null)
        {
            return null;
        }

        var functionCalls = candidate.Content.Parts
            .Where(p => p.FunctionCall != null)
            .Select(p => new ToolCallUpdate
            {
                // Per-stream counter, not the position inside this chunk; unique id like the non-streaming path.
                Index = NextToolCallIndex(toolCallCounters, choiceIndex),
                ToolCallId = $"call_{p.FunctionCall!.Name}_{Guid.NewGuid():N}",
                FunctionName = p.FunctionCall!.Name,
                // Args is a Dictionary: ToString() yields the CLR type name, not JSON. Reuse the
                // same conversion as the non-streaming path so the args round-trip as JSON.
                FunctionArgumentsUpdate = p.FunctionCall.ToFrameworkToolCall().Arguments,
                // Keep the whole Part, not just the FunctionCall: Gemini 3 requires the
                // thoughtSignature to be echoed back and it lives on the Part, not the call.
                Native = p.ToNativeToolCallObject()
            })
            .ToList();

        return functionCalls.Count > 0 ? functionCalls : null;
    }

    private static int NextToolCallIndex(Dictionary<int, int> counters, int choiceIndex)
    {
        var next = counters.GetValueOrDefault(choiceIndex);
        counters[choiceIndex] = next + 1;
        return next;
    }

    // Cost used to be computed here from the request profile. Pricing now lives on LlmProvider and
    // is applied by BaseLlmStep once the call returns, so every provider is priced the same way.
}
