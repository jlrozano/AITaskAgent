using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// The web over a temporary workspace (seeded with the example by the app itself). No LLM is ever configured to
/// answer: tests only run ScriptStep workflows.
/// </summary>
public sealed class WebTestFactory : WebApplicationFactory<Program>
{
    /// <summary>Folder that holds the workspace; a sentinel next to it detects writes outside the workspace.</summary>
    public string BaseDirectory { get; } = Path.Combine(Path.GetTempPath(), "wfd-web-tests", Guid.NewGuid().ToString("N"));

    public string Workspace => Path.Combine(BaseDirectory, "workspace");

    /// <summary>The user settings file of the test host: never the real <c>%LOCALAPPDATA%</c>.</summary>
    public string SettingsFile => Path.Combine(BaseDirectory, "user", "settings.json");

    /// <summary>The default workspace of the test host: never the real <c>%USERPROFILE%</c>.</summary>
    public string DefaultWorkspace => Path.Combine(BaseDirectory, "default-workspace");

    /// <summary>
    /// <c>WorkflowDesigner:RequireMasterKeyForNewSecrets</c>. The tests default to <c>false</c> (a new secret is encrypted <c>enc:v1:</c> with
    /// a warning, as before P2) so that the many tests that save a key or an MCP header do not each have to unlock first; the secrets
    /// tests ask for <c>true</c>, and <c>null</c> leaves the key out to check the host's own default (which is <c>true</c>).
    /// </summary>
    public bool? RequireMasterKey { get; init; } = false;

    /// <summary>True to leave <see cref="BaseDirectory"/> on disk when disposed (a second host over the same workspace).</summary>
    public bool KeepFiles { get; init; }

    /// <summary>Extra configuration (e.g. a tiny body limit).</summary>
    public Dictionary<string, string?> Extra { get; init; } = [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WorkflowDesigner:Workspace"] = Workspace,
                ["WorkflowDesigner:SettingsFile"] = SettingsFile,
                ["WorkflowDesigner:DefaultWorkspace"] = DefaultWorkspace,
                ["WorkflowDesigner:SseKeepAliveSeconds"] = "1"
            });
            if (RequireMasterKey is { } require)
            {
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["WorkflowDesigner:RequireMasterKeyForNewSecrets"] = require ? "true" : "false" });
            }

            config.AddInMemoryCollection(Extra);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && !KeepFiles)
        {
            try
            {
                Directory.Delete(BaseDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A script worker may hold a file for a moment; the folder lives under the temp directory.
            }
        }
    }
}

/// <summary>
/// Takes every slot of one of the code gates of <see cref="WorkflowDesignerWeb.Api.CodeEndpoints"/> until disposed, so that a request
/// with a 1 ms limit times out while waiting for a slot, whatever the speed of the machine (a warm completion or check can end before a
/// 1 ms timer fires). The slots are taken under one lock: two tests holding one slot each and waiting for the other would never end.
/// </summary>
internal static class GateHold
{
    private static readonly SemaphoreSlim Taking = new(1, 1);

    public static async Task<IAsyncDisposable> AllAsync(SemaphoreSlim gate, int slots)
    {
        await Taking.WaitAsync();
        try
        {
            for (var i = 0; i < slots; i++)
            {
                await gate.WaitAsync();
            }
        }
        finally
        {
            Taking.Release();
        }

        return new Held(gate, slots);
    }

    private sealed class Held(SemaphoreSlim gate, int slots) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            gate.Release(slots);
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Small helpers over <see cref="HttpClient"/> and SSE text.</summary>
internal static class Http
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    public static StringContent JsonBody(object value) => JsonBody(JsonSerializer.Serialize(value, Json));

    public static async Task<JsonNode?> ReadJsonAsync(this HttpResponseMessage response)
        => JsonNode.Parse(await response.Content.ReadAsStringAsync());

    /// <summary>A configuration save succeeded: 204, or 200 with warnings (a secret kept as enc:v1 while no password is unlocked).</summary>
    public static void AssertConfigSaved(HttpResponseMessage response)
        => Assert.True(response.StatusCode is System.Net.HttpStatusCode.NoContent or System.Net.HttpStatusCode.OK, $"Config save answered {(int)response.StatusCode}.");

    public static Task<HttpResponseMessage> PostJsonAsync(this HttpClient client, string url, object body)
        => client.PostAsync(url, JsonBody(body));

