using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// The library's templates over HTTP (specification §7, cases 22-30 of §14): save a selection with parameters, list, read, edit, rename,
/// import, export, delete, and instantiate into an open package (typed parameters, prefix, unique ids, prompts and schemas copied, renamed
/// or reused, role and tool warnings, trust, the origin and its «changed» state). No LLM is ever called.
/// </summary>
public sealed class LibraryTemplateEndpointTests : IClassFixture<WebTestFactory>
{
    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public LibraryTemplateEndpointTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    // ── Templates written by hand (as they would arrive imported) ──────────────

    private const string RunYaml = """
        template: tpl-run
        description: Two scripts, the first one answers a word.
        parameters:
          type: object
          properties:
            word: { type: string, default: hi }
          additionalProperties: false
        steps:
          - id: first
            type: ScriptStep
            script: |
              return "${{ params.word }}";
          - id: second
            type: ScriptStep
            script: |
              return input + "!";
        """;

    private const string TypedYaml = """
        template: tpl-typed
        parameters:
          type: object
          properties:
            n: { type: integer, minimum: 1 }
            word: { type: string, default: hi }
          additionalProperties: false
        steps:
          - id: timed
            type: ScriptStep
            timeoutMs: "${{ params.n }}"
            script: |
              return "${{ params.word }}";
        """;

    private const string PromptYaml = """
        template: tpl-prompt
        parameters:
          type: object
          properties:
            rol: { type: string, description: LLM profile, x-editor: profile }
            tone: { type: string, default: calm }
          required: [rol]
          additionalProperties: false
        steps:
          - id: speak
            type: LlmStep
            profileName: "${{ params.rol }}"
            systemPrompt: tpl_prompt
            userPrompt: Say hi
            useConversationHistory: false
            outputSchema: TplOut
        """;

    private const string ToolsYaml = """
        template: tpl-tools
        steps:
          - id: tooled
            type: LlmStep
            userPrompt: Use the tools
            tools: [ghost_tool, view_file]
        """;

    private const string TplOutSchema = """{"type":"object","properties":{"a":{"type":"string"}}}""";

    private static byte[] TemplateZip(string name, string yaml, Dictionary<string, string>? prompts = null, Dictionary<string, string>? schemas = null)
    {
        var contents = new PackageContents(PackageManifest.Create(name, PackageFormat.KindTemplate));
        contents.SetText("template.yaml", yaml);
        foreach (var (prompt, text) in prompts ?? [])
        {
            contents.SetText($"prompts/{prompt}.md", text);
        }

        foreach (var (schema, json) in schemas ?? [])
        {
            contents.SetText($"schemas/{schema}.json", json);
        }

        return PackageArchive.Write(contents);
    }

