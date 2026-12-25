using AITaskAgent.LLM.Configuration;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OddAgent;

/// <summary>The roles of the package's <c>config.json</c> (each one has a model marker <c>MODEL_&lt;ROLE&gt;</c> there).</summary>
public static class OddRoles
{
    public const string Triage = "Triage";
    public const string Explorer = "Explorer";
    public const string Planner = "Planner";
    public const string Scribe = "Scribe";
    public const string Coder = "Coder";
    public const string Verifier = "Verifier";
    public const string Reporter = "Reporter";

    /// <summary>All of them, in the order of the flow.</summary>
    public static IReadOnlyList<string> All { get; } = [Triage, Explorer, Planner, Scribe, Coder, Verifier, Reporter];

    /// <summary>The placeholder <c>config.json</c> carries instead of a model name.</summary>
    public static string Marker(string role) => "MODEL_" + role.ToUpperInvariant();
}

/// <summary>Price of a model in USD per million tokens (what <c>LlmProvider.CalculateCost</c> reads from <c>Models</c>). Operator-supplied: verify it against the provider's price list.</summary>
public sealed class OddModelPrice
{
    /// <summary>Price of a million prompt tokens.</summary>
    public decimal InputPerMillion { get; set; }

    /// <summary>Price of a million completion tokens.</summary>
    public decimal OutputPerMillion { get; set; }

    /// <summary>Price of a million prompt tokens served from the provider's cache; null bills them at <see cref="InputPerMillion"/>.</summary>
    public decimal? CachedInputPerMillion { get; set; }
}

/// <summary>A configuration error with a message meant to be shown to whoever edits the settings (it never contains the API key).</summary>
public sealed class OddConfigurationException(string message) : Exception(message);

/// <summary>
/// What a deployment decides without editing the package's <c>config.json</c>: provider, models per role and the cost cap. It replaces the
/// <c>MODEL_*</c> markers and the provider of <c>config.json</c> when the runtime loads it (<see cref="OddRuntime"/>); the framework's
/// own configuration (<c>AITaskAgent:LlmProviders</c> bound to <c>LlmEnvironment</c>) does the rest, including expanding <c>${VAR}</c>.
/// </summary>
/// <remarks>
/// Sources, from lowest to highest priority: the package's <c>config.json</c>, the JSON file (<c>odd.settings.json</c>, see
/// <c>odd.settings.example.json</c>) and the environment variables of <see cref="Load"/>. The API key is never read from the file (a
/// file that carries <c>apiKey</c> is rejected) and the effective settings never print it: the file names the variable
/// (<see cref="ApiKeyEnvVar"/>) and the framework reads the value when it binds the provider.
/// </remarks>
public sealed class OddSettings
{
    /// <summary>Environment variable of the provider's service type.</summary>
    public const string EnvServiceType = "ODD_LLM_SERVICE_TYPE";

    /// <summary>Environment variable of the provider's endpoint.</summary>
    public const string EnvBaseUrl = "ODD_LLM_BASE_URL";

    /// <summary>Environment variable of the model of the roles nobody names.</summary>
    public const string EnvDefaultModel = "ODD_MODEL_DEFAULT";

    /// <summary>Environment variable of the cost cap.</summary>
    public const string EnvMaxCostUsd = "ODD_MAX_COST_USD";

    /// <summary>Environment variable of the opt-out that allows a cost cap with models that have no price.</summary>
    public const string EnvAllowUnpricedModels = "ODD_ALLOW_UNPRICED_MODELS";

    /// <summary>Environment variable of the verifier opt-out.</summary>
    public const string EnvAllowSameVerifierModel = "ODD_ALLOW_SAME_VERIFIER_MODEL";

    /// <summary>Environment variable of the default step timeout in minutes (<see cref="StepTimeoutMinutes"/>).</summary>
    public const string EnvStepTimeoutMinutes = "ODD_STEP_TIMEOUT_MINUTES";

    /// <summary>Environment variable of the pipeline (whole turn) timeout in minutes (<see cref="PipelineTimeoutMinutes"/>).</summary>
    public const string EnvPipelineTimeoutMinutes = "ODD_PIPELINE_TIMEOUT_MINUTES";