    public static Task<HttpResponseMessage> PutJsonAsync(this HttpClient client, string url, object body)
        => client.PutAsync(url, JsonBody(body));

    public static Task<HttpResponseMessage> PutJsonAsync(this HttpClient client, string url, string json)
        => client.PutAsync(url, JsonBody(json));

    public static Task<HttpResponseMessage> PostJsonAsync(this HttpClient client, string url, string json)
        => client.PostAsync(url, JsonBody(json));

    /// <summary>Polls a run until it is no longer running.</summary>
    public static async Task<JsonNode> WaitRunAsync(HttpClient client, string runId, int seconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            var node = await (await client.GetAsync($"/api/runs/{runId}")).ReadJsonAsync();
            if (node!["status"]!.GetValue<string>() != "running")
            {
                return node;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Run {runId} did not finish in {seconds} s.");
    }

    public static async Task<string> StartRunAsync(HttpClient client, string body)
    {
        var response = await client.PostJsonAsync("/api/runs", body);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        return (await response.ReadJsonAsync())!["runId"]!.GetValue<string>();
    }
}

/// <summary>One parsed SSE message.</summary>
internal sealed record SseMessage(long? Id, string Event, JsonNode Data)
{
    public string Type => Data["type"]!.GetValue<string>();

    public long Seq => Data["seq"]!.GetValue<long>();
}

internal static class Sse
{
    /// <summary>Reads messages (and skips comments) until the stream ends or <paramref name="stopWhen"/> says so.</summary>
    public static async Task<List<SseMessage>> ReadAsync(Stream stream, Func<SseMessage, bool>? stopWhen = null, int seconds = 60)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var messages = new List<SseMessage>();
        long? id = null;
        string? name = null;
        var data = new StringBuilder();

        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.Length == 0)
            {
                if (name != null)
                {
                    var message = new SseMessage(id, name, JsonNode.Parse(data.ToString())!);
                    messages.Add(message);
                    if (stopWhen?.Invoke(message) == true)
                    {
                        return messages;
                    }
                }

                id = null;
                name = null;
                data.Clear();
            }
            else if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                id = long.Parse(line[4..]);
            }
            else if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                name = line[7..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data.Append(line[6..]);
            }
        }

        return messages;
    }

    /// <summary>Opens the event stream of a run (headers only) so it can be read progressively.</summary>
    public static Task<HttpResponseMessage> OpenAsync(HttpClient client, string runId, string query = "", string? lastEventId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/runs/{runId}/events{query}");
        if (lastEventId != null)
        {
            request.Headers.Add("Last-Event-ID", lastEventId);
        }

        return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    /// <summary>Whole stream of a run that finishes (or is finished).</summary>
    public static async Task<List<SseMessage>> ReadAllAsync(HttpClient client, string runId, string query = "", string? lastEventId = null)
    {
        using var response = await OpenAsync(client, runId, query, lastEventId);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        return await ReadAsync(await response.Content.ReadAsStreamAsync());
    }
}

/// <summary>Workflows the tests run.</summary>
internal static class Samples
{
    /// <summary>Run of a package's working copy, with the hello-script input.</summary>
    public static string HelloRunBody(string packageId, string source = "working")
        => $$"""{ "package": "{{packageId}}", "source": "{{source}}", "input": { "name": "Ana" } }""";

    /// <summary>Three ScriptSteps; the middle one busy-waits so a client can connect and drop mid-run.</summary>
    public static string SlowDocumentRun(string packageId) => $$"""
        {
          "package": "{{packageId}}",
          "document": {
            "name": "slow",
            "steps": [
              { "id": "one", "type": "ScriptStep", "properties": { "script": "return { n: 1 };" } },
              { "id": "wait", "type": "ScriptStep", "dependsOn": ["one"],
                "properties": { "script": "const t = Date.now(); while (Date.now() - t < 1500) {} return { n: 2 };" } },
              { "id": "three", "type": "ScriptStep", "dependsOn": ["wait"], "properties": { "script": "return { n: 3 };" } }
            ]
          },
          "input": {}
        }
        """;

    /// <summary>A script that never ends (the run has to be cancelled).</summary>
    public static string EndlessDocumentRun(string packageId) => $$"""
        {
          "package": "{{packageId}}",
          "document": { "name": "endless", "steps": [
            { "id": "spin", "type": "ScriptStep", "properties": { "script": "while (true) {}", "timeoutMs": 60000 } } ] },
          "input": {}
        }
        """;

