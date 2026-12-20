using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Tests;

/// <summary>Catalog and the content of a package (workflow, config, schemas, prompts, yaml, export) over HTTP: happy paths and errors.</summary>
public sealed class ApiEndpointTests : IClassFixture<WebTestFactory>
{
    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public ApiEndpointTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private const string TwoStepDocument = """
        { "name": "demo", "steps": [
          { "id": "a", "type": "ScriptStep", "properties": { "script": "return 1;" } },
          { "id": "b", "type": "ScriptStep", "dependsOn": ["a"], "properties": { "script": "return input + 1;" } } ] }
        """;

    // ── Catalog ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Catalog_lists_the_registered_steps_and_plugins()
    {
        var response = await _client.GetAsync("/api/catalog");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var node = (await response.ReadJsonAsync())!;

        var tags = node["steps"]!.AsArray().Select(s => s!["tag"]!.GetValue<string>()).ToList();
        Assert.Contains("ScriptStep", tags);
        Assert.Contains("LlmStep", tags);
        Assert.Contains("GroupStep", tags);
        // Plugins are only the ones loaded in this process (none in a bare workspace); the fields of the extension era are gone.
        Assert.Empty(node["plugins"]!.AsArray());
        Assert.Null(node["extensions"]);
        Assert.Null(node["extensionProblems"]);
        Assert.All(node["steps"]!.AsArray(), s => Assert.Null(s!["plugin"]));
        var parallel = node["steps"]!.AsArray().Single(s => s!["tag"]!.GetValue<string>() == "ParallelStep")!;
        Assert.Equal("parallel", parallel["containers"]![0]!["execution"]!.GetValue<string>());
    }

    // ── The seeded example ───────────────────────────────────────────────────