    /// <summary>Default of <see cref="StepTimeoutMinutes"/>.</summary>
    public const double DefaultStepTimeoutMinutes = 30;

    /// <summary>Default of <see cref="PipelineTimeoutMinutes"/>.</summary>
    public const double DefaultPipelineTimeoutMinutes = 60;

    /// <summary>The largest timeout accepted, in minutes (14 days): above that the value is almost certainly a mistake; 0 is the way to say "no limit".</summary>
    public const double MaxTimeoutMinutes = 14 * 24 * 60;

    /// <summary>Environment variable of the model of one role:<c>ODD_MODEL_TRIAGE</c>, <c>ODD_MODEL_CODER</c>...</summary>
    public static string EnvModel(string role) => "ODD_MODEL_" + role.ToUpperInvariant();

    /// <summary><c>ILlmService.Name</c> of the provider: <c>openai</c>, <c>openrouter</c> or <c>azure-openai</c>. Null keeps the one of <c>config.json</c>.</summary>
    public string? ServiceType { get; set; }

    /// <summary>Endpoint of the provider. Null keeps the one of <c>config.json</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// <c>api-version</c> of the provider; mandatory for <c>azure-openai</c> (the endpoint is built from the deployment name and this version).
    /// Null keeps the one of <c>config.json</c>.
    /// </summary>
    public string? ApiVersion { get; set; }

    /// <summary>
    /// Inference settings merged over the provider's <c>Inference</c> block of <c>config.json</c> (same keys as the framework's provider configuration:
    /// <c>UseMaxCompletionTokens</c>, <c>RequestTimeoutSeconds</c>, <c>Options</c> with <c>reasoning_effort</c>...). Objects are merged key by key; anything
    /// else replaces. Null leaves the block as it is. Never carries secrets.
    /// </summary>
    public JsonObject? Inference { get; set; }

    /// <summary>Name of the environment variable that holds the API key (never the key itself).</summary>
    public string ApiKeyEnvVar { get; set; } = "ODD_LLM_API_KEY";

    /// <summary>
    /// The API key when the host already has it in memory (a secret store, a test). Never read from the JSON file, never written, never
    /// part of any message. When null the framework reads <see cref="ApiKeyEnvVar"/>.
    /// </summary>
    [JsonIgnore]
    public string? ApiKey { get; set; }

    /// <summary>Model of the roles that <see cref="Models"/> does not name.</summary>
    public string? DefaultModel { get; set; }

    /// <summary>Model per role (<see cref="OddRoles"/>), case-insensitive. Every role needs one, from here or from <see cref="DefaultModel"/>.</summary>
    public Dictionary<string, string> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Price per model name (case-insensitive), applied to the provider when the settings are bound. Without a price a model's calls cost "unknown", the
    /// cost guard adds nothing and the cap never acts, so <see cref="MaxCostUsd"/> &gt; 0 requires a price for the model of every role unless
    /// <see cref="AllowUnpricedModels"/> says otherwise.
    /// </summary>
    public Dictionary<string, OddModelPrice> Prices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Explicit opt-out: accept a cost cap although some model has no price (the cap then only counts what is priced). Off by default.</summary>
    public bool AllowUnpricedModels { get; set; }

    /// <summary>Lets Verifier use the same model as Coder. Off by default: an author does not verify its own work.</summary>
    public bool AllowSameVerifierModel { get; set; }

    /// <summary>Cost cap of a run in USD (<see cref="CostGuardMiddleware"/>); 0 means no cap.</summary>
    public decimal MaxCostUsd { get; set; }

    /// <summary>
    /// Time limit, in minutes, of ONE step of the workflow (<c>AITaskAgent:Timeouts:DefaultStepTimeout</c>): a model call with its tool loop, a script, a
    /// command. The framework's own default is 10 minutes, which can be short for a model that loops over tools. The composite steps of the package that wrap long
    /// work (<c>front</c>, <c>proceed</c>, <c>work</c>, <c>work_batch</c>...) declare no limit of their own in <c>workflow.yaml</c>: the pipeline limit covers them.
    /// 0 means no limit.
    /// </summary>
    public double StepTimeoutMinutes { get; set; } = DefaultStepTimeoutMinutes;