    /// <summary>A document with ScriptSteps only, as a run body for <paramref name="packageId"/>.</summary>
    public static string InlineRun(string packageId, string name, string script, string input = "{}") => $$"""
        { "package": "{{packageId}}", "document": { "name": "{{name}}", "steps": [
            { "id": "s", "type": "ScriptStep", "properties": { "script": {{System.Text.Json.JsonSerializer.Serialize(script)}} } } ] },
          "input": {{input}} }
        """;
}

/// <summary>Packages of the tests: through the API (list, open, create) and straight on disk (a zip dropped in the workspace).</summary>
internal static class Pkg
{
    /// <summary>The id of the package called <paramref name="name"/> (from <c>GET /packages</c>).</summary>
    public static async Task<string> IdAsync(HttpClient client, string name)
    {
        var list = (await (await client.GetAsync("/api/packages")).ReadJsonAsync())!.AsArray();
        return list.Single(p => p!["name"]!.GetValue<string>() == name)!["id"]!.GetValue<string>();
    }

    /// <summary>Opens the package called <paramref name="name"/> (idempotent) and returns its id.</summary>
    public static async Task<string> OpenAsync(HttpClient client, string name)
    {
        var id = await IdAsync(client, name);
        var response = await client.PostAsync($"/api/packages/{id}/open", null);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        return id;
    }

    /// <summary>Creates an empty package through the API, opens it and returns its id.</summary>
    public static async Task<string> CreateOpenAsync(HttpClient client, string name)
    {
        var created = await client.PostJsonAsync("/api/packages", $$"""{ "name": "{{name}}" }""");
        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);
        var id = (await created.ReadJsonAsync())!["id"]!.GetValue<string>();
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.PostAsync($"/api/packages/{id}/open", null)).StatusCode);
        return id;
    }

    public static string ZipPath(string workspace, string name) => Path.Combine(workspace, "workflows", name + ".zip");

    /// <summary>The valid package a test builds: the workflow, an optional configuration (default: an empty one) and its schemas and prompts.</summary>
    public static WorkflowDesigner.Core.Packages.PackageContents Contents(
        string name, string yaml, string? config = null, Dictionary<string, string>? schemas = null, Dictionary<string, string>? prompts = null)
    {
        var contents = new WorkflowDesigner.Core.Packages.PackageContents(WorkflowDesigner.Core.Packages.PackageManifest.Create(name));
        contents.SetText("workflow.yaml", yaml);
        contents.SetText("config.json", config ?? """{ "Providers": {}, "Profiles": {} }""");
        foreach (var (schema, json) in schemas ?? [])
        {
            contents.SetText($"schemas/{schema}.json", json);
        }

        foreach (var (prompt, text) in prompts ?? [])
        {
            contents.SetText($"prompts/{prompt}.md", text);
        }

        return contents;
    }

    /// <summary>Writes the package as <c>workflows/&lt;name&gt;.zip</c> and returns its id.</summary>
    public static string WriteZip(string workspace, string name, string yaml, string? config = null,
        Dictionary<string, string>? schemas = null, Dictionary<string, string>? prompts = null)
    {
        var contents = Contents(name, yaml, config, schemas, prompts);
        Directory.CreateDirectory(Path.Combine(workspace, "workflows"));
        WorkflowDesigner.Core.Packages.PackageArchive.WriteFile(ZipPath(workspace, name), contents);
        return contents.Manifest.Id;
    }

    /// <summary>Like <see cref="WriteZip"/> but keeps an existing zip (test classes are instantiated once per test) and returns its id.</summary>
    public static string Ensure(string workspace, string name, string yaml, string? config = null,
        Dictionary<string, string>? schemas = null, Dictionary<string, string>? prompts = null)
    {
        var path = ZipPath(workspace, name);
        return File.Exists(path)
            ? WorkflowDesigner.Core.Packages.PackageArchive.Read(path).Manifest.Id
            : WriteZip(workspace, name, yaml, config, schemas, prompts);
    }

    public const string EmptyWorkflow = "name: x\nsteps: []\n";

    /// <summary>A zip body for <c>POST /packages/import</c>.</summary>
    public static ByteArrayContent ZipBody(byte[] bytes, string contentType = "application/zip")
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(contentType);
        return content;
    }
}
