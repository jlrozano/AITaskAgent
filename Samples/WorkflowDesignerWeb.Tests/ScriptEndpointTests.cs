using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// The JavaScript of a package over HTTP (architecture §18.5): the catalog of host functions, libraries as entries of the zip, the
/// request for host functions, and trust: libraries alone need none, a package that asks the host for functions does.
/// </summary>
public sealed class ScriptEndpointTests : IClassFixture<WebTestFactory>
{
    private const string TextLib = "exports.shout = function (s) { return String(s).toUpperCase() + '!'; };";

    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public ScriptEndpointTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static string Yaml(string script, string extra = "")
        => "name: x\nsteps:\n  - id: go\n    type: ScriptStep\n" + extra + "    script: |\n"
           + string.Join('\n', script.Split('\n').Select(l => "      " + l)) + "\n";

    private async Task<string> ImportAsync(string name, string yaml, Action<PackageContents>? shape = null, string? config = null)
    {
        var contents = Pkg.Contents(name, yaml, config);
        shape?.Invoke(contents);
        var response = await _client.PostAsync($"/api/packages/import?name={name}", Pkg.ZipBody(PackageArchive.Write(contents)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.ReadJsonAsync())!["id"]!.GetValue<string>();
    }

    private async Task<JsonNode> OpenAsync(string id)
        => JsonNode.Parse(await (await _client.PostAsync($"/api/packages/{id}/open", null)).Content.ReadAsStringAsync())!;

    [Fact]
    public async Task The_catalog_lists_the_built_in_host_functions_with_their_schema_and_whether_the_host_would_grant_them()
    {
        var catalog = (await (await _client.GetAsync("/api/script/catalog")).ReadJsonAsync())!;

        var names = catalog["hostFunctions"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()).ToArray();
        Assert.Equal(["config.get", "file.exists", "file.readText"], names);
        var readText = catalog["hostFunctions"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == "file.readText")!;
        Assert.True(readText["grantable"]!.GetValue<bool>());
        Assert.Equal("string", readText["argsSchema"]!["type"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(readText["description"]!.GetValue<string>()));
        Assert.Null(readText["object"]);
        Assert.Empty(catalog["libraries"]!.AsArray());
    }

    [Fact]
    public async Task The_package_hooks_list_the_functions_its_libraries_export_as_js_validators()
    {
        var id = await Pkg.CreateOpenAsync(_client, "js-functions");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/scripts/rules",
            new { text = "exports.positive = function (args) { return args.result > 0; };\nexports.limit = 3;\n" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/scripts/broken", new { text = "exports.x = (;" })).StatusCode);

        var hooks = (await (await _client.GetAsync($"/api/packages/{id}/hooks")).ReadJsonAsync())!;

        var function = Assert.Single(hooks["scriptFunctions"]!.AsArray())!;
        Assert.Equal("js:rules.positive", function["name"]!.GetValue<string>());
        Assert.Equal(("rules", "positive", "package"), (function["library"]!.GetValue<string>(), function["function"]!.GetValue<string>(), function["source"]!.GetValue<string>()));
        Assert.Contains(hooks["scriptProblems"]!.AsArray(), p => p!.GetValue<string>().StartsWith("broken: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_library_is_written_read_and_deleted_and_lives_in_the_zip()
    {
        var id = await Pkg.CreateOpenAsync(_client, "js-libs");

        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/scripts/text", new { text = TextLib })).StatusCode);

        var listed = (await (await _client.GetAsync($"/api/packages/{id}/scripts")).ReadJsonAsync())!;
        var lib = Assert.Single(listed["libraries"]!.AsArray())!;
        Assert.Equal("text", lib["name"]!.GetValue<string>());
        Assert.Equal(TextLib, lib["text"]!.GetValue<string>());
        Assert.Equal(64, lib["sha256"]!.GetValue<string>().Length);
        Assert.Empty(listed["hostFunctions"]!.AsArray());

        var saved = PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "js-libs"));
        Assert.Equal(TextLib, saved.TryGetText("scripts/text.js"));
        Assert.Equal("text", saved.Manifest.Scripts![0].Name);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/scripts/text", new { text = "" })).StatusCode);
        Assert.Empty((await (await _client.GetAsync($"/api/packages/{id}/scripts")).ReadJsonAsync())!["libraries"]!.AsArray());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/packages/{id}/scripts/text")).StatusCode);
    }

    [Fact]
    public async Task A_bad_library_name_is_a_400_with_a_code()
    {
        var id = await Pkg.CreateOpenAsync(_client, "js-badname");

        var response = await _client.PutJsonAsync($"/api/packages/{id}/scripts/a b", new { text = "x" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_script_name", (await response.ReadJsonAsync())!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Asking_for_host_functions_is_validated_and_saved_in_the_manifest()
    {
        var id = await Pkg.CreateOpenAsync(_client, "js-host");

        var unknown = await _client.PutJsonAsync($"/api/packages/{id}/script-host", new { hostFunctions = new[] { "net.fetch" } });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("unknown_host_function", (await unknown.ReadJsonAsync())!["code"]!.GetValue<string>());

        var ok = await _client.PutJsonAsync($"/api/packages/{id}/script-host", new { hostFunctions = new[] { "file.readText", "config.get" } });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(["config.get", "file.readText"], (await ok.ReadJsonAsync())!["hostFunctions"]!.AsArray().Select(f => f!.GetValue<string>()).ToArray());

        var saved = PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "js-host"));
        Assert.Equal(["config.get", "file.readText"], saved.Manifest.Requires!.HostFunctions);

        var trust = (await (await _client.GetAsync($"/api/packages/{id}/trust")).ReadJsonAsync())!;
        Assert.True(trust["required"]!.GetValue<bool>());
        Assert.False(trust["trusted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Libraries_alone_need_no_trust_and_the_package_runs()
    {
        var id = await ImportAsync("js-lib-only", Yaml("return require('text').shout(input);", "    uses: [text]\n"), c => c.SetText("scripts/text.js", TextLib));

        var opened = await OpenAsync(id);
        Assert.False(opened["trust"]!["required"]!.GetValue<bool>());
        Assert.Equal("text", opened["trust"]!["scripts"]!["libraries"]![0]!["name"]!.GetValue<string>());

        var run = await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "source": "saved", "input": "hola" }""");
        var finished = await Http.WaitRunAsync(_client, run);
        Assert.Equal("completed", finished["status"]!.GetValue<string>());
        Assert.Equal("HOLA!", finished["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_package_that_asks_the_host_is_blocked_shows_what_it_asks_and_runs_after_confirmation()
    {
        var id = await ImportAsync(
            "js-asks",
            Yaml("return host.config.get('region') + ':' + require('text').shout(input);", "    uses: [text]\n    allow: [config.get]\n"),
            c =>
            {
                c.SetText("scripts/text.js", TextLib);
                var manifest = c.Manifest.Clone();
                manifest.Requires = new ManifestRequires { HostFunctions = ["config.get"] };
                c.SetManifest(manifest);
            },
            config: """{ "Providers": {}, "Profiles": {}, "Script": { "Config": { "region": "eu" } } }""");

        var opened = await OpenAsync(id);
        var trust = opened["trust"]!;
        Assert.True(trust["required"]!.GetValue<bool>());
        Assert.False(trust["trusted"]!.GetValue<bool>());
        var ask = Assert.Single(trust["scripts"]!["hostFunctions"]!.AsArray())!;
        Assert.Equal("config.get", ask["name"]!.GetValue<string>());
        Assert.True(ask["granted"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(ask["description"]!.GetValue<string>()));
        Assert.Contains("shout", trust["scripts"]!["libraries"]![0]!["code"]!.GetValue<string>());

        var blocked = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "saved", "input": "x" }""");
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Equal("untrusted_package", (await blocked.ReadJsonAsync())!["code"]!.GetValue<string>());

        var confirmed = await _client.PostJsonAsync($"/api/packages/{id}/trust", $$"""{ "hash": "{{trust["hash"]!.GetValue<string>()}}" }""");
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);

        var run = await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "source": "saved", "input": "hi" }""");
        var finished = await Http.WaitRunAsync(_client, run);
        Assert.Equal("completed", finished["status"]!.GetValue<string>());
        Assert.Equal("eu:HI!", finished["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task Editing_a_library_of_a_trusted_package_that_asks_the_host_asks_again()
    {
        var id = await ImportAsync(
            "js-retrust",
            Yaml("return host.config.get('region');", "    allow: [config.get]\n"),
            c =>
            {
                c.SetText("scripts/text.js", TextLib);
                var manifest = c.Manifest.Clone();
                manifest.Requires = new ManifestRequires { HostFunctions = ["config.get"] };
                c.SetManifest(manifest);
            });
        var shown = (await OpenAsync(id))["trust"]!;
        await _client.PostJsonAsync($"/api/packages/{id}/trust", $$"""{ "hash": "{{shown["hash"]!.GetValue<string>()}}" }""");
        Assert.True((await (await _client.GetAsync($"/api/packages/{id}/trust")).ReadJsonAsync())!["trusted"]!.GetValue<bool>());

        await _client.PutJsonAsync($"/api/packages/{id}/scripts/text", new { text = TextLib + "\n// changed" });

        Assert.False((await (await _client.GetAsync($"/api/packages/{id}/trust")).ReadJsonAsync())!["trusted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Validation_shows_the_script_diagnostics_with_the_file_of_a_library()
    {
        var id = await Pkg.CreateOpenAsync(_client, "js-validate");
        await _client.PutJsonAsync($"/api/packages/{id}/scripts/broken", new { text = "exports.x = (;" });

        var validate = await _client.PostJsonAsync($"/api/packages/{id}/validate",
            """{ "document": { "name": "t", "steps": [ { "id": "go", "type": "ScriptStep", "properties": { "script": "return 1;", "uses": ["ghost"] } } ] } }""");

        var result = (await validate.ReadJsonAsync())!;
        Assert.False(result["ok"]!.GetValue<bool>());
        var errors = result["errors"]!.AsArray();
        Assert.Contains(errors, e => e!["file"]?.GetValue<string>() == "scripts/broken.js" && e["code"]!.GetValue<string>() == "script_syntax");
        Assert.Contains(errors, e => e!["stepId"]?.GetValue<string>() == "go" && e["code"]!.GetValue<string>() == "script_library_unknown");
    }
}