    [Fact]
    public async Task Example_workspace_is_seeded_as_packages_and_listed()
    {
        var node = (await (await _client.GetAsync("/api/packages")).ReadJsonAsync())!.AsArray();
        var names = node.Select(w => w!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("hello-script", names);
        Assert.Contains("greet-llm", names);
        Assert.Contains("ask-and-continue", names);
        var hello = node.Single(p => p!["name"]!.GetValue<string>() == "hello-script")!;
        Assert.True(PackageFormat.IsValidId(hello["id"]!.GetValue<string>()));
        Assert.Equal("hello-script.zip", hello["file"]!.GetValue<string>());
        Assert.NotNull(hello["updatedAt"]);
        Assert.NotNull(hello["open"]);
        Assert.Empty(hello["problems"]!.AsArray());

        // The shared configuration goes to the library, as a config package.
        var library = PackageArchive.Read(Path.Combine(_factory.Workspace, "library", "configs", "default.zip"));
        Assert.Equal("config", library.Manifest.Kind);
    }

    [Theory]
    [InlineData("hello-script")]
    [InlineData("greet-llm")]
    [InlineData("ask-and-continue")]
    public async Task Seeded_packages_open_validate_and_are_linear_without_dependsOn(string name)
    {
        var id = await Pkg.OpenAsync(_client, name);

        var file = (await (await _client.GetAsync($"/api/packages/{id}/workflow")).ReadJsonAsync())!;
        Assert.Equal(name, file["document"]!["name"]!.GetValue<string>());
        Assert.DoesNotContain("dependsOn", file["yaml"]!.GetValue<string>());
        Assert.All(file["document"]!["steps"]!.AsArray(), s => Assert.Null(s!["dependsOn"]));

        var body = new JsonObject { ["document"] = file["document"]!.DeepClone() }.ToJsonString();
        var node = (await (await _client.PostJsonAsync($"/api/packages/{id}/validate", body)).ReadJsonAsync())!;
        Assert.True(node["ok"]!.GetValue<bool>(), node.ToJsonString());
        Assert.Empty(node["warnings"]!.AsArray());
    }

    [Fact]
    public async Task Hello_script_has_its_two_steps_a_default_layout_and_yaml()
    {
        var id = await Pkg.OpenAsync(_client, "hello-script");
        var response = await _client.GetAsync($"/api/packages/{id}/workflow");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var node = (await response.ReadJsonAsync())!;

        Assert.Equal(["greet", "shout"], node["document"]!["steps"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()).ToArray());
        Assert.Contains("type: ScriptStep", node["yaml"]!.GetValue<string>());
        Assert.Equal(1, node["layout"]!["version"]!.GetValue<int>());
    }

    // ── Workflow of an open package ──────────────────────────────────────────

    [Fact]
    public async Task Put_workflow_edits_the_working_copy_and_writes_workflow_and_layout_to_the_zip()
    {
        var id = await Pkg.CreateOpenAsync(_client, "saved-one");
        var zip = Pkg.ZipPath(_factory.Workspace, "saved-one");
        var before = File.ReadAllBytes(zip);

        var body = $$"""{ "document": {{TwoStepDocument}}, "layout": { "version": 1, "positions": { "a": { "x": 10, "y": 20 } }, "viewport": { "x": 1, "y": 2, "zoom": 1.5 }, "collapsed": ["b"] } }""";
        var put = await _client.PutJsonAsync($"/api/packages/{id}/workflow", body);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var yaml = (await put.ReadJsonAsync())!["yaml"]!.GetValue<string>();
        Assert.Contains("id: a", yaml);

        var node = (await (await _client.GetAsync($"/api/packages/{id}/workflow")).ReadJsonAsync())!;
        Assert.Equal(yaml, node["yaml"]!.GetValue<string>());
        Assert.Equal(20, node["layout"]!["positions"]!["a"]!["y"]!.GetValue<double>());
        Assert.Equal("b", node["layout"]!["collapsed"]![0]!.GetValue<string>());
        Assert.Equal(["a"], node["document"]!["steps"]![1]!["dependsOn"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());

        Assert.NotEqual(before, File.ReadAllBytes(zip));
        var saved = PackageArchive.Read(zip);
        Assert.Equal(yaml, saved.TryGetText("workflow.yaml"));
        Assert.NotNull(saved.TryGetText("layout.json"));
        var detail = (await (await _client.GetAsync($"/api/packages/{id}")).ReadJsonAsync())!;
        Assert.False(detail["session"]!["dirty"]!.GetValue<bool>());
        var save = await _client.PostAsync($"/api/packages/{id}/save", null);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.False((await save.ReadJsonAsync())!["changed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Put_without_layout_keeps_the_stored_layout()
    {
        var id = await Pkg.CreateOpenAsync(_client, "keep-layout");
        await _client.PutJsonAsync($"/api/packages/{id}/workflow",
            $$"""{ "document": {{TwoStepDocument}}, "layout": { "version": 1, "positions": { "a": { "x": 5, "y": 6 } } } }""");
        await _client.PutJsonAsync($"/api/packages/{id}/workflow", $$"""{ "document": {{TwoStepDocument}} }""");

        var node = (await (await _client.GetAsync($"/api/packages/{id}/workflow")).ReadJsonAsync())!;
        Assert.Equal(6, node["layout"]!["positions"]!["a"]!["y"]!.GetValue<double>());
    }

    [Fact]
    public async Task Put_workflow_without_document_or_with_malformed_json_is_400()
    {
        var id = await Pkg.CreateOpenAsync(_client, "bad-bodies");
        var noDocument = await _client.PutJsonAsync($"/api/packages/{id}/workflow", "{}");
        Assert.Equal(HttpStatusCode.BadRequest, noDocument.StatusCode);
        Assert.NotNull((await noDocument.ReadJsonAsync())!["error"]);

        var malformed = await _client.PutJsonAsync($"/api/packages/{id}/workflow", "{ not json");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.NotNull((await malformed.ReadJsonAsync())!["error"]);
    }

    [Fact]
    public async Task An_unknown_package_is_404_and_so_is_one_that_is_not_open()
    {
        var unknown = await _client.GetAsync($"/api/packages/{new string('a', 32)}/workflow");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("package_not_open", (await unknown.ReadJsonAsync())!["code"]!.GetValue<string>());

        var invalid = await _client.GetAsync("/api/packages/does-not-exist/workflow");
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.Contains("does-not-exist", (await invalid.ReadJsonAsync())!["error"]!.GetValue<string>());

        var id = await Pkg.CreateOpenAsync(_client, "closed-one");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsync($"/api/packages/{id}/close", null)).StatusCode);
        var closed = await _client.GetAsync($"/api/packages/{id}/workflow");
        Assert.Equal(HttpStatusCode.NotFound, closed.StatusCode);
        Assert.Equal("package_not_open", (await closed.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/packages/{new string('b', 32)}")).StatusCode);
    }

    [Fact]
    public async Task To_yaml_and_from_yaml_round_trip()
    {
        var yaml = (await (await _client.PostJsonAsync("/api/workflows/to-yaml", $$"""{ "document": {{TwoStepDocument}} }""")).ReadJsonAsync())!["yaml"]!.GetValue<string>();
        Assert.StartsWith("name: demo", yaml);

        var response = await _client.PostJsonAsync("/api/workflows/from-yaml", new JsonObject { ["yaml"] = yaml }.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var document = (await response.ReadJsonAsync())!["document"]!;
        Assert.Equal("demo", document["name"]!.GetValue<string>());
        Assert.Equal("b", document["steps"]![1]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task From_yaml_with_a_broken_document_is_422_with_located_errors()
    {
        var yaml = "name: x\nsteps:\n  - type: ScriptStep\n";
        var response = await _client.PostJsonAsync("/api/workflows/from-yaml", new JsonObject { ["yaml"] = yaml }.ToJsonString());
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        var node = (await response.ReadJsonAsync())!;
        Assert.NotNull(node["error"]);
        var first = node["errors"]![0]!;
        Assert.NotNull(first["message"]);
        Assert.True(first["line"]!.GetValue<int>() >= 1);
    }

    [Fact]
    public async Task Validate_reports_ok_for_a_good_document_and_errors_for_a_bad_one()
    {
        var id = await Pkg.CreateOpenAsync(_client, "validate-me");
        var ok = (await (await _client.PostJsonAsync($"/api/packages/{id}/validate", $$"""{ "document": {{TwoStepDocument}} }""")).ReadJsonAsync())!;
        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Empty(ok["errors"]!.AsArray());
        // TwoStepDocument has a dependsOn: warning only, ok and errors untouched.
        var warning = Assert.Single(ok["warnings"]!.AsArray())!;
        Assert.Equal("b", warning["stepId"]!.GetValue<string>());
        Assert.Contains("dependsOn puede reordenar la ejecución", warning["message"]!.GetValue<string>());

        const string bad = """{ "document": { "name": "bad", "steps": [ { "id": "a", "type": "NoSuchStep", "properties": {} }, { "id": "a", "type": "ScriptStep", "properties": {} } ] } }""";
        var response = await _client.PostJsonAsync($"/api/packages/{id}/validate", bad);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var node = (await response.ReadJsonAsync())!;
        Assert.False(node["ok"]!.GetValue<bool>());
        Assert.NotEmpty(node["errors"]!.AsArray());
        Assert.NotNull(node["errors"]![0]!["message"]);
    }

    [Fact]
    public async Task Validation_warns_about_schemas_and_prompts_no_step_uses()
    {
        var id = await Pkg.CreateOpenAsync(_client, "orphans");
        await _client.PutJsonAsync($"/api/packages/{id}/schemas/unused", """{ "type": "object" }""");
        await _client.PutJsonAsync($"/api/packages/{id}/prompts/unused", """{ "text": "x" }""");

        var node = (await (await _client.PostJsonAsync($"/api/packages/{id}/validate", $$"""{ "document": {{TwoStepDocument}} }""")).ReadJsonAsync())!;

        Assert.True(node["ok"]!.GetValue<bool>());
        var messages = node["warnings"]!.AsArray().Select(w => w!["message"]!.GetValue<string>()).ToList();
        Assert.Contains(messages, m => m.Contains("unused") && m.Contains("schema", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(messages, m => m.Contains("unused") && m.Contains("prompt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Yaml_downloads_the_workflow_of_the_working_copy()
    {
        var id = await Pkg.OpenAsync(_client, "hello-script");
        var response = await _client.GetAsync($"/api/packages/{id}/yaml");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("text/yaml", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("hello-script.yaml", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        Assert.Contains("name: hello-script", await response.Content.ReadAsStringAsync());
    }

    // ── Export ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Export_keep_downloads_the_saved_zip_strip_lists_its_variables_and_anything_else_400()
    {
        var id = await Pkg.IdAsync(_client, "hello-script");

        var keep = await _client.GetAsync($"/api/packages/{id}/export?secrets=keep");
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        Assert.Equal("application/zip", keep.Content.Headers.ContentType!.MediaType);
        Assert.Equal("hello-script.zip", keep.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        Assert.Equal(File.ReadAllBytes(Pkg.ZipPath(_factory.Workspace, "hello-script")), await keep.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/packages/{id}/export")).StatusCode);

        // Nothing to strip in the example (its key is a ${VAR} reference): the zip comes back, with an empty list of variables.
        var strip = await _client.GetAsync($"/api/packages/{id}/export?secrets=strip");
        Assert.Equal(HttpStatusCode.OK, strip.StatusCode);
        Assert.Equal(string.Empty, Assert.Single(strip.Headers.GetValues("X-Required-Variables")));

        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync($"/api/packages/{id}/export?secrets=maybe")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/packages/{new string('c', 32)}/export")).StatusCode);
    }

    // ── Config ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Config_example_uses_a_variable_reference_for_the_key_and_a_relative_storage()
    {
        var id = await Pkg.OpenAsync(_client, "hello-script");
        var node = (await (await _client.GetAsync($"/api/packages/{id}/config")).ReadJsonAsync())!;
        Assert.Equal("${OPENAI_API_KEY}", node["Providers"]!["openai"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("openai", node["Profiles"]!["default"]!["Provider"]!.GetValue<string>());
        Assert.Equal("contexts", node["Storage"]!["Context"]!["Directory"]!.GetValue<string>());
        Assert.Equal("conversations", node["Storage"]!["Conversation"]!["Directory"]!.GetValue<string>());
    }

    [Fact]
    public async Task Config_literal_keys_are_masked_on_read_and_kept_when_the_mask_comes_back()
    {
        var id = await Pkg.CreateOpenAsync(_client, "keys");
        const string secret = "sk-super-secret-1234567890";
        var config = new JsonObject
        {
            ["Providers"] = new JsonObject { ["p"] = new JsonObject { ["ServiceType"] = "openai", ["BaseUrl"] = "http://localhost:1", ["ApiKey"] = secret } },
            ["Profiles"] = new JsonObject { ["default"] = new JsonObject { ["Provider"] = "p", ["Model"] = "m" } },
            ["DefaultProfile"] = "default"
        };

        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config", config.ToJsonString()));

        var text = await (await _client.GetAsync($"/api/packages/{id}/config")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, text);
        Assert.Equal("********", JsonNode.Parse(text)!["Providers"]!["p"]!["ApiKey"]!.GetValue<string>());

        // Saved into the zip encrypted (the protector of this OS user, until P2), never in clear.
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/save", null)).StatusCode);
        string StoredKey() => JsonNode.Parse(PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "keys")).TryGetText("config.json")!)!["Providers"]!["p"]!["ApiKey"]!.GetValue<string>();
        var encrypted = StoredKey();
        Assert.StartsWith("enc:v1:", encrypted);
        Assert.DoesNotContain(secret, PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "keys")).TryGetText("config.json")!);

        // The browser sends the masked value back: the stored key stays, byte for byte.
        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config", text));
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/save", null)).StatusCode);
        Assert.Equal(encrypted, StoredKey());
    }

    [Fact]
    public async Task Config_with_a_role_on_a_missing_provider_is_422_with_messages()
    {
        var id = await Pkg.CreateOpenAsync(_client, "bad-role");
        const string config = """{ "Providers": {}, "Profiles": { "default": { "Provider": "ghost", "Model": "m" } }, "DefaultProfile": "default" }""";
        var response = await _client.PutJsonAsync($"/api/packages/{id}/config", config);
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        var node = (await response.ReadJsonAsync())!;
        Assert.Contains("ghost", node["errors"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task Config_that_is_not_an_object_is_400()
    {
        var id = await Pkg.CreateOpenAsync(_client, "bad-config");
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PutJsonAsync($"/api/packages/{id}/config", "[1,2]")).StatusCode);
    }

    // ── Schemas ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Schemas_list_read_write_and_delete_inside_the_package()
    {
        var id = await Pkg.OpenAsync(_client, "greet-llm");
        var names = (await (await _client.GetAsync($"/api/packages/{id}/schemas")).ReadJsonAsync())!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains("greeting", names);

        var read = (await (await _client.GetAsync($"/api/packages/{id}/schemas/greeting")).ReadJsonAsync())!;
        Assert.Equal("object", read["type"]!.GetValue<string>());

        const string schema = """{ "type": "object", "properties": { "n": { "type": "integer" } } }""";
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/schemas/counter", schema)).StatusCode);
        Assert.Equal("integer", (await (await _client.GetAsync($"/api/packages/{id}/schemas/counter")).ReadJsonAsync())!["properties"]!["n"]!["type"]!.GetValue<string>());
        // The edit is also in the zip, written by itself.
        Assert.Contains("counter", PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "greet-llm")).SchemaNames);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/packages/{id}/schemas/counter")).StatusCode);
        Assert.DoesNotContain("counter", PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "greet-llm")).SchemaNames);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/packages/{id}/schemas/counter")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/packages/{id}/schemas/counter")).StatusCode);
    }

    [Fact]
    public async Task A_schema_that_is_not_a_json_schema_is_422_and_nothing_is_written()
    {
        var id = await Pkg.CreateOpenAsync(_client, "broken-schema");
        var response = await _client.PutJsonAsync($"/api/packages/{id}/schemas/broken", """{ "type": "object", "properties": "oops" }""");
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Empty((await (await _client.GetAsync($"/api/packages/{id}/schemas")).ReadJsonAsync())!.AsArray());
    }

    // ── Prompts ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Prompts_are_markdown_entries_with_list_read_write_and_delete()
    {
        var id = await Pkg.OpenAsync(_client, "greet-llm");
        var names = (await (await _client.GetAsync($"/api/packages/{id}/prompts")).ReadJsonAsync())!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains("greeter", names);
        Assert.Contains("friendly", (await (await _client.GetAsync($"/api/packages/{id}/prompts/greeter")).ReadJsonAsync())!["text"]!.GetValue<string>());

        var put = await _client.PutJsonAsync($"/api/packages/{id}/prompts/new-prompt", """{ "text": "Line 1\nLínea 2 ñ" }""");
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        Assert.Equal("Line 1\nLínea 2 ñ", (await (await _client.GetAsync($"/api/packages/{id}/prompts/new-prompt")).ReadJsonAsync())!["text"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/packages/{id}/prompts/new-prompt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/packages/{id}/prompts/new-prompt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/packages/{id}/prompts/new-prompt")).StatusCode);
    }

    [Fact]
    public async Task Put_prompt_without_text_is_400()
    {
        var id = await Pkg.CreateOpenAsync(_client, "empty-prompt");
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PutJsonAsync($"/api/packages/{id}/prompts/empty", "{}")).StatusCode);
    }

    // ── Unknown routes ───────────────────────────────────────────────────────

    [Fact]
    public async Task Unknown_api_route_is_a_json_404_not_the_spa()
    {
        var response = await _client.GetAsync("/api/nope");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.NotNull((await response.ReadJsonAsync())!["error"]);
    }
}
