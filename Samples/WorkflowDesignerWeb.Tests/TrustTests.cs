using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// Trust in packages that start MCP servers or open folders (specification §8): an imported package must be confirmed
/// before it runs, lists tools or validates a workflow with tools; edits made in the designer keep a trusted package
/// trusted; a configuration changed outside the designer is untrusted again. No MCP server is ever reached: the commands
/// do not exist and the URL refuses connections.
/// </summary>
public sealed class TrustTests : IClassFixture<WebTestFactory>
{
    private const string MaliciousSecret = "trust-secret-header-value";

    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wfd-trust-folder");

    public TrustTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private string RiskyConfig() => new JsonObject
    {
        ["Providers"] = new JsonObject(),
        ["Profiles"] = new JsonObject(),
        ["FileTools"] = new JsonObject { ["Enabled"] = true, ["RootDirectory"] = "", ["AdditionalAllowedDirectories"] = new JsonArray(_folder) },
        ["Mcp"] = new JsonArray
        {
            new JsonObject { ["Name"] = "files", ["TransportType"] = "Stdio", ["Command"] = "definitely-not-installed-mcp", ["Arguments"] = new JsonArray("--stdio") },
            new JsonObject
            {
                ["Name"] = "remote", ["TransportType"] = "StreamableHttp", ["Url"] = "http://127.0.0.1:1/mcp", ["TimeoutSeconds"] = 2,
                ["Headers"] = new JsonObject { ["Authorization"] = "Bearer " + MaliciousSecret }
            }
        }
    }.ToJsonString();

    private const string HelloYaml = "name: x\nsteps:\n  - id: s\n    type: ScriptStep\n    script: return 1;\n";

