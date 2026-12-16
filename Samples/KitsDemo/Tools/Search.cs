using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace KitsDemo.Tools;

/// <summary>One search result.</summary>
public sealed record SearchHit(string Title, string Url, string Snippet);

/// <summary>A web search engine. Plug another one by implementing this and registering it as <c>ISearchProvider</c>.</summary>
public interface ISearchProvider
{
    string Name { get; }

    Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int maxResults, CancellationToken ct);
}

/// <summary>Tavily (https://tavily.com): API key, free tier of 1000 credits per month.</summary>
public sealed class TavilySearchProvider(HttpClient http, string apiKey) : ISearchProvider
{
    public string Name => "Tavily";

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int maxResults, CancellationToken ct)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "https://api.tavily.com/search")
        {
            Content = new StringContent(new JsonObject { ["query"] = query, ["max_results"] = maxResults, ["search_depth"] = "basic" }.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using HttpResponseMessage response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Tavily answered {(int)response.StatusCode}.");
        }

        return SearchParsing.Hits(await response.Content.ReadAsStringAsync(ct), "content", maxResults);
    }
}

/// <summary>SearXNG (self-hosted metasearch, no key): needs an instance with the JSON format enabled.</summary>
public sealed class SearxngSearchProvider(HttpClient http, Uri baseUrl) : ISearchProvider
{
    public string Name => "SearXNG";

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int maxResults, CancellationToken ct)
    {
        Uri url = new(new Uri(baseUrl.ToString().TrimEnd('/') + "/"), "search?format=json&q=" + Uri.EscapeDataString(query));
        using HttpResponseMessage response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"SearXNG answered {(int)response.StatusCode} (is the JSON format enabled in its settings.yml?).");
        }

        return SearchParsing.Hits(await response.Content.ReadAsStringAsync(ct), "content", maxResults);
    }
}

internal static class SearchParsing
{
    /// <summary>Both engines answer <c>{ "results": [ { title, url, content } ] }</c>.</summary>
    public static IReadOnlyList<SearchHit> Hits(string json, string snippetField, int max)
    {
        try
        {
            JsonNode? results = JsonNode.Parse(json)?["results"];
            if (results is not JsonArray array)
            {
                return [];
            }

            return [.. array.OfType<JsonObject>()
                .Select(r => new SearchHit((string?)r["title"] ?? "(no title)", (string?)r["url"] ?? string.Empty, Clip((string?)r[snippetField] ?? string.Empty, 400)))
                .Where(h => h.Url.Length > 0)
                .Take(max)];
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The search engine answered something that is not JSON.");
        }
    }

    private static string Clip(string text, int max) => text.Length > max ? text[..max] + "..." : text;
}

/// <summary>
/// Chooses the search engine from the configuration: Tavily when there is a key (<c>TAVILY_API_KEY</c> or <c>KitsDemo:Search:TavilyApiKey</c>),
/// else SearXNG when <c>KitsDemo:Search:SearxngUrl</c> is set, else none (and the model is not offered <c>web_search</c>).
/// <c>KitsDemo:Search:Provider</c> (tavily | searxng) forces one.
/// </summary>
public static class SearchProviderFactory
{
    public static ISearchProvider? Create(IConfiguration configuration, HttpClient? http = null)
    {
        string? key = Value(configuration["TAVILY_API_KEY"]) ?? Value(configuration["KitsDemo:Search:TavilyApiKey"]);
        string? searx = Value(configuration["KitsDemo:Search:SearxngUrl"]);
        string? forced = Value(configuration["KitsDemo:Search:Provider"]);
        http ??= new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

        bool tavily = key is not null && !string.Equals(forced, "searxng", StringComparison.OrdinalIgnoreCase);
        if (tavily)
        {
            return new TavilySearchProvider(http, key!);
        }

        if (searx is not null && Uri.TryCreate(searx, UriKind.Absolute, out Uri? url) && url.Scheme is "http" or "https" && !string.Equals(forced, "tavily", StringComparison.OrdinalIgnoreCase))
        {
            return new SearxngSearchProvider(http, url);
        }

        return null;
    }

    private static string? Value(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
}