    [Fact]
    public async Task A_put_without_schemas_and_prompts_keeps_the_ones_the_template_carries()
    {
        await ImportAsync(
            "tpl-keep",
            """
            template: tpl-keep
            steps:
              - id: a
                type: ScriptStep
                script: "return 1;"
            """,
            new Dictionary<string, string> { ["kept_prompt"] = "hello" }, new Dictionary<string, string> { ["KeptSchema"] = "{ \"type\": \"object\" }" });
        var detail = (await (await _client.GetAsync("/api/library/templates/tpl-keep")).ReadJsonAsync())!;

        // The editor only has the names of the resources (GET), so it sends neither kind: they must survive.
        var content = new JsonObject { ["description"] = "Edited", ["steps"] = detail["template"]!["steps"]!.DeepClone() };
        Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync("/api/library/templates/tpl-keep", content.ToJsonString())).StatusCode);

        var after = (await (await _client.GetAsync("/api/library/templates/tpl-keep")).ReadJsonAsync())!;
        Assert.Equal("Edited", after["template"]!["description"]!.GetValue<string>());
        Assert.Equal(["kept_prompt"], after["prompts"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(["KeptSchema"], after["schemas"]!.AsArray().Select(p => p!.GetValue<string>()));

        // Sending a kind replaces that kind: an empty object removes them.
        content["prompts"] = new JsonObject();
        Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync("/api/library/templates/tpl-keep", content.ToJsonString())).StatusCode);
        var emptied = (await (await _client.GetAsync("/api/library/templates/tpl-keep")).ReadJsonAsync())!;
        Assert.Empty(emptied["prompts"]!.AsArray());
        Assert.Equal(["KeptSchema"], emptied["schemas"]!.AsArray().Select(p => p!.GetValue<string>()));
    }

    private async Task ImportAsync(string name, string yaml, Dictionary<string, string>? prompts = null, Dictionary<string, string>? schemas = null)
    {
        var response = await _client.PostAsync($"/api/library/templates/import?name={name}", Pkg.ZipBody(TemplateZip(name, yaml, prompts, schemas)));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    private async Task<string> NewPackageAsync(string name) => await Pkg.CreateOpenAsync(_client, name);

    private async Task<(HttpStatusCode Status, JsonNode Body)> InstantiateAsync(string template, object body)
    {
        var response = await _client.PostJsonAsync($"/api/library/templates/{template}/instantiate", body);
        return (response.StatusCode, (await response.ReadJsonAsync())!);
    }

    private static string[] Ids(JsonNode result) => [.. result["steps"]!.AsArray().Select(s => s!["id"]!.GetValue<string>())];

    private static JsonObject Document(string name, params JsonNode[][] groups)
        => new() { ["name"] = name, ["steps"] = new JsonArray([.. groups.SelectMany(g => g).Select(s => s.DeepClone())]) };

    private static JsonNode[] Steps(JsonNode result) => [.. result["steps"]!.AsArray().Select(s => s!)];

    private async Task<JsonNode> PromptAsync(string id, string name)
        => (await (await _client.GetAsync($"/api/packages/{id}/prompts/{name}")).ReadJsonAsync())!;

    // ── Case 22, 23: unique ids, a prefix, plain steps that run ──────────────────

    [Fact]
    public async Task Instantiating_twice_gives_unique_ids_with_plain_steps_that_run_and_a_prefix_renames_them_all()
    {
        await ImportAsync("tpl-run", RunYaml);
        var target = await NewPackageAsync("inst-run");

        var (status1, first) = await InstantiateAsync("tpl-run", new { package = target, @params = new { word = "hi" }, existingIds = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, status1);
        Assert.Equal(["first", "second"], Ids(first));
        Assert.Equal(["first", "second"], first["stepIds"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.DoesNotContain("${{", first.ToJsonString());
        Assert.NotNull(first["layout"]);
        Assert.NotNull(first["resources"]);
        Assert.NotNull(first["warnings"]);

        // The client's document may have steps nobody saved: it sends its ids.
        var (_, second) = await InstantiateAsync("tpl-run", new { package = target, @params = new { word = "hi" }, existingIds = Ids(first) });
        Assert.Equal(["first_2", "second_2"], Ids(second));

        var (_, prefixed) = await InstantiateAsync("tpl-run", new { package = target, prefix = "revisar", existingIds = Ids(first).Concat(Ids(second)) });
        Assert.Equal(["revisar_first", "revisar_second"], Ids(prefixed));

        // The frontend puts the steps in the document: the YAML has no `${{` and runs with no library.
        var document = Document("inserted", Steps(first), Steps(second));
        Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync($"/api/packages/{target}/workflow", new { document })).StatusCode);
        var yaml = await (await _client.GetAsync($"/api/packages/{target}/yaml")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("${{", yaml);
        var runId = await Http.StartRunAsync(_client, $$"""{ "package": "{{target}}", "input": "x" }""");
        var run = await Http.WaitRunAsync(_client, runId);
        Assert.Equal("completed", run["status"]!.GetValue<string>());
        Assert.Contains("hi!", run["result"]!.ToJsonString());

        // The instantiation only wrote the origin into the working copy; the library is untouched.
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync("/api/library/templates/ghost/instantiate", new { package = target })).StatusCode);
    }

    // ── Case 24: typed parameters ─────────────────────────────────────────────

    [Fact]
    public async Task A_whole_value_keeps_its_json_type_a_string_for_an_integer_is_422_and_an_absent_optional_removes_the_property()
    {
        await ImportAsync("tpl-typed", TypedYaml);
        var target = await NewPackageAsync("inst-typed");

        var (status, typed) = await InstantiateAsync("tpl-typed", new { package = target, @params = new { n = 3, word = "yo" } });
        Assert.Equal(HttpStatusCode.OK, status);
        var step = typed["steps"]![0]!;
        Assert.Equal(JsonValueKind.Number, step["properties"]!["timeoutMs"]!.GetValueKind());
        Assert.Equal(3, step["properties"]!["timeoutMs"]!.GetValue<int>());
        Assert.Contains("yo", step["properties"]!["script"]!.GetValue<string>());

        var (badStatus, bad) = await InstantiateAsync("tpl-typed", new { package = target, @params = new { n = "3" } });
        Assert.Equal((HttpStatusCode)422, badStatus);
        Assert.Equal("invalid_parameters", bad["code"]!.GetValue<string>());
        Assert.Equal("n", bad["errors"]![0]!["parameter"]!.GetValue<string>());

        var (unknownStatus, unknown) = await InstantiateAsync("tpl-typed", new { package = target, @params = new { nope = 1 } });
        Assert.Equal((HttpStatusCode)422, unknownStatus);
        Assert.Equal("invalid_parameters", unknown["code"]!.GetValue<string>());

        var (absentStatus, absent) = await InstantiateAsync("tpl-typed", new { package = target });
        Assert.Equal(HttpStatusCode.OK, absentStatus);
        Assert.Null(absent["steps"]![0]!["properties"]!["timeoutMs"]);
        Assert.Contains("hi", absent["steps"]![0]!["properties"]!["script"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/templates/tpl-typed/instantiate", new { package = target, prefix = "1bad prefix" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/templates/tpl-typed/instantiate", "{}")).StatusCode);
    }

    // ── Cases 25, 26, 27: prompts, schemas, roles ───────────────────────────────

    [Fact]
    public async Task Prompts_and_schemas_are_copied_renamed_or_reused_and_a_missing_role_is_a_warning()
    {
        await ImportAsync("tpl-prompt", PromptYaml,
            prompts: new() { ["tpl_prompt"] = "Speak in a ${{ params.tone }} tone." },
            schemas: new() { ["TplOut"] = TplOutSchema });
        var target = await NewPackageAsync("inst-prompt");

        // First: both resources are copied, with the parameter substituted in the prompt (case 25).
        var (status, first) = await InstantiateAsync("tpl-prompt", new { package = target, @params = new { rol = "ghost-role", tone = "angry" } });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["tpl_prompt"], first["resources"]!["prompts"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(["TplOut"], first["resources"]!["schemas"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal("Speak in a angry tone.", (await PromptAsync(target, "tpl_prompt"))["text"]!.GetValue<string>());
        Assert.Equal("tpl_prompt", first["steps"]![0]!["properties"]!["systemPrompt"]!.GetValue<string>());
        // Case 27: the role does not exist in the package, and the insertion went ahead with a warning that names it.
        Assert.Contains("ghost-role", first["warnings"]!.ToJsonString());

        // Same name, other content: tpl_prompt_2, and the step points at it (case 25). The schema is the same: reused (case 26).
        var (_, second) = await InstantiateAsync("tpl-prompt", new { package = target, @params = new { rol = "r", tone = "calm" }, existingIds = Ids(first) });
        Assert.Equal("tpl_prompt_2", second["steps"]![0]!["properties"]!["systemPrompt"]!.GetValue<string>());
        Assert.Equal("tpl_prompt_2", second["resources"]!["renamed"]!["prompts/tpl_prompt"]!.GetValue<string>());
        Assert.Empty(second["resources"]!["schemas"]!.AsArray());
        Assert.Equal("Speak in a calm tone.", (await PromptAsync(target, "tpl_prompt_2"))["text"]!.GetValue<string>());
        Assert.Equal("TplOut", second["steps"]![0]!["outputSchema"]!.GetValue<string>());

        // Third with the second's content: the renamed prompt is reused, nothing new is written.
        var (_, third) = await InstantiateAsync("tpl-prompt", new { package = target, @params = new { rol = "r", tone = "calm" }, existingIds = Ids(first).Concat(Ids(second)) });
        Assert.Equal("tpl_prompt_2", third["steps"]![0]!["properties"]!["systemPrompt"]!.GetValue<string>());
        Assert.Empty(third["resources"]!["prompts"]!.AsArray());
        Assert.Equal(["tpl_prompt", "tpl_prompt_2"], (await (await _client.GetAsync($"/api/packages/{target}/prompts")).ReadJsonAsync())!.AsArray().Select(p => p!.GetValue<string>()).Order());

        // Case 26: a package with another schema of that name gets TplOut_2 and the step points at it.
        var other = await NewPackageAsync("inst-schema-other");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{other}/schemas/TplOut", """{ "type": "object", "properties": { "b": { "type": "number" } } }""")).StatusCode);
        var (_, renamed) = await InstantiateAsync("tpl-prompt", new { package = other, @params = new { rol = "r" } });
        Assert.Equal("TplOut_2", renamed["steps"]![0]!["outputSchema"]!.GetValue<string>());
        Assert.Equal("TplOut_2", renamed["resources"]!["renamed"]!["schemas/TplOut"]!.GetValue<string>());

        // And one with the same schema (the same JSON) reuses it.
        var same = await NewPackageAsync("inst-schema-same");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{same}/schemas/TplOut", TplOutSchema)).StatusCode);
        var (_, reused) = await InstantiateAsync("tpl-prompt", new { package = same, @params = new { rol = "r" } });
        Assert.Equal("TplOut", reused["steps"]![0]!["outputSchema"]!.GetValue<string>());
        Assert.Empty(reused["resources"]!["schemas"]!.AsArray());

        // A role that exists is no warning.
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{same}/config",
            """{ "Providers": { "p": { "ServiceType": "openai", "BaseUrl": "http://localhost:1", "ApiKey": "${LIB_TEST_KEY}" } }, "Profiles": { "writer": { "Provider": "p", "Model": "m" } }, "DefaultProfile": "writer" }""")).StatusCode);
        var (_, known) = await InstantiateAsync("tpl-prompt", new { package = same, @params = new { rol = "writer" }, existingIds = Ids(reused) });
        Assert.DoesNotContain("writer", known["warnings"]!.ToJsonString());
    }

    // ── Tools and trust ────────────────────────────────────────────────────────

    [Fact]
    public async Task Tools_are_checked_against_the_packages_tools_only_when_it_is_trusted()
    {
        await ImportAsync("tpl-tools", ToolsYaml);

        // A trusted package (created here, no MCP): its file tools are listed and the one that does not exist is a warning.
        var trusted = await NewPackageAsync("inst-tools-trusted");
        var (status, result) = await InstantiateAsync("tpl-tools", new { package = trusted });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("ghost_tool", result["warnings"]!.ToJsonString());

        // An imported package that would start an MCP server: nothing is listed (nothing is started), and the warning says why.
        var config = new JsonObject
        {
            ["Providers"] = new JsonObject(),
            ["Profiles"] = new JsonObject(),
            ["Mcp"] = new JsonArray(new JsonObject { ["Name"] = "files", ["TransportType"] = "Stdio", ["Command"] = "definitely-not-installed-mcp" })
        }.ToJsonString();
        var foreign = Pkg.WriteZip(_factory.Workspace, "inst-tools-foreign", Pkg.EmptyWorkflow, config);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{foreign}/open", null)).StatusCode);
        var (foreignStatus, skipped) = await InstantiateAsync("tpl-tools", new { package = foreign });
        Assert.Equal(HttpStatusCode.OK, foreignStatus);
        Assert.Contains("confianza", skipped["warnings"]!.ToJsonString());
        Assert.DoesNotContain("ghost_tool", skipped["warnings"]!.ToJsonString());
    }

    // ── Case 28: save a selection as a template ──────────────────────────────

    private const string SourceDocument = """
        { "name": "source", "steps": [
          { "id": "draft", "type": "ScriptStep", "properties": { "script": "context.set(\"draft1\", input); return input;" } },
          { "id": "write", "type": "LlmStep", "properties": { "profileName": "writer", "systemPrompt": "tpl_sys", "userPrompt": "hi", "useConversationHistory": false } },
          { "id": "last", "type": "ScriptStep", "properties": { "script": "return input;" } } ] }
        """;

    private async Task<string> SourcePackageAsync(string name)
    {
        var id = await NewPackageAsync(name);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/prompts/tpl_sys", """{ "text": "You are brief." }""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync($"/api/packages/{id}/workflow", $$"""{ "document": {{SourceDocument}} }""")).StatusCode);
        return id;
    }

    [Fact]
    public async Task A_selection_is_saved_as_a_template_with_the_parameters_the_user_picks_and_inserting_with_defaults_reproduces_it()
    {
        var source = await SourcePackageAsync("tpl-source");

        // Step 1 of the dialog: what the selection holds and what could become a parameter.
        var suggest = await _client.PostJsonAsync("/api/library/templates/suggest", new { package = source, stepIds = new[] { "draft", "write" } });
        Assert.Equal(HttpStatusCode.OK, suggest.StatusCode);
        var info = (await suggest.ReadJsonAsync())!;
        Assert.Equal(["draft", "write"], info["stepIds"]!.AsArray().Select(s => s!.GetValue<string>()));
        var candidates = info["candidates"]!.AsArray();
        var role = candidates.Single(c => c!["kind"]!.GetValue<string>() == "profile")!;
        Assert.Equal("profileName:write", role["key"]!.GetValue<string>());
        Assert.True(role["selected"]!.GetValue<bool>());
        Assert.Equal("writer", role["value"]!.GetValue<string>());
        var contextKey = candidates.Single(c => c!["kind"]!.GetValue<string>() == "contextKey")!;
        Assert.Equal("contextKey:draft1", contextKey["key"]!.GetValue<string>());
        Assert.False(contextKey["selected"]!.GetValue<bool>());
        Assert.Contains(candidates, c => c!["kind"]!.GetValue<string>() == "prompt");
        Assert.Equal(["tpl_sys"], info["prompts"]!.AsArray().Select(p => p!.GetValue<string>()));

        // The same with a document that has unsaved steps, and the errors.
        Assert.Equal(HttpStatusCode.OK, (await _client.PostJsonAsync("/api/library/templates/suggest", new { package = source, stepIds = new[] { "last" } })).StatusCode);
        var notSiblings = await _client.PostJsonAsync("/api/library/templates/suggest", new { package = source, stepIds = new[] { "draft", "last" } });
        Assert.Equal((HttpStatusCode)422, notSiblings.StatusCode);
        Assert.Equal("invalid_selection", (await notSiblings.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.Equal((HttpStatusCode)422, (await _client.PostJsonAsync("/api/library/templates/suggest", new { package = source, stepIds = new[] { "nope" } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/templates/suggest", new { package = source })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync("/api/library/templates/suggest", new { package = new string('b', 32), stepIds = new[] { "draft" } })).StatusCode);

        // Step 2: save it with two parameters.
        var parameters = new[] { new { key = "profileName:write", name = "rol" }, new { key = "contextKey:draft1", name = "clave" } };
        var saved = await _client.PostJsonAsync("/api/library/templates",
            new { name = "saved-sel", description = "From a selection", fromPackage = source, stepIds = new[] { "draft", "write" }, parameters });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        var summary = (await saved.ReadJsonAsync())!;
        Assert.Equal("template", summary["kind"]!.GetValue<string>());
        Assert.Equal(2, summary["steps"]!.GetValue<int>());
        Assert.Equal(["rol", "clave"], summary["parameters"]!.AsArray().Select(p => p!.GetValue<string>()));

        var detail = (await (await _client.GetAsync("/api/library/templates/saved-sel")).ReadJsonAsync())!;
        Assert.Contains("${{ params.clave }}", detail["template"]!["steps"]![0]!["properties"]!["script"]!.GetValue<string>());
        Assert.Equal("${{ params.rol }}", detail["template"]!["steps"]![1]!["properties"]!["profileName"]!.GetValue<string>());
        Assert.Equal("writer", detail["parameters"]!["properties"]!["rol"]!["default"]!.GetValue<string>());
        Assert.Equal("draft1", detail["parameters"]!["properties"]!["clave"]!["default"]!.GetValue<string>());
        Assert.Equal(["rol"], detail["requires"]!["profileParameters"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(["tpl_sys"], detail["prompts"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(detail["sha256"]!.GetValue<string>()));
        Assert.NotNull(detail["manifest"]);

        // Inserting with no values reproduces the selection (the defaults are the original values).
        var target = await NewPackageAsync("tpl-source-target");
        var (status, inserted) = await InstantiateAsync("saved-sel", new { package = target });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("context.set(\"draft1\", input); return input;", inserted["steps"]![0]!["properties"]!["script"]!.GetValue<string>());
        Assert.Equal("writer", inserted["steps"]![1]!["properties"]!["profileName"]!.GetValue<string>());
        Assert.Equal(["tpl_sys"], inserted["resources"]!["prompts"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal("You are brief.", (await PromptAsync(target, "tpl_sys"))["text"]!.GetValue<string>());
        Assert.Contains("writer", inserted["warnings"]!.ToJsonString());

        // And with a value of its own.
        var (_, custom) = await InstantiateAsync("saved-sel", new { package = target, @params = new { clave = "draft2" }, existingIds = Ids(inserted) });
        Assert.Contains("draft2", custom["steps"]![0]!["properties"]!["script"]!.GetValue<string>());

        // Errors of saving.
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostJsonAsync("/api/library/templates",
            new { name = "saved-sel", fromPackage = source, stepIds = new[] { "last" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await _client.PostJsonAsync("/api/library/templates",
            new { name = "saved-sel", fromPackage = source, stepIds = new[] { "last" }, overwrite = true })).StatusCode);
        var reserved = await _client.PostJsonAsync("/api/library/templates",
            new { name = "bad-params", fromPackage = source, stepIds = new[] { "draft" }, parameters = new[] { new { key = "contextKey:draft1", name = "id" } } });
        Assert.Equal((HttpStatusCode)422, reserved.StatusCode);
        var reservedBody = (await reserved.ReadJsonAsync())!;
        Assert.Equal("invalid_template", reservedBody["code"]!.GetValue<string>());
        Assert.NotEmpty(reservedBody["errors"]!.AsArray());
        var unknownKey = await _client.PostJsonAsync("/api/library/templates",
            new { name = "bad-key", fromPackage = source, stepIds = new[] { "draft" }, parameters = new[] { new { key = "contextKey:nothing", name = "x" } } });
        Assert.Equal((HttpStatusCode)422, unknownKey.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/templates", new { name = "no-package", stepIds = new[] { "draft" } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/templates", new { fromPackage = source, stepIds = new[] { "draft" } })).StatusCode);
        Assert.False(File.Exists(Path.Combine(_factory.Workspace, "library", "templates", "bad-params.zip")));
    }

    // ── RF-20, RF-24, RF-25: list, read, edit, rename, export, import, delete ─────────

    [Fact]
    public async Task Templates_are_listed_read_edited_renamed_exported_imported_and_deleted()
    {
        await ImportAsync("tpl-manage", RunYaml);
        File.WriteAllBytes(Path.Combine(_factory.Workspace, "library", "templates", "junk.zip"), "not a zip"u8.ToArray());

        var list = (await (await _client.GetAsync("/api/library/templates")).ReadJsonAsync())!.AsArray();
        var item = list.Single(t => t!["name"]!.GetValue<string>() == "tpl-manage")!;
        Assert.Equal(2, item["steps"]!.GetValue<int>());
        Assert.Equal(["word"], item["parameters"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.NotNull(item["requires"]);
        Assert.False(string.IsNullOrEmpty(item["sha256"]!.GetValue<string>()));
        Assert.Equal("Two scripts, the first one answers a word.", item["description"]!.GetValue<string>());
        // A zip that is not a package is listed with its problem instead of breaking the list.
        var junk = list.Single(t => t!["name"]!.GetValue<string>() == "junk")!;
        Assert.Null(junk["id"]);
        Assert.StartsWith("invalid:", junk["problems"]![0]!.GetValue<string>());
        File.Delete(Path.Combine(_factory.Workspace, "library", "templates", "junk.zip"));

        // RF-24, RF-25: the whole content is replaced (here: the description changes, the rest comes back as it was).
        var detail = (await (await _client.GetAsync("/api/library/templates/tpl-manage")).ReadJsonAsync())!;
        var content = new JsonObject
        {
            ["description"] = "Edited",
            ["parameters"] = detail["parameters"]!.DeepClone(),
            ["steps"] = detail["template"]!["steps"]!.DeepClone(),
            ["schemas"] = new JsonObject(),
            ["prompts"] = new JsonObject()
        };
        var put = await _client.PutJsonAsync("/api/library/templates/tpl-manage", content.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal("Edited", (await put.ReadJsonAsync())!["description"]!.GetValue<string>());
        Assert.NotEqual(detail["sha256"]!.GetValue<string>(), (await (await _client.GetAsync("/api/library/templates/tpl-manage")).ReadJsonAsync())!["sha256"]!.GetValue<string>());

        // An edit that breaks the rules of a template (§7.1) is 422 and writes nothing.
        content["steps"]![0]!["properties"]!["script"] = "return \"${{ params.ghost }}\";";
        var broken = await _client.PutJsonAsync("/api/library/templates/tpl-manage", content.ToJsonString());
        Assert.Equal((HttpStatusCode)422, broken.StatusCode);
        Assert.Equal("invalid_template", (await broken.ReadJsonAsync())!["code"]!.GetValue<string>());
        content["steps"]![0]!["properties"]!["script"] = "return 1;";
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PutJsonAsync("/api/library/templates/ghost", content.ToJsonString())).StatusCode);

        // Rename, export, import under another name (and a config zip is the wrong kind).
        Assert.Equal(HttpStatusCode.OK, (await _client.PostJsonAsync("/api/library/templates/tpl-manage/rename", new { name = "tpl-renamed" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/library/templates/tpl-manage")).StatusCode);
        var export = await _client.GetAsync("/api/library/templates/tpl-renamed/export");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var bytes = await export.Content.ReadAsByteArrayAsync();
        Assert.Equal("template", PackageArchive.Read(bytes).Manifest.Kind);
        Assert.Equal(HttpStatusCode.Created, (await _client.PostAsync("/api/library/templates/import?name=tpl-copy", Pkg.ZipBody(bytes))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/library/templates/tpl-copy/export?secrets=strip")).StatusCode);
        var configZip = await (await _client.GetAsync("/api/library/configs/default/export")).Content.ReadAsByteArrayAsync();
        var wrongKind = await _client.PostAsync("/api/library/templates/import?name=tpl-wrong", Pkg.ZipBody(configZip));
        Assert.Equal((HttpStatusCode)422, wrongKind.StatusCode);
        Assert.Equal("wrong-kind", (await wrongKind.ReadJsonAsync())!["code"]!.GetValue<string>());

        // A template that names a parameter it does not declare is not imported.
        var invalid = await _client.PostAsync("/api/library/templates/import?name=tpl-invalid",
            Pkg.ZipBody(TemplateZip("tpl-invalid", "template: tpl-invalid\nsteps:\n  - id: a\n    type: ScriptStep\n    script: \"return '${{ params.ghost }}';\"\n")));
        Assert.Equal((HttpStatusCode)422, invalid.StatusCode);
        Assert.Equal("invalid-template", (await invalid.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(_factory.Workspace, "library", "templates", "tpl-invalid.zip")));

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync("/api/library/templates/tpl-copy")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync("/api/library/templates/tpl-copy")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/library/templates/tpl-copy")).StatusCode);
    }

    // ── Case 29, 30: the origin, and what a change of the template does not do ─────────

    [Fact]
    public async Task The_origin_says_whether_the_template_changed_and_the_inserted_steps_do_not_change()
    {
        await ImportAsync("tpl-origin", RunYaml.Replace("tpl-run", "tpl-origin", StringComparison.Ordinal));
        var target = await NewPackageAsync("inst-origin");
        Assert.Empty((await (await _client.GetAsync($"/api/packages/{target}/template-origins")).ReadJsonAsync())!.AsArray());

        var (_, inserted) = await InstantiateAsync("tpl-origin", new { package = target });
        Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync($"/api/packages/{target}/workflow", new { document = Document("o", Steps(inserted)) })).StatusCode);
        var documentBefore = (await (await _client.GetAsync($"/api/packages/{target}/workflow")).ReadJsonAsync())!["yaml"]!.GetValue<string>();

        async Task<JsonNode> OriginAsync() => (await (await _client.GetAsync($"/api/packages/{target}/template-origins")).ReadJsonAsync())!.AsArray().Single()!;

        var origin = await OriginAsync();
        Assert.Equal("tpl-origin", origin["template"]!.GetValue<string>());
        Assert.Equal("unchanged", origin["status"]!.GetValue<string>());
        Assert.Equal(["first", "second"], origin["stepIds"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(origin["sha256"]!.GetValue<string>()));
        Assert.NotNull(origin["insertedAt"]);

        // It also works on the saved zip once the package is saved (and closed).
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{target}/save", null)).StatusCode);
        Assert.Equal("tpl-origin", PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "inst-origin")).Manifest.Templates![0]!["template"]!.GetValue<string>());

        // Rename: not a change. Edit: changed. Delete: missing. The package's steps are the same all along (case 29).
        Assert.Equal(HttpStatusCode.OK, (await _client.PostJsonAsync("/api/library/templates/tpl-origin/rename", new { name = "tpl-origin-renamed" })).StatusCode);
        Assert.Equal("unchanged", (await OriginAsync())["status"]!.GetValue<string>());

        var detail = (await (await _client.GetAsync("/api/library/templates/tpl-origin-renamed")).ReadJsonAsync())!;
        var edited = new JsonObject
        {
            ["description"] = "Changed after the insertion",
            ["parameters"] = detail["parameters"]!.DeepClone(),
            ["steps"] = detail["template"]!["steps"]!.DeepClone(),
            ["schemas"] = new JsonObject(),
            ["prompts"] = new JsonObject()
        };
        Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync("/api/library/templates/tpl-origin-renamed", edited.ToJsonString())).StatusCode);
        Assert.Equal("changed", (await OriginAsync())["status"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync("/api/library/templates/tpl-origin-renamed")).StatusCode);
        Assert.Equal("missing", (await OriginAsync())["status"]!.GetValue<string>());

        Assert.Equal(documentBefore, (await (await _client.GetAsync($"/api/packages/{target}/workflow")).ReadJsonAsync())!["yaml"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/packages/{new string('d', 32)}/template-origins")).StatusCode);
    }

    // ── Read-only package ─────────────────────────────────────────────────────

    [Fact]
    public async Task Instantiating_into_a_package_that_is_not_open_is_404()
    {
        await ImportAsync("tpl-notopen", RunYaml.Replace("tpl-run", "tpl-notopen", StringComparison.Ordinal));
        var closed = Pkg.WriteZip(_factory.Workspace, "inst-closed", Pkg.EmptyWorkflow);

        var (status, body) = await InstantiateAsync("tpl-notopen", new { package = closed });

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("package_not_open", body["code"]!.GetValue<string>());
    }
}
