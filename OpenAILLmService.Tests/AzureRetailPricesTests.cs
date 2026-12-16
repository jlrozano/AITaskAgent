using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using OpenAILLmService;
using System.Net;
using System.Text;

namespace OpenAILLmService.Tests;

/// <summary>
/// Prices of the Azure model listing (<see cref="AzureRetailPrices"/>) against a fake handler: no request leaves the
/// process.
/// </summary>
public class AzureRetailPricesTests
{
    private const string Key = "sk-azure-secret";

    private const string Deployments = """
        {"data":[
          {"id":"mini-prod","model":"gpt-4.1-mini","status":"succeeded"},
          {"id":"five","model":"gpt-5.1","status":"succeeded"},
          {"id":"other","model":"some-unknown-model","status":"succeeded"}
        ]}
        """;

    private static string Item(string meter, decimal price, string unit = "1K", string type = "Consumption") =>
        new JObject
        {
            ["currencyCode"] = "USD", ["tierMinimumUnits"] = 0.0, ["retailPrice"] = price, ["unitPrice"] = price,
            ["armRegionName"] = "eastus", ["meterName"] = meter, ["productName"] = "Azure OpenAI", ["unitOfMeasure"] = unit,
            ["type"] = type
        }.ToString();

    private static string Page(string? next, params string[] items) =>
        "{\"Items\":[" + string.Join(",", items) + "],\"NextPageLink\":" + (next is null ? "null" : "\"" + next + "\"") + "}";

    private sealed class RoutingHandler(Func<Uri, (HttpStatusCode, string)> prices) : HttpMessageHandler
    {
        public List<(Uri Uri, string? ApiKey)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            Requests.Add((uri, request.Headers.TryGetValues("api-key", out var v) ? v.Single() : null));
            var (status, body) = uri.Host == "prices.azure.com" ? prices(uri) : (HttpStatusCode.OK, Deployments);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static Task<LlmModelList> List(RoutingHandler handler, AzureRetailPrices? prices = null, JObject? options = null, string baseUrl = "https://res.openai.azure.test/") =>
        AzureDeploymentList.ListAsync(
            new LlmModelListRequest { BaseUrl = baseUrl, ApiKey = Key, Handler = handler, Options = options },
            "azure-openai", prices ?? new AzureRetailPrices(), CancellationToken.None);

    [Fact]
    public async Task Prices_match_the_deployment_model_and_are_converted_to_usd_per_million()
    {
        var handler = new RoutingHandler(_ => (HttpStatusCode.OK, Page(null,
            Item("gpt 4.1 mini Inp glbl Tokens", 0.0004m),
            Item("gpt 4.1 mini Outp glbl Tokens", 0.0016m),
            Item("gpt 4.1 mini cached Inp glbl Tokens", 0.0001m),
            Item("gpt 4.1 mini Inp Data Zone Tokens", 0.00044m),
            Item("gpt 4.1 mini Batch Inp glbl Tokens", 0.0002m),
            Item("4.1 mini pp Inp Gl Tokens", 0.0007m),
            Item("GPT 5.1 inp Gl 1M Tokens", 1.25m, "1M"),
            Item("GPT 5.1 opt Gl 1M Tokens", 10m, "1M"),
            Item("GPT 5.1 cd inp Gl 1M Tokens", 0.125m, "1M"),
            Item("GPT 5.1 chat inp Gl 1M Tokens", 9m, "1M"),
            Item("5.1 pp inp Gl 1M Tokens", 2.5m, "1M"))));

        LlmModelList list = await List(handler);

        LlmModelInfo mini = list.Models.Single(m => m.Name == "mini-prod");
        Assert.Equal(0.4m, mini.InputPricePerMillion);
        Assert.Equal(1.6m, mini.OutputPricePerMillion);
        Assert.Equal(0.1m, mini.CachedInputPricePerMillion);
        Assert.Equal("gpt-4.1-mini", mini.DisplayName);

        LlmModelInfo five = list.Models.Single(m => m.Name == "five");
        Assert.Equal(1.25m, five.InputPricePerMillion);
        Assert.Equal(10m, five.OutputPricePerMillion);
        Assert.Equal(0.125m, five.CachedInputPricePerMillion);

        LlmModelInfo other = list.Models.Single(m => m.Name == "other");
        Assert.Null(other.InputPricePerMillion);
        Assert.Null(other.OutputPricePerMillion);
    }

