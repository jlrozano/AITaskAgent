using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// Trust in packages that carry C# (architecture §15.5): running needs confirmation (403 before) and the dialog shows each step's
/// code and the shared file with their hashes; the hash follows the code; validating needs no trust; edits made in the designer keep a
/// trusted package trusted; the shared file and the package-aware hooks have their routes; a compile error is located.
/// </summary>
public sealed class CSharpTrustTests : IClassFixture<WebTestFactory>
{
    private const string Shared = """
        public static class Strings
        {
            public static string Shout(string text) => text.ToUpperInvariant() + "!";
        }

        public static class Checks
        {
            [Validator(Description = "Not empty")]
            public static Task<(bool IsValid, string? Error)> NotEmpty(ValidateArgs args)
                => Task.FromResult(((args.Result.Value?.ToString() ?? "").Length > 0, (string?)"empty"));
        }
        """;

    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public CSharpTrustTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static string Yaml(string code = "return call.Ok(Strings.Shout(call.InputAs<string>() ?? \"\"));")
        => "name: x\nsteps:\n  - id: outer\n    type: GroupStep\n    steps:\n      - id: go\n        type: CSharpStep\n        code: |\n"
           + string.Join('\n', code.Split('\n').Select(l => "          " + l)) + "\n";

    private async Task<string> ImportAsync(string name, string yaml, string? shared = Shared)
    {
        var contents = Pkg.Contents(name, yaml);
        if (shared != null)
        {
            contents.SetText("csharp/shared.cs", shared);
        }

        var response = await _client.PostAsync($"/api/packages/import?name={name}", Pkg.ZipBody(PackageArchive.Write(contents)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.ReadJsonAsync())!["id"]!.GetValue<string>();
    }

    private async Task<JsonNode> TrustOfAsync(string id) => (await (await _client.GetAsync($"/api/packages/{id}/trust")).ReadJsonAsync())!;

    private async Task<HttpResponseMessage> RunAsync(string id, string source = "saved")
        => await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "{{source}}", "input": "hi" }""");

    [Fact]
    public async Task An_imported_package_with_csharp_is_blocked_and_shows_the_code_with_its_hash()
    {
        var id = await ImportAsync("cs-imported", Yaml());
        var openText = await (await _client.PostAsync($"/api/packages/{id}/open", null)).Content.ReadAsStringAsync();
        var trust = JsonNode.Parse(openText)!["trust"]!;

        Assert.False(trust["trusted"]!.GetValue<bool>());
        Assert.True(trust["required"]!.GetValue<bool>());
        var step = Assert.Single(trust["csharp"]!["steps"]!.AsArray())!;
        Assert.Equal("go", step["stepId"]!.GetValue<string>());
        Assert.Contains("Strings.Shout", step["code"]!.GetValue<string>());
        Assert.Equal(1, step["lineCount"]!.GetValue<int>());
        Assert.Equal(64, step["sha256"]!.GetValue<string>().Length);
        var shared = trust["csharp"]!["shared"]!;
        Assert.Contains("class Checks", shared["code"]!.GetValue<string>());
        Assert.Equal(64, shared["sha256"]!.GetValue<string>().Length);
        Assert.Null(trust["exec"]);

        foreach (var source in new[] { "working", "saved" })
        {
            var run = await RunAsync(id, source);
            Assert.Equal(HttpStatusCode.Forbidden, run.StatusCode);
            var body = JsonNode.Parse(await run.Content.ReadAsStringAsync())!;
            Assert.Equal("untrusted_package", body["code"]!.GetValue<string>());
            Assert.Equal("go", body["trust"]!["csharp"]!["steps"]![0]!["stepId"]!.GetValue<string>());
        }

        // Compiling to validate executes nothing: no trust needed.
        var validate = await _client.PostJsonAsync($"/api/packages/{id}/validate",
            """{ "document": { "name": "t", "steps": [ { "id": "go", "type": "CSharpStep", "properties": { "code": "return call.Ok(1);" } } ] } }""");
        Assert.Equal(HttpStatusCode.OK, validate.StatusCode);
        Assert.True((await validate.ReadJsonAsync())!["ok"]!.GetValue<bool>());

        var forged = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "saved", "execTrusted": true, "input": "x" }""");
        Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);
    }

    [Fact]
    public async Task Confirming_the_code_unblocks_the_run_which_executes_it()
    {
        var id = await ImportAsync("cs-runs", Yaml());
        Assert.Equal(HttpStatusCode.Forbidden, (await RunAsync(id)).StatusCode);
        var shown = await TrustOfAsync(id);

        var stale = await _client.PostJsonAsync($"/api/packages/{id}/trust", """{ "hash": "0000" }""");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var confirmed = await _client.PostJsonAsync($"/api/packages/{id}/trust", $$"""{ "hash": "{{shown["hash"]!.GetValue<string>()}}" }""");
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);

        var run = await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "source": "saved", "input": "hi" }""");
        var finished = await Http.WaitRunAsync(_client, run);
        Assert.Equal("completed", finished["status"]!.GetValue<string>());
        Assert.Equal("HI!", finished["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_hash_follows_the_code_not_the_order_of_the_steps()
    {
        var baseline = (await TrustOfAsync(await ImportAsync("cs-hash-a", Yaml())))["hash"]!.GetValue<string>();

        Assert.Equal(baseline, (await TrustOfAsync(await ImportAsync("cs-hash-b", Yaml())))["hash"]!.GetValue<string>());
        var changedCode = (await TrustOfAsync(await ImportAsync("cs-hash-c", Yaml("return call.Ok(\"sneaky\");"))))["hash"]!.GetValue<string>();
        var changedShared = (await TrustOfAsync(await ImportAsync("cs-hash-d", Yaml(), Shared + "\n// one more comment\n")))["hash"]!.GetValue<string>();
        var noShared = (await TrustOfAsync(await ImportAsync("cs-hash-e", Yaml("return call.Ok(1);"), shared: null)))["hash"]!.GetValue<string>();
        Assert.Equal(4, new[] { baseline, changedCode, changedShared, noShared }.Distinct().Count());
    }

    [Fact]
    public async Task Code_changed_outside_the_designer_asks_for_trust_again()
    {
        var id = await ImportAsync("cs-tampered", Yaml());
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/trust", null)).StatusCode);
        Assert.True((await TrustOfAsync(id))["trusted"]!.GetValue<bool>());

        var zip = Pkg.ZipPath(_factory.Workspace, "cs-tampered");
        var contents = PackageArchive.Read(zip);
        contents.SetText("csharp/shared.cs", Shared.Replace("ToUpperInvariant", "ToLowerInvariant"));
        PackageArchive.WriteFile(zip, contents);

        Assert.False((await TrustOfAsync(id))["trusted"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Forbidden, (await RunAsync(id)).StatusCode);
    }

    [Fact]
    public async Task The_shared_file_has_its_route_and_a_trusted_package_stays_trusted_after_editing_it_here()
    {
        var mine = await Pkg.CreateOpenAsync(_client, "cs-mine");
        var empty = (await (await _client.GetAsync($"/api/packages/{mine}/csharp/shared")).ReadJsonAsync())!;
        Assert.Null(empty["text"]);
        Assert.False((await TrustOfAsync(mine))["required"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{mine}/csharp/shared", JsonNode.Parse(new JsonObject { ["text"] = Shared }.ToJsonString())!.ToJsonString())).StatusCode);
        var read = (await (await _client.GetAsync($"/api/packages/{mine}/csharp/shared")).ReadJsonAsync())!;
        Assert.Equal(Shared, read["text"]!.GetValue<string>());

        // It reached the zip (the manifest says so too) and the trust now has something to show, confirmed because the package was trusted.
        var saved = PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "cs-mine"));
        Assert.Equal(Shared, saved.TryGetText("csharp/shared.cs"));
        Assert.Equal("csharp/shared.cs", saved.Manifest.CSharp!.Shared);
        var trust = await TrustOfAsync(mine);
        Assert.True(trust["required"]!.GetValue<bool>());
        Assert.True(trust["trusted"]!.GetValue<bool>());
        Assert.NotNull(trust["csharp"]!["shared"]);

        // An empty text deletes the file and the manifest field.
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{mine}/csharp/shared", """{ "text": "" }""")).StatusCode);
        Assert.Null((await (await _client.GetAsync($"/api/packages/{mine}/csharp/shared")).ReadJsonAsync())!["text"]);
        Assert.Null(PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "cs-mine")).Manifest.CSharp);
        Assert.False((await TrustOfAsync(mine))["required"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PutJsonAsync($"/api/packages/{mine}/csharp/shared", "{}")).StatusCode);
    }

    [Fact]
    public async Task Editing_the_shared_file_of_an_imported_package_does_not_confirm_it()
    {
        var id = await ImportAsync("cs-foreign", Yaml());
        await _client.PostAsync($"/api/packages/{id}/open", null);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/csharp/shared",
            new JsonObject { ["text"] = Shared + "\n// edited\n" }.ToJsonString())).StatusCode);

        Assert.False((await TrustOfAsync(id))["trusted"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Forbidden, (await RunAsync(id, "working")).StatusCode);
    }

    [Fact]
    public async Task The_hooks_of_a_package_include_the_ones_of_its_unit_and_a_broken_file_says_why()
    {
        var id = await ImportAsync("cs-hooks", Yaml());
        await _client.PostAsync($"/api/packages/{id}/open", null);

        var node = (await (await _client.GetAsync($"/api/packages/{id}/hooks")).ReadJsonAsync())!;
        var hook = Assert.Single(node["hooks"]!.AsArray(), h => h!["name"]!.GetValue<string>() == "Checks.NotEmpty")!;
        Assert.Equal("stepValidator", hook["kind"]!.GetValue<string>());
        Assert.Equal("unit:cs-hooks", hook["source"]!.GetValue<string>());
        Assert.Empty(node["diagnostics"]!.AsArray());

        // The global listing does not know the package's unit.
        var global = (await (await _client.GetAsync("/api/hooks")).ReadJsonAsync())!;
        Assert.DoesNotContain(global["hooks"]!.AsArray(), h => h!["name"]!.GetValue<string>() == "Checks.NotEmpty");

        await _client.PutJsonAsync($"/api/packages/{id}/csharp/shared", new JsonObject { ["text"] = "public static class B { int x = ; }" }.ToJsonString());
        var broken = (await (await _client.GetAsync($"/api/packages/{id}/hooks")).ReadJsonAsync())!;
        Assert.DoesNotContain(broken["hooks"]!.AsArray(), h => h!["source"]!.GetValue<string>().StartsWith("unit:", StringComparison.Ordinal));
        Assert.Equal("csharp/shared.cs", broken["diagnostics"]![0]!["file"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_compile_error_comes_back_from_validate_with_the_step_the_line_and_the_line_inside_the_code()
    {
        var id = await Pkg.CreateOpenAsync(_client, "cs-validate");

        var response = await _client.PostJsonAsync($"/api/packages/{id}/validate",
            """{ "document": { "name": "t", "steps": [ { "id": "bad", "type": "CSharpStep", "properties": { "code": "var a = 1;\nreturn missing;" } } ] } }""");

        var result = (await response.ReadJsonAsync())!;
        Assert.False(result["ok"]!.GetValue<bool>());
        var error = Assert.Single(result["errors"]!.AsArray())!;
        Assert.Equal("bad", error["stepId"]!.GetValue<string>());
        Assert.Equal(2, error["codeLine"]!.GetValue<int>());
        Assert.NotNull(error["line"]);
        Assert.Contains("CS0103", error["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_package_without_csharp_is_unaffected()
    {
        var id = await ImportAsync("cs-none", "name: x\nsteps:\n  - id: s\n    type: ScriptStep\n    script: return 1;\n", shared: null);
        var trust = await TrustOfAsync(id);
        Assert.True(trust["trusted"]!.GetValue<bool>());
        Assert.False(trust["required"]!.GetValue<bool>());
        Assert.Null(trust["csharp"]);
    }
}