    /// <summary>
    /// Time limit, in minutes, of a whole run of the workflow (<c>AITaskAgent:Timeouts:DefaultPipelineTimeout</c>); the framework's default is 60 minutes. A host that has
    /// its own turn limit (<c>OddHost:TurnTimeoutMinutes</c>) should keep it at or below this value: <see cref="TurnTimeoutWarning"/> says when it is not. 0 means no limit.
    /// </summary>
    public double PipelineTimeoutMinutes { get; set; } = DefaultPipelineTimeoutMinutes;

    /// <summary>
    /// Reads <paramref name="jsonPath"/> (null: no file) and applies the environment variables on top.
    /// </summary>
    /// <param name="jsonPath">Path of <c>odd.settings.json</c>; a path that is given but does not exist is an error.</param>
    /// <param name="environment">Reader of environment variables; defaults to the process's. Injectable for tests.</param>
    public static OddSettings Load(string? jsonPath = null, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        OddSettings settings = new();

        if (jsonPath != null)
        {
            if (!File.Exists(jsonPath))
            {
                throw new OddConfigurationException($"The settings file '{jsonPath}' does not exist.");
            }

            settings = FromJson(File.ReadAllText(jsonPath), jsonPath);
        }

        settings.ApplyEnvironment(environment);
        return settings;
    }