    [Fact]
    public async Task The_prices_api_gets_neither_the_key_nor_the_endpoint()
    {
        var handler = new RoutingHandler(_ => (HttpStatusCode.OK, Page(null)));

        await List(handler);

        var price = Assert.Single(handler.Requests, r => r.Uri.Host == "prices.azure.com");
        Assert.Null(price.ApiKey);
        string query = Uri.UnescapeDataString(price.Uri.Query);
        Assert.DoesNotContain("res.openai", query);
        Assert.DoesNotContain(Key, query);
        Assert.Contains("armRegionName eq 'eastus'", query);
    }

    [Fact]
    public async Task Two_prices_for_the_same_model_kind_and_type_give_none()
    {
        var handler = new RoutingHandler(_ => (HttpStatusCode.OK, Page(null,
            Item("gpt 4.1 mini Inp glbl Tokens", 0.0004m),
            Item("gpt-4.1-mini inp gl Tokens", 0.0005m),
            Item("gpt 4.1 mini Outp glbl Tokens", 0.0016m),
            Item("gpt 4.1 mini Outp glbl Tokens", 0.0016m))));

        LlmModelInfo mini = (await List(handler)).Models.Single(m => m.Name == "mini-prod");

        Assert.Null(mini.InputPricePerMillion);
        Assert.Equal(1.6m, mini.OutputPricePerMillion);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "{\"nothing\":1}")]
    public async Task A_failing_prices_api_leaves_the_list_without_prices(HttpStatusCode status, string body)
    {
        var handler = new RoutingHandler(_ => (status, body));

        LlmModelList list = await List(handler);

        Assert.Equal(new[] { "five", "mini-prod", "other" }, list.Models.Select(m => m.Name));
        Assert.All(list.Models, m => Assert.Null(m.InputPricePerMillion));
    }

    [Fact]
    public async Task A_timeout_of_the_prices_api_leaves_the_list_without_prices()
    {
        var handler = new SlowPricesHandler();

        LlmModelList list = await AzureDeploymentList.ListAsync(
            new LlmModelListRequest { BaseUrl = "https://res.openai.azure.test", ApiKey = Key, Handler = handler, Timeout = TimeSpan.FromMilliseconds(200) },
            "azure-openai", new AzureRetailPrices(), CancellationToken.None);

        Assert.Equal(3, list.Models.Count);
        Assert.All(list.Models, m => Assert.Null(m.OutputPricePerMillion));
    }

