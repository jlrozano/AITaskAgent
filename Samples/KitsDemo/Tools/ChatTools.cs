using System.Text;
using System.Text.Json;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;

namespace KitsDemo.Tools;

/// <summary>Trivial local tool: the current date and time.</summary>
public sealed class GetCurrentTimeTool : LlmTool
{
    public override string Name => "get_current_time";

    public override string Description => "Returns the current date and time of the server (UTC and local), in ISO 8601.";

    public override bool IsReadOnly => true;

    protected override BinaryData ParametersSchema => BinaryData.FromString("""{ "type": "object", "properties": {} }""");

    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        return Task.FromResult($"utc: {now.UtcDateTime:O}\nlocal: {now:O}\ntimezone: {TimeZoneInfo.Local.Id}");
    }
}

/// <summary>Downloads a web page and returns its readable text (see <see cref="WebFetcher"/> for the limits and the anti-SSRF rules).</summary>
public sealed class WebFetchTool(WebFetcher fetcher) : LlmTool
{
    public override string Name => "web_fetch";

    public override string Description => $"Downloads an http(s) web page and returns its main content as Markdown (no scripts, styles or navigation), cut to {fetcher.MaxChars} characters (the result says when it was cut). Addresses on private networks are refused.";

    public override bool IsReadOnly => true;

    public override TimeSpan? ExecutionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    protected override BinaryData ParametersSchema => BinaryData.FromString("""
        {
          "type": "object",
          "properties": { "url": { "type": "string", "description": "Absolute http(s) URL of the page" } },
          "required": ["url"]
        }
        """);

    protected override async Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
    {
        string? url = ToolArgs.String(argumentsJson, "url");
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new WebFetchException("The argument 'url' is required.");
        }

        return await fetcher.FetchAsync(url, cancellationToken);
    }
}

/// <summary>Searches the web through the configured <see cref="ISearchProvider"/>.</summary>
public sealed class WebSearchTool(ISearchProvider provider) : LlmTool
{
    public override string Name => "web_search";

    public override string Description => $"Searches the web ({provider.Name}) and returns the title, URL and a snippet of the best results. Use web_fetch afterwards to read a page.";

    public override bool IsReadOnly => true;

    public override TimeSpan? ExecutionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    protected override BinaryData ParametersSchema => BinaryData.FromString("""
        {
          "type": "object",
          "properties": {
            "query": { "type": "string", "description": "What to search for" },
            "max_results": { "type": "integer", "description": "How many results, 1 to 10 (default 5)" }
          },
          "required": ["query"]
        }
        """);

    protected override async Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
    {
        string? query = ToolArgs.String(argumentsJson, "query");
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new InvalidOperationException("The argument 'query' is required.");
        }

        int max = Math.Clamp(ToolArgs.Int(argumentsJson, "max_results") ?? 5, 1, 10);
        IReadOnlyList<SearchHit> hits = await provider.SearchAsync(query, max, cancellationToken);
        if (hits.Count == 0)
        {
            return "No results.";
        }

        StringBuilder text = new();
        for (int i = 0; i < hits.Count; i++)
        {
            text.Append(i + 1).Append(". ").AppendLine(hits[i].Title).Append("   ").AppendLine(hits[i].Url);
            if (!string.IsNullOrWhiteSpace(hits[i].Snippet))
            {
                text.Append("   ").AppendLine(hits[i].Snippet.ReplaceLineEndings(" "));
            }
        }

        return text.ToString();
    }
}

internal static class ToolArgs
{
    public static string? String(string json, string name)
        => TryGet(json, name, out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    public static int? Int(string json, string name)
        => TryGet(json, name, out JsonElement e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int v) ? v : null;

    private static bool TryGet(string json, string name, out JsonElement value)
    {
        value = default;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out JsonElement found))
            {
                value = found.Clone();
                return true;
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }
}

/// <summary>
/// What the chat offers: the tools available in this host. <c>web_search</c> exists only with a search provider configured,
/// <c>create_download</c> only with a <see cref="DownloadStore"/>, and the file tools only when the host passes them.
/// </summary>
public sealed class ToolCatalog
{
    private readonly List<ITool> _tools;

    public ToolCatalog(ISearchProvider? search, WebFetcher? fetcher = null, DownloadStore? downloads = null, IEnumerable<ITool>? fileTools = null)
    {
        _tools = [new GetCurrentTimeTool(), new WebFetchTool(fetcher ?? new WebFetcher())];
        if (search is not null)
        {
            _tools.Add(new WebSearchTool(search));
        }

        if (downloads is not null)
        {
            _tools.Add(new CreateDownloadTool(downloads));
        }

        _tools.AddRange(fileTools ?? []);
    }

    public IReadOnlyList<ITool> All => _tools;

    /// <summary>The tools called <paramref name="names"/> that exist here (unknown names are ignored).</summary>
    public IList<ITool> Select(IEnumerable<string> names)
    {
        HashSet<string> wanted = new(names, StringComparer.OrdinalIgnoreCase);
        return [.. _tools.Where(t => wanted.Contains(t.Name))];
    }
}