    /// <summary>Parses the text of a settings file (no environment). Unknown keys and <c>apiKey</c> are errors.</summary>
    public static OddSettings FromJson(string json, string origin = "settings")
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException e)
        {
            throw new OddConfigurationException($"{origin} is not valid JSON: {e.Message}");
        }

        if (root is not JsonObject obj)
        {
            throw new OddConfigurationException($"{origin} must be a JSON object.");
        }

        if (obj.Any(p => string.Equals(p.Key, nameof(ApiKey), StringComparison.OrdinalIgnoreCase)))
        {
            throw new OddConfigurationException(
                $"{origin} carries 'apiKey': the key must not be written to disk. Put it in an environment variable and name it with 'apiKeyEnvVar' (default {new OddSettings().ApiKeyEnvVar}).");
        }

        try
        {
            OddSettings parsed = obj.Deserialize<OddSettings>(new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            }) ?? new OddSettings();

            // The serializer replaces the dictionary with a case-sensitive one.
            parsed.Models = new Dictionary<string, string>(parsed.Models ?? [], StringComparer.OrdinalIgnoreCase);
            parsed.Prices = new Dictionary<string, OddModelPrice>(parsed.Prices ?? [], StringComparer.OrdinalIgnoreCase);
            return parsed;
        }
        catch (JsonException e)
        {
            throw new OddConfigurationException($"{origin} is not a valid settings object: {e.Message}");
        }
    }

    private void ApplyEnvironment(Func<string, string?> env)
    {
        static string? Get(Func<string, string?> env, string name) => env(name) is { Length: > 0 } v ? v : null;

        ServiceType = Get(env, EnvServiceType) ?? ServiceType;
        BaseUrl = Get(env, EnvBaseUrl) ?? BaseUrl;
        DefaultModel = Get(env, EnvDefaultModel) ?? DefaultModel;
        foreach (string role in OddRoles.All)
        {
            if (Get(env, EnvModel(role)) is { } model)
            {
                Models[role] = model;
            }
        }

        if (Get(env, EnvMaxCostUsd) is { } cost)
        {
            MaxCostUsd = decimal.TryParse(cost, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed)
                ? parsed
                : throw new OddConfigurationException($"{EnvMaxCostUsd} must be a decimal number in USD (for example 5 or 2.5).");
        }

        StepTimeoutMinutes = ReadMinutes(env, EnvStepTimeoutMinutes, StepTimeoutMinutes);
        PipelineTimeoutMinutes = ReadMinutes(env, EnvPipelineTimeoutMinutes, PipelineTimeoutMinutes);

        if (Get(env, EnvAllowUnpricedModels) is { } unpriced)
        {
            AllowUnpricedModels = bool.TryParse(unpriced, out bool parsed)
                ? parsed
                : throw new OddConfigurationException($"{EnvAllowUnpricedModels} must be true or false.");
        }

        if (Get(env, EnvAllowSameVerifierModel) is { } allow)
        {
            AllowSameVerifierModel = bool.TryParse(allow, out bool parsed)
                ? parsed
                : throw new OddConfigurationException($"{EnvAllowSameVerifierModel} must be true or false.");
        }
    }

    private static double ReadMinutes(Func<string, string?> env, string name, double current)
    {
        if (env(name) is not { Length: > 0 } text)
        {
            return current;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes)
            ? minutes
            : throw new OddConfigurationException($"{name} must be a number of minutes (for example 30 or 1.5; 0 means no limit).");
    }

    /// <summary>The model a role gets from these settings, or null when no source names one (<c>config.json</c> keeps its marker).</summary>
    public string? ModelOf(string role)
        => Models.TryGetValue(role, out string? m) && !string.IsNullOrWhiteSpace(m) ? m : string.IsNullOrWhiteSpace(DefaultModel) ? null : DefaultModel;

    /// <summary>
    /// Checks what can be checked without the package: the cap is not negative, every key of <see cref="Models"/> is a role and, when both
    /// are known, Verifier differs from Coder. <see cref="OddRuntime"/> checks the pair again with the models the roles end up with.
    /// </summary>
    /// <exception cref="OddConfigurationException">With a message that says which setting to change.</exception>
    public void Validate()
    {
        if (MaxCostUsd < 0)
        {
            throw new OddConfigurationException("MaxCostUsd cannot be negative (0 means no cap).");
        }

        CheckMinutes(StepTimeoutMinutes, "stepTimeoutMinutes");
        CheckMinutes(PipelineTimeoutMinutes, "pipelineTimeoutMinutes");

        foreach ((string model, OddModelPrice price) in Prices)
        {
            if (price is null || price.InputPerMillion < 0 || price.OutputPerMillion < 0 || price.CachedInputPerMillion < 0)
            {
                throw new OddConfigurationException($"The price of '{model}' is missing or negative (inputPerMillion, outputPerMillion and cachedInputPerMillion are USD per million tokens, never below 0).");
            }
        }

        foreach (string role in Models.Keys)
        {
            if (!OddRoles.All.Contains(role, StringComparer.OrdinalIgnoreCase))
            {
                throw new OddConfigurationException($"'{role}' is not a role of the package. Roles: {string.Join(", ", OddRoles.All)}.");
            }
        }

        CheckVerifierDiffersFromCoder(ModelOf(OddRoles.Verifier), ModelOf(OddRoles.Coder));
    }

    private static void CheckMinutes(double minutes, string name)
    {
        if (double.IsNaN(minutes) || double.IsInfinity(minutes) || minutes < 0 || minutes > MaxTimeoutMinutes)
        {
            throw new OddConfigurationException(
                $"{name} must be between 0 and {MaxTimeoutMinutes.ToString("0", CultureInfo.InvariantCulture)} minutes (0 means no limit); it is {minutes.ToString(CultureInfo.InvariantCulture)}.");
        }
    }

    /// <summary>The engine's timeout for a value of these settings: <see cref="Timeout.InfiniteTimeSpan"/> for 0, otherwise that many minutes.</summary>
    public static TimeSpan ToTimeout(double minutes) => minutes == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(minutes);

    /// <summary>The effective step limit (<see cref="ToTimeout"/> of <see cref="StepTimeoutMinutes"/>).</summary>
    [JsonIgnore]
    public TimeSpan StepTimeout => ToTimeout(StepTimeoutMinutes);

    /// <summary>The effective pipeline limit (<see cref="ToTimeout"/> of <see cref="PipelineTimeoutMinutes"/>).</summary>
    [JsonIgnore]
    public TimeSpan PipelineTimeout => ToTimeout(PipelineTimeoutMinutes);

    /// <summary>
    /// A warning when a host's own turn limit is longer than the engine's pipeline limit: the engine would cut the turn first, with its own message and
    /// before the host's, so the host's value would never be the one that acts. Null when there is nothing to say.
    /// </summary>
    /// <param name="turnTimeout">The host's per-turn limit (<c>OddHost:TurnTimeoutMinutes</c>).</param>
    public string? TurnTimeoutWarning(TimeSpan turnTimeout)
        => PipelineTimeout != Timeout.InfiniteTimeSpan && turnTimeout > PipelineTimeout
            ? $"The host's turn limit ({turnTimeout.TotalMinutes.ToString("0.##", CultureInfo.InvariantCulture)} min) is longer than pipelineTimeoutMinutes "
              + $"({PipelineTimeoutMinutes.ToString("0.##", CultureInfo.InvariantCulture)} min): the engine cuts a turn first, so the turn limit never acts. "
              + $"Raise pipelineTimeoutMinutes (or {EnvPipelineTimeoutMinutes}) or lower the turn limit."
            : null;

    private void CheckVerifierDiffersFromCoder(string? verifier, string? coder)
    {
        if (!AllowSameVerifierModel && verifier != null && coder != null && string.Equals(verifier, coder, StringComparison.OrdinalIgnoreCase))
        {
            throw new OddConfigurationException(
                $"Verifier and Coder use the same model ('{verifier}'): a verifier that shares the author's model shares its blind spots. "
                + $"Give Verifier another model (Models.Verifier or {EnvModel(OddRoles.Verifier)}), or set AllowSameVerifierModel to true ({EnvAllowSameVerifierModel}=true) to accept it explicitly.");
        }
    }

    /// <summary>
    /// Applies the settings to the package's <c>config.json</c> (returns a copy; the file is not touched): provider, API key reference and the
    /// models of the roles (each role is the LLM profile of its name). A package written with the former keys (<c>Roles</c>, <c>DefaultRole</c>)
    /// is migrated in the copy first (<see cref="LlmEnvironmentMigrator"/>), so the copy always uses <c>Profiles</c> and <c>DefaultProfile</c>.
    /// </summary>
    /// <param name="config">The parsed <c>config.json</c>.</param>
    /// <param name="injectedServiceType">When the host injects an <c>ILlmService</c>, its <c>Name</c>: the provider then points at it and no API key is needed.</param>
    internal JsonObject ApplyTo(JsonObject config, string? injectedServiceType)
    {
        Validate();
        JsonObject result = (JsonObject)config.DeepClone();
        LlmEnvironmentMigrator.Migrate(result);
        JsonObject providers = result["Providers"]?.AsObject() ?? throw new OddConfigurationException("config.json has no Providers.");
        JsonObject roles = result[LlmEnvironmentMigrator.ProfilesKey]?.AsObject() ?? throw new OddConfigurationException("config.json has no Profiles.");

        foreach ((string name, JsonNode? node) in providers)
        {
            JsonObject provider = node?.AsObject() ?? throw new OddConfigurationException($"Provider '{name}' of config.json is not an object.");
            if (injectedServiceType != null)
            {
                provider["ServiceType"] = injectedServiceType;
                provider["ApiKey"] = "injected";
                continue;
            }

            if (ServiceType != null)
            {
                provider["ServiceType"] = ServiceType;
            }

            if (BaseUrl != null)
            {
                provider["BaseUrl"] = BaseUrl;
            }

            if (ApiVersion != null)
            {
                provider["ApiVersion"] = ApiVersion;
            }

            if (Inference != null)
            {
                JsonObject inference = provider["Inference"] as JsonObject ?? [];
                provider["Inference"] = inference;
                MergeInto(inference, Inference);
            }

            if (string.Equals(provider["ServiceType"]?.GetValue<string>() ?? name, "azure-openai", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(provider["ApiVersion"]?.GetValue<string>()))
            {
                throw new OddConfigurationException("ServiceType 'azure-openai' needs 'apiVersion' (for example \"2024-08-01-preview\") and 'baseUrl' (the resource endpoint); the model of each role is the deployment name.");
            }

            if (ApiKey != null)
            {
                provider["ApiKey"] = ApiKey;
            }
            else
            {
                if (Environment.GetEnvironmentVariable(ApiKeyEnvVar) is not { Length: > 0 })
                {
                    throw new OddConfigurationException($"The environment variable {ApiKeyEnvVar} (the API key of the provider) is not defined.");
                }

                // The framework expands ${VAR} when it binds the provider: the value is never in this tree, in a log or on disk.
                provider["ApiKey"] = "${" + ApiKeyEnvVar + "}";
            }
        }

        List<string> missing = [];
        foreach ((string role, JsonNode? node) in roles)
        {
            JsonObject r = node?.AsObject() ?? throw new OddConfigurationException($"Profile '{role}' of config.json is not an object.");
            string? model = ModelOf(role);
            if (model != null)
            {
                r["Model"] = model;
            }
            else if (r["Model"]?.GetValue<string>() is not { } current || current == OddRoles.Marker(role))
            {
                missing.Add(role);
            }
        }

        if (missing.Count > 0)
        {
            throw new OddConfigurationException(
                $"No model configured for: {string.Join(", ", missing)}. Set 'models' (or 'defaultModel') in odd.settings.json, or the variables "
                + string.Join(", ", missing.Select(EnvModel)) + $" (or {EnvDefaultModel}).");
        }

        CheckVerifierDiffersFromCoder(roles[OddRoles.Verifier]?["Model"]?.GetValue<string>(), roles[OddRoles.Coder]?["Model"]?.GetValue<string>());
        ApplyPrices(providers, roles, injectedServiceType);
        return result;
    }

    private static void MergeInto(JsonObject target, JsonObject source)
    {
        foreach ((string key, JsonNode? value) in source)
        {
            if (value is JsonObject child && target[key] is JsonObject existing)
            {
                MergeInto(existing, child);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }

    /// <summary>
    /// Writes <see cref="Prices"/> as the <c>Models</c> of every provider (the shape <c>LlmProvider.CalculateCost</c> reads) and, when a cap is set,
    /// refuses a role whose model has no price: the guard counts only priced calls, so an unpriced model would run without any cap.
    /// A host that injects its own <c>ILlmService</c> prices its calls itself, so the check does not apply to it.
    /// </summary>
    private void ApplyPrices(JsonObject providers, JsonObject roles, string? injectedServiceType)
    {
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string _, JsonNode? node) in roles)
        {
            if (node?["Model"]?.GetValue<string>() is { } model)
            {
                used.Add(model);
            }
        }

        if (injectedServiceType == null && MaxCostUsd > 0 && !AllowUnpricedModels)
        {
            string[] unpriced = [.. used.Where(m => !Prices.ContainsKey(m)).Order(StringComparer.OrdinalIgnoreCase)];
            if (unpriced.Length > 0)
            {
                throw new OddConfigurationException(
                    $"MaxCostUsd is {MaxCostUsd.ToString("0.####", CultureInfo.InvariantCulture)} but these models have no price: {string.Join(", ", unpriced)}. "
                    + "Without a price their calls cost 'unknown' and the cap would never act. Add them under 'prices' (inputPerMillion, outputPerMillion) in odd.settings.json, "
                    + $"or set AllowUnpricedModels to true ({EnvAllowUnpricedModels}=true) to accept a cap that only counts priced models.");
            }
        }

        if (Prices.Count == 0)
        {
            return;
        }

        foreach ((string _, JsonNode? node) in providers)
        {
            JsonObject provider = node!.AsObject();
            JsonArray models = [];
            if (provider["Models"] is JsonArray existing)
            {
                foreach (JsonNode? entry in existing)
                {
                    if (entry?["Name"]?.GetValue<string>() is { } name && !Prices.ContainsKey(name))
                    {
                        models.Add(entry.DeepClone());
                    }
                }
            }

            foreach ((string name, OddModelPrice price) in Prices)
            {
                JsonObject entry = new()
                {
                    ["Name"] = name,
                    ["InputPricePerMillion"] = price.InputPerMillion,
                    ["OutputPricePerMillion"] = price.OutputPerMillion
                };
                if (price.CachedInputPerMillion is { } cached)
                {
                    entry["CachedInputPricePerMillion"] = cached;
                }

                models.Add(entry);
            }

            provider["Models"] = models;
        }
    }
}
