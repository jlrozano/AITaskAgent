using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenAILLmService;

/// <summary>
/// Prices of the Azure OpenAI models from the public Azure Retail Prices API
/// (<c>GET https://prices.azure.com/api/retail/prices</c>, no key). Only the region and fixed filters are sent: never the
/// resource's endpoint, key or deployment names.
/// </summary>
/// <remarks>
/// <para>How the API shows the models (checked against the live API on 2026-12-15): the meters of product
/// <c>Azure OpenAI*</c> (service <c>Foundry Models</c>), one per region, model, kind and deployment type, with a
/// <c>meterName</c> in a free abbreviated style, for example <c>gpt 4.1 mini Inp glbl Tokens</c>,
/// <c>GPT 5 Mini cchd Inpt DZone 1M Tokens</c>, <c>GPT 5.1 cd inp Dz 1M Tokens</c> or <c>gpt-5-codex-out-glbl Tokens</c>, and a
/// <c>unitOfMeasure</c> of <c>1K</c> or <c>1M</c> tokens.</para>
/// <para>Criterion, conservative on purpose: the meter name is cut into words; one word must give the kind
/// (input <c>inp/inpt/input</c>, output <c>out/outp/outpt/opt/output</c>; input with <c>cd/cchd/ccchd/cached</c> is cached
/// input) and one the deployment type (<c>glbl/gl</c>: Global, <c>dz/dzone/data zone</c>: DataZone, <c>regnl</c>: Regional).
/// A meter of another offer (priority processing <c>pp</c>, batch, fine-tuning, flex, long context, cache writes,
/// realtime/audio/image...) is left out. What remains, without <c>gpt</c>, dots and separators, is the model key
/// (<c>gpt 4.1 mini</c> → <c>41mini</c>), compared with the same key of the deployment's <c>model</c>. A model, kind and
/// deployment type with two different prices is ambiguous and gets no price; nothing is ever guessed.</para>
/// </remarks>
internal sealed class AzureRetailPrices
{
    /// <summary>Option of the provider: the Azure region whose prices are used.</summary>
    internal const string RegionKey = "PricingRegion";

    /// <summary>Option of the provider: the deployment type whose prices are used (Global, DataZone or Regional).</summary>
    internal const string DeploymentTypeKey = "PricingDeploymentType";

    internal const string DefaultRegion = "eastus";
    internal const string Global = "Global";
    internal const string DataZone = "DataZone";
    internal const string Regional = "Regional";

    internal const string Endpoint = "https://prices.azure.com/api/retail/prices";