    private sealed class SlowPricesHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "prices.azure.com")
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Deployments, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Pages_are_followed_only_on_the_prices_api_and_up_to_the_limit()
    {
        int calls = 0;
        var handler = new RoutingHandler(uri =>
        {
            calls++;
            return (HttpStatusCode.OK, calls == 1
                ? Page("https://prices.azure.com/api/retail/prices?$skip=1000", Item("gpt 4.1 mini Inp glbl Tokens", 0.0004m))
                : Page("https://evil.test/next", Item("gpt 4.1 mini Outp glbl Tokens", 0.0016m)));
        });

        LlmModelInfo mini = (await List(handler)).Models.Single(m => m.Name == "mini-prod");

        Assert.Equal(2, calls);
        Assert.Equal(0.4m, mini.InputPricePerMillion);
        Assert.Equal(1.6m, mini.OutputPricePerMillion);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.Host == "evil.test");

        int endless = 0;
        var loop = new RoutingHandler(_ => { endless++; return (HttpStatusCode.OK, Page("https://prices.azure.com/api/retail/prices?$skip=1")); });
        await List(loop);
        Assert.Equal(AzureRetailPrices.MaxPages, endless);
    }

    [Fact]
    public async Task Region_and_deployment_type_come_from_the_options()
    {
        var handler = new RoutingHandler(_ => (HttpStatusCode.OK, Page(null,
            Item("gpt 4.1 mini Inp glbl Tokens", 0.0004m),
            Item("gpt 4.1 mini Inp Data Zone Tokens", 0.00044m))));

        LlmModelList list = await List(handler, options: new JObject { ["PricingRegion"] = "West Europe", ["PricingDeploymentType"] = "DataZone" });

        Assert.Equal(0.44m, list.Models.Single(m => m.Name == "mini-prod").InputPricePerMillion);
        Assert.Contains("armRegionName eq 'westeurope'", Uri.UnescapeDataString(handler.Requests.Single(r => r.Uri.Host == "prices.azure.com").Uri.Query));
    }

    [Fact]
    public async Task An_invalid_option_asks_nothing_and_gives_no_prices()
    {
        var handler = new RoutingHandler(_ => (HttpStatusCode.OK, Page(null, Item("gpt 4.1 mini Inp glbl Tokens", 0.0004m))));

        LlmModelList list = await List(handler, options: new JObject { ["PricingRegion"] = "eastus' or 1 eq 1" });

        Assert.DoesNotContain(handler.Requests, r => r.Uri.Host == "prices.azure.com");
        Assert.All(list.Models, m => Assert.Null(m.InputPricePerMillion));
    }

    [Theory]
    [InlineData("https://res.openai.azure.com/", null, "eastus")]
    [InlineData("https://swedencentral.api.cognitive.microsoft.com/", null, "swedencentral")]
    [InlineData("https://res.openai.azure.com/", "northeurope", "northeurope")]
    public void The_region_is_the_option_else_the_host_else_eastus(string baseUrl, string? option, string expected)
    {
        var request = new LlmModelListRequest { BaseUrl = baseUrl, Options = option is null ? null : new JObject { ["PricingRegion"] = option } };
        Assert.Equal(expected, AzureRetailPrices.RegionOf(request));
    }

    [Theory]
    [InlineData("gpt 4.1 mini Inp glbl Tokens", "41mini", "input", "Global")]
    [InlineData("GPT 5 Mini cchd Inpt DZone 1M Tokens", "5mini", "cached", "DataZone")]
    [InlineData("gpt-5-codex-out-glbl Tokens", "5codex", "output", "Global")]
    [InlineData("gpt 4.1 mini Outp regnl Tokens", "41mini", "output", "Regional")]
    [InlineData("5.5 ShortCo inp Dz 1M Tokens", "55", "input", "DataZone")]
    public void Meter_names_are_read(string meter, string key, string kind, string type)
    {
        Assert.Equal((key, kind, type), AzureRetailPrices.ParseMeterName(meter));
    }

    [Theory]
    [InlineData("4.1 mini pp Inp Gl Tokens")]
    [InlineData("gpt 4.1 mini Batch Inp glbl Tokens")]
    [InlineData("5.4 longco inp Gl 1M Tokens")]
    [InlineData("56terra LoCo Cd Wr Fl Gl 1M Tokens")]
    [InlineData("gpt 4.1 mini ft hosting Dz Unit")]
    [InlineData("gpt 4.1 mini Tokens")]
    public void Meters_of_other_offers_are_left_out(string meter)
    {
        Assert.Null(AzureRetailPrices.ParseMeterName(meter));
    }

    [Fact]
    public void Units_other_than_thousands_or_millions_of_tokens_are_left_out()
    {
        Assert.Null(AzureRetailPrices.ReadMeter(JObject.Parse(Item("gpt 4.1 mini Inp glbl Tokens", 1m, "1 Hour"))));
        Assert.Null(AzureRetailPrices.ReadMeter(JObject.Parse(Item("gpt 4.1 mini Inp glbl Tokens", 1m, type: "Reservation"))));
        Assert.Equal(0.4m, AzureRetailPrices.ReadMeter(JObject.Parse(Item("gpt 4.1 mini Inp glbl Tokens", 0.0004m)))!.PerMillion);
    }

    [Fact]
    public async Task Prices_are_cached_and_asked_again_when_they_expire()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-12-15T10:00:00Z");
        var prices = new AzureRetailPrices(() => now, cacheCustomHandlers: true);
        var handler = new RoutingHandler(_ => (HttpStatusCode.OK, Page(null, Item("gpt 4.1 mini Inp glbl Tokens", 0.0004m))));

        await List(handler, prices);
        await List(handler, prices);
        Assert.Single(handler.Requests, r => r.Uri.Host == "prices.azure.com");

        now += AzureRetailPrices.CacheLifetime + TimeSpan.FromMinutes(1);
        LlmModelList list = await List(handler, prices);
        Assert.Equal(2, handler.Requests.Count(r => r.Uri.Host == "prices.azure.com"));
        Assert.Equal(0.4m, list.Models.Single(m => m.Name == "mini-prod").InputPricePerMillion);
    }

    [Fact]
    public void The_pricing_options_are_never_sent_in_a_request_body()
    {
        Assert.Contains("PricingRegion", OpenAILlmService.FrameworkFacadeOptionKeys);
        Assert.Contains("PricingDeploymentType", OpenAILlmService.FrameworkFacadeOptionKeys);
    }

    [Fact]
    public void Both_azure_services_describe_the_pricing_options_at_provider_scope()
    {
        foreach (var schema in new[]
        {
            new AzureOpenAILlmService(NullLogger<AzureOpenAILlmService>.Instance).Describe().Schema,
            new AzureOpenAIResponsesLlmService(NullLogger<AzureOpenAIResponsesLlmService>.Instance).Describe().Schema
        })
        {
            string json = schema.ToJson();
            Assert.Contains("PricingRegion", json);
            Assert.Contains("PricingDeploymentType", json);
        }
    }
}