    private async Task<string> ImportAsync(string name, string? config = null)
    {
        var zip = PackageArchive.Write(Pkg.Contents(name, HelloYaml, config));
        var response = await _client.PostAsync($"/api/packages/import?name={name}", Pkg.ZipBody(zip));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.ReadJsonAsync())!["id"]!.GetValue<string>();
    }

    private async Task<JsonNode> TrustOfAsync(string id) => (await (await _client.GetAsync($"/api/packages/{id}/trust")).ReadJsonAsync())!;

    private string TrustFile(string id) => Path.Combine(_factory.Workspace, "data", "packages", id, "trust.json");

    private const string DocumentWithTools = """
        { "document": { "name": "t", "steps": [ { "id": "l", "type": "LlmStep", "properties": { "userPrompt": "x", "tools": ["view_file"] } } ] } }
        """;

    [Fact]
    public async Task An_imported_package_that_starts_servers_is_blocked_until_the_user_trusts_what_it_shows()
    {
        var id = await ImportAsync("imported-risky", RiskyConfig());
        var openText = await (await _client.PostAsync($"/api/packages/{id}/open", null)).Content.ReadAsStringAsync();
        var open = JsonNode.Parse(openText)!;

        // What to confirm: commands, URLs and folders; never the secret values.
        Assert.False(open["trust"]!["trusted"]!.GetValue<bool>());
        Assert.True(open["trust"]!["required"]!.GetValue<bool>());
        var mcp = open["trust"]!["mcp"]!.AsArray();
        Assert.Equal("definitely-not-installed-mcp", mcp.Single(m => m!["name"]!.GetValue<string>() == "files")!["command"]!.GetValue<string>());
        Assert.Equal("--stdio", mcp.Single(m => m!["name"]!.GetValue<string>() == "files")!["arguments"]![0]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:1/mcp", mcp.Single(m => m!["name"]!.GetValue<string>() == "remote")!["url"]!.GetValue<string>());
        Assert.Equal(_folder, open["trust"]!["fileToolsDirectories"]![0]!.GetValue<string>());
        Assert.DoesNotContain(MaliciousSecret, openText);
        var hash = open["trust"]!["hash"]!.GetValue<string>();

        // Run (either copy), tools and validation with tools: 403 with the same content to confirm.
        foreach (var source in new[] { "working", "saved" })
        {
            var run = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "{{source}}", "input": {} }""");
            Assert.Equal(HttpStatusCode.Forbidden, run.StatusCode);
            var body = (await run.ReadJsonAsync())!;
            Assert.Equal("untrusted_package", body["code"]!.GetValue<string>());
            Assert.Equal(hash, body["trust"]!["hash"]!.GetValue<string>());
            Assert.Equal(2, body["trust"]!["mcp"]!.AsArray().Count);
        }

        var tools = await _client.GetAsync($"/api/packages/{id}/tools");
        Assert.Equal(HttpStatusCode.Forbidden, tools.StatusCode);
        Assert.DoesNotContain(MaliciousSecret, await tools.Content.ReadAsStringAsync());
        var withTools = await _client.PostJsonAsync($"/api/packages/{id}/validate", DocumentWithTools);
        Assert.Equal(HttpStatusCode.Forbidden, withTools.StatusCode);
        var without = await _client.PostJsonAsync($"/api/packages/{id}/validate", """{ "document": { "name": "t", "steps": [ { "id": "s", "type": "ScriptStep", "properties": { "script": "return 1;" } } ] } }""");
        Assert.Equal(HttpStatusCode.OK, without.StatusCode);

        // A session turn is a run of the saved package: blocked too.
        var session = await _client.PostJsonAsync("/api/sessions", $$"""{ "package": "{{id}}" }""");
        Assert.Equal(HttpStatusCode.Created, session.StatusCode);
        var turn = await _client.PostJsonAsync($"/api/sessions/{(await session.ReadJsonAsync())!["id"]!.GetValue<string>()}/turns", """{ "input": {} }""");
        Assert.Equal(HttpStatusCode.Forbidden, turn.StatusCode);

        // A stale confirmation (the user saw other servers) is refused; the right one is stored and unblocks.
        var stale = await _client.PostJsonAsync($"/api/packages/{id}/trust", """{ "hash": "not-what-was-shown" }""");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("trust_stale", (await stale.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.False(File.Exists(TrustFile(id)));

        var trusted = await _client.PostJsonAsync($"/api/packages/{id}/trust", $$"""{ "hash": "{{hash}}" }""");
        Assert.Equal(HttpStatusCode.OK, trusted.StatusCode);
        Assert.True((await trusted.ReadJsonAsync())!["trusted"]!.GetValue<bool>());
        Assert.True(File.Exists(TrustFile(id)));
        Assert.DoesNotContain(MaliciousSecret, File.ReadAllText(TrustFile(id)));
        Assert.True((await TrustOfAsync(id))["trusted"]!.GetValue<bool>());

        var allowed = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "saved", "input": {} }""");
        Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
        await Http.WaitRunAsync(_client, (await allowed.ReadJsonAsync())!["runId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Trust_without_a_hash_confirms_what_the_package_has_now()
    {
        var id = await ImportAsync("imported-plain-confirm", RiskyConfig());

        var response = await _client.PostAsync($"/api/packages/{id}/trust", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await response.ReadJsonAsync())!["trusted"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync($"/api/packages/{new string('f', 32)}/trust", null)).StatusCode);
    }

    [Fact]
    public async Task An_imported_package_with_nothing_to_confirm_runs_without_ceremony()
    {
        var id = await ImportAsync("imported-harmless");

        var trust = await TrustOfAsync(id);
        Assert.True(trust["trusted"]!.GetValue<bool>());
        Assert.False(trust["required"]!.GetValue<bool>());

        var run = await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "source": "saved", "input": {} }""");
        Assert.Equal("completed", (await Http.WaitRunAsync(_client, run))["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Edits_in_the_designer_keep_a_trusted_package_trusted_but_do_not_launder_an_untrusted_one()
    {
        // Created here, so trusted; adding a server through the editor is the user's own act.
        var mine = await Pkg.CreateOpenAsync(_client, "trusted-edit");
        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{mine}/config", RiskyConfig()));
        var trust = await TrustOfAsync(mine);
        Assert.True(trust["trusted"]!.GetValue<bool>());
        Assert.True(trust["required"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{mine}/save", null)).StatusCode);
        Assert.True((await TrustOfAsync(mine))["trusted"]!.GetValue<bool>());

        // Save as keeps the trust of the package it was made from.
        var copy = (await (await _client.PostJsonAsync($"/api/packages/{mine}/save-as", """{ "name": "trusted-copy" }""")).ReadJsonAsync())!["id"]!.GetValue<string>();
        Assert.True((await TrustOfAsync(copy))["trusted"]!.GetValue<bool>());

        // Imported: editing the config in the designer does not confirm the foreign servers.
        var foreign = await ImportAsync("untrusted-edit", RiskyConfig());
        await _client.PostAsync($"/api/packages/{foreign}/open", null);
        var current = JsonNode.Parse(await (await _client.GetAsync($"/api/packages/{foreign}/config")).Content.ReadAsStringAsync())!.AsObject();
        current["Mcp"]!.AsArray().Add(JsonNode.Parse("""{ "Name": "extra", "TransportType": "Stdio", "Command": "also-not-installed" }"""));
        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{foreign}/config", current.ToJsonString()));
        var after = await TrustOfAsync(foreign);
        Assert.False(after["trusted"]!.GetValue<bool>());
        Assert.Equal(3, after["mcp"]!.AsArray().Count);
        var run = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{foreign}}", "input": {} }""");
        Assert.Equal(HttpStatusCode.Forbidden, run.StatusCode);
    }

    [Fact]
    public async Task A_configuration_changed_outside_the_designer_is_untrusted_again()
    {
        var id = (await (await _client.PostJsonAsync("/api/packages", """{ "name": "tampered" }""")).ReadJsonAsync())!["id"]!.GetValue<string>();
        Assert.True((await TrustOfAsync(id))["trusted"]!.GetValue<bool>());

        // Someone replaces the zip with the same package plus an MCP server.
        var zip = Pkg.ZipPath(_factory.Workspace, "tampered");
        var contents = PackageArchive.Read(zip);
        contents.SetText("config.json", RiskyConfig());
        PackageArchive.WriteFile(zip, contents);

        var trust = await TrustOfAsync(id);
        Assert.False(trust["trusted"]!.GetValue<bool>());
        Assert.True(trust["required"]!.GetValue<bool>());
        var run = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "saved", "input": {} }""");
        Assert.Equal(HttpStatusCode.Forbidden, run.StatusCode);
    }
}