    /// <summary>Most pages read (a region has about 1,500 meters of Azure OpenAI: 2 pages of 1,000).</summary>
    internal const int MaxPages = 10;

    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);
    internal static readonly TimeSpan FailureCacheLifetime = TimeSpan.FromMinutes(10);

    /// <summary>The instance the services use: it caches only what it reads through the shared handler.</summary>
    internal static AzureRetailPrices Shared { get; } = new();

    private static readonly Regex RegionPattern = new("^[a-z0-9]{2,40}$", RegexOptions.CultureInvariant);

    // Regions recognised in a host name (for example westeurope.api.cognitive.microsoft.com).
    private static readonly HashSet<string> KnownRegions = new(StringComparer.Ordinal)
    {
        "eastus", "eastus2", "westus", "westus2", "westus3", "centralus", "northcentralus", "southcentralus", "westcentralus",
        "canadaeast", "canadacentral", "brazilsouth", "northeurope", "westeurope", "uksouth", "ukwest", "francecentral",
        "germanywestcentral", "switzerlandnorth", "switzerlandwest", "norwayeast", "swedencentral", "polandcentral",
        "italynorth", "spaincentral", "japaneast", "japanwest", "koreacentral", "australiaeast", "southeastasia",
        "eastasia", "southindia", "centralindia", "westindia", "uaenorth", "southafricanorth", "qatarcentral"
    };

    private static readonly HashSet<string> InputWords = new(StringComparer.Ordinal) { "inp", "inpt", "input" };
    private static readonly HashSet<string> OutputWords = new(StringComparer.Ordinal) { "out", "outp", "outpt", "opt", "output" };
    private static readonly HashSet<string> CachedWords = new(StringComparer.Ordinal) { "cd", "cchd", "ccchd", "cached" };
    private static readonly HashSet<string> GlobalWords = new(StringComparer.Ordinal) { "glbl", "gl", "global" };
    private static readonly HashSet<string> DataZoneWords = new(StringComparer.Ordinal) { "dz", "dzone", "datazone" };
    private static readonly HashSet<string> RegionalWords = new(StringComparer.Ordinal) { "regnl", "rgnl", "regional" };
    private static readonly HashSet<string> NeutralWords = new(StringComparer.Ordinal) { "gpt", "tokens", "1k", "1m", "std", "shortco", "shco" };
    private static readonly HashSet<string> OtherOfferWords = new(StringComparer.Ordinal)
    {
        "pp", "batch", "ft", "flex", "fl", "training", "hosting", "dev", "wr", "cdwr12h", "12hr", "12h", "longco", "loco",
        "rt", "realtime", "aud", "audio", "img", "image", "provisioned", "ptu"
    };

    private readonly Func<DateTimeOffset> clock;
    private readonly bool cacheCustomHandlers;
    private readonly ConcurrentDictionary<string, (DateTimeOffset Until, IReadOnlyList<Meter>? Meters)> cache = new(StringComparer.Ordinal);

    /// <param name="clock">Time source of the cache (tests); null: the system clock.</param>
    /// <param name="cacheCustomHandlers">Also cache what is read through a request's own handler (tests).</param>
    internal AzureRetailPrices(Func<DateTimeOffset>? clock = null, bool cacheCustomHandlers = false)
    {
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.cacheCustomHandlers = cacheCustomHandlers;
    }

    /// <summary>A priced meter: model key, kind (input, output, cached), deployment type and USD per million tokens.</summary>
    internal sealed record Meter(string ModelKey, string Kind, string DeploymentType, decimal PerMillion);

    internal const string KindInput = "input";
    internal const string KindOutput = "output";
    internal const string KindCached = "cached";

    /// <summary>
    /// <paramref name="models"/> with the prices of their underlying model (the <c>DisplayName</c> the deployment
    /// listing fills, else the name). Any failure of the prices API leaves the list as it is.
    /// </summary>
    internal async Task<IReadOnlyList<LlmModelInfo>> AddPricesAsync(
        IReadOnlyList<LlmModelInfo> models, LlmModelListRequest request, CancellationToken cancellationToken)
    {
        if (models.Count == 0)
            return models;

        string? region = RegionOf(request);
        string? deploymentType = DeploymentTypeOf(request);
        if (region is null || deploymentType is null)
            return models;

        IReadOnlyList<Meter>? meters = await MetersAsync(region, request, cancellationToken).ConfigureAwait(false);
        if (meters is null || meters.Count == 0)
            return models;

        return [.. models.Select(m => Priced(m, meters, deploymentType))];
    }

    private static LlmModelInfo Priced(LlmModelInfo model, IReadOnlyList<Meter> meters, string deploymentType)
    {
        string key = ModelKeyOf(model.DisplayName ?? model.Name);
        if (key.Length == 0)
            return model;

        decimal? Price(string kind)
        {
            decimal[] prices = [.. meters
                .Where(m => m.ModelKey == key && m.Kind == kind && m.DeploymentType == deploymentType)
                .Select(m => m.PerMillion)
                .Distinct()];
            return prices.Length == 1 ? prices[0] : null;
        }

        return model with
        {
            InputPricePerMillion = Price(KindInput),
            OutputPricePerMillion = Price(KindOutput),
            CachedInputPricePerMillion = Price(KindCached)
        };
    }

    /// <summary>The region of the prices: the option, else one named in the host of BaseUrl, else <see cref="DefaultRegion"/>. Null: an option that is not a region.</summary>
    internal static string? RegionOf(LlmModelListRequest request)
    {
        string? configured = OptionText(request, RegionKey);
        if (configured is not null)
        {
            string region = configured.Trim().ToLowerInvariant().Replace(" ", "", StringComparison.Ordinal);
            return RegionPattern.IsMatch(region) ? region : null;
        }

        if (Uri.TryCreate(request.BaseUrl?.Trim() ?? "", UriKind.Absolute, out Uri? url))
        {
            foreach (string label in url.Host.ToLowerInvariant().Split('.'))
            {
                if (KnownRegions.Contains(label))
                    return label;
            }
        }

        return DefaultRegion;
    }

    /// <summary>The deployment type of the prices: the option, else <see cref="Global"/>. Null: an option that is not one of the three.</summary>
    internal static string? DeploymentTypeOf(LlmModelListRequest request)
    {
        string? configured = OptionText(request, DeploymentTypeKey);
        if (configured is null)
            return Global;

        return configured.Trim().Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "global" => Global,
            "datazone" => DataZone,
            "regional" => Regional,
            _ => null
        };
    }

    private static string? OptionText(LlmModelListRequest request, string key)
    {
        JToken? token = request.Options?.GetValue(key, StringComparison.OrdinalIgnoreCase);
        string? text = LlmModelListHttp.Text(token);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private async Task<IReadOnlyList<Meter>?> MetersAsync(string region, LlmModelListRequest request, CancellationToken cancellationToken)
    {
        bool cacheable = request.Handler is null || cacheCustomHandlers;
        if (cacheable && cache.TryGetValue(region, out var hit) && hit.Until > clock())
            return hit.Meters;

        IReadOnlyList<Meter>? meters = await DownloadAsync(region, request, cancellationToken).ConfigureAwait(false);
        if (cacheable)
            cache[region] = (clock() + (meters is null ? FailureCacheLifetime : CacheLifetime), meters);
        return meters;
    }

    /// <summary>The meters of the region; null when the API fails, times out or answers something unusable.</summary>
    private static async Task<IReadOnlyList<Meter>?> DownloadAsync(string region, LlmModelListRequest request, CancellationToken cancellationToken)
    {
        // Neither the key nor the endpoint of the resource: only the handler and the time limit of the caller.
        LlmModelListRequest anonymous = new() { Handler = request.Handler, Timeout = request.Timeout };
        string filter = "armRegionName eq '" + region + "' and startswith(productName,'Azure OpenAI')";
        Uri? url = new(Endpoint + "?currencyCode='USD'&$filter=" + Uri.EscapeDataString(filter));

        List<Meter> meters = [];
        try
        {
            for (int page = 0; url is not null && page < MaxPages; page++)
            {
                JToken body = await LlmModelListHttp.GetJsonAsync(anonymous, url, null, cancellationToken).ConfigureAwait(false);
                if (body is not JObject root || root["Items"] is not JArray items)
                    return null;

                foreach (JToken item in items)
                {
                    if (ReadMeter(item) is { } meter)
                        meters.Add(meter);
                }

                url = NextPage(LlmModelListHttp.Text(root["NextPageLink"]));
            }
        }
        catch (LlmModelListException)
        {
            return null;
        }

        return meters;
    }

    /// <summary>The next page, only when it is on the same API over https.</summary>
    private static Uri? NextPage(string? link) =>
        Uri.TryCreate(link, UriKind.Absolute, out Uri? next)
        && next.Scheme == Uri.UriSchemeHttps
        && string.Equals(next.Host, "prices.azure.com", StringComparison.OrdinalIgnoreCase)
            ? next
            : null;

    /// <summary>One item of the API as a priced meter, or null when it is not one this class understands.</summary>
    internal static Meter? ReadMeter(JToken item)
    {
        if (item is not JObject meter
            || !string.Equals(LlmModelListHttp.Text(meter["type"]), "Consumption", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(LlmModelListHttp.Text(meter["currencyCode"]) ?? "USD", "USD", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (meter["tierMinimumUnits"] is JValue tier && tier.Type is JTokenType.Integer or JTokenType.Float && tier.Value<decimal>() != 0)
            return null;

        decimal? multiplier = (LlmModelListHttp.Text(meter["unitOfMeasure"]) ?? "").Trim().ToUpperInvariant() switch
        {
            "1K" => 1000m,
            "1M" => 1m,
            _ => null
        };
        if (multiplier is null || meter["retailPrice"] is not JValue { Type: JTokenType.Integer or JTokenType.Float } price)
            return null;

        decimal unitPrice;
        try
        {
            unitPrice = price.Value<decimal>();
        }
        catch (Exception ex) when (ex is OverflowException or FormatException or InvalidCastException)
        {
            return null;
        }

        if (unitPrice < 0)
            return null;

        var parsed = ParseMeterName(LlmModelListHttp.Text(meter["meterName"]) ?? "");
        if (parsed is null)
            return null;

        decimal perMillion = decimal.Parse(
            (unitPrice * multiplier.Value).ToString("G29", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
        return new Meter(parsed.Value.ModelKey, parsed.Value.Kind, parsed.Value.DeploymentType, perMillion);
    }

    /// <summary>Model key, kind and deployment type of a meter name; null when it is not an understood token price.</summary>
    internal static (string ModelKey, string Kind, string DeploymentType)? ParseMeterName(string meterName)
    {
        List<string> words = [.. Words(meterName)];
        // "Data Zone" in two words.
        for (int i = 0; i < words.Count - 1; i++)
        {
            if (words[i] == "data" && words[i + 1] == "zone")
            {
                words[i] = "datazone";
                words.RemoveAt(i + 1);
            }
        }

        string? kind = null, deploymentType = null;
        bool cached = false;
        List<string> model = [];
        foreach (string word in words)
        {
            if (OtherOfferWords.Contains(word))
                return null;
            if (NeutralWords.Contains(word))
                continue;

            string? wordKind = InputWords.Contains(word) ? KindInput : OutputWords.Contains(word) ? KindOutput : null;
            string? wordType = GlobalWords.Contains(word) ? Global : DataZoneWords.Contains(word) ? DataZone : RegionalWords.Contains(word) ? Regional : null;
            if (wordKind is not null)
            {
                if (kind is not null)
                    return null;
                kind = wordKind;
            }
            else if (wordType is not null)
            {
                if (deploymentType is not null)
                    return null;
                deploymentType = wordType;
            }
            else if (CachedWords.Contains(word))
            {
                cached = true;
            }
            else
            {
                model.Add(word);
            }
        }

        if (kind is null || deploymentType is null || model.Count == 0 || (cached && kind != KindInput))
            return null;

        return (string.Concat(model).Replace(".", "", StringComparison.Ordinal), cached ? KindCached : kind, deploymentType);
    }

    /// <summary>The key of a model name as a deployment reports it: <c>gpt-4.1-mini</c> → <c>41mini</c>.</summary>
    internal static string ModelKeyOf(string modelName) =>
        string.Concat(Words(modelName).Where(w => w != "gpt")).Replace(".", "", StringComparison.Ordinal);

    private static IEnumerable<string> Words(string text) =>
        text.ToLowerInvariant().Split([' ', '-', '_', '\t'], StringSplitOptions.RemoveEmptyEntries);
}
