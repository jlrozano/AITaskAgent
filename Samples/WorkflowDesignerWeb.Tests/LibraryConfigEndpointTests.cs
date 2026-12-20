using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// The library's configurations over HTTP (RF-10..14, specification §6.2, §9.2): list and read (masked), save from a package with or
/// without keys, edit, apply (replace and merge), rename, delete, import and export, and the packages created from one.
/// </summary>
public sealed class LibraryConfigEndpointTests : IClassFixture<WebTestFactory>
{
    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public LibraryConfigEndpointTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private string LibraryZip(string kind, string name) => Path.Combine(_factory.Workspace, "library", kind, name + ".zip");

    private static string Config(string baseUrl = "http://localhost:1", string provider = "alpha", string? secret = null, string? extraProvider = null, bool mcp = false)
    {
        var config = new JsonObject
        {
            ["Providers"] = new JsonObject
            {
                [provider] = new JsonObject { ["ServiceType"] = "openai", ["BaseUrl"] = baseUrl, ["ApiKey"] = secret ?? "${LIB_TEST_KEY}" }
            },
            ["Profiles"] = new JsonObject { [provider + "-role"] = new JsonObject { ["Provider"] = provider, ["Model"] = "m" } },
            ["DefaultProfile"] = provider + "-role"
        };
        if (extraProvider != null)
        {
            config["Providers"]![extraProvider] = new JsonObject { ["ServiceType"] = "openai", ["BaseUrl"] = "http://localhost:9", ["ApiKey"] = "${LIB_TEST_KEY}" };
        }

        if (mcp)
        {
            config["Mcp"] = new JsonArray
            {
                new JsonObject { ["Name"] = "tools", ["TransportType"] = "Stdio", ["Command"] = "definitely-not-installed-mcp", ["Arguments"] = new JsonArray("--stdio") }
            };
        }

        return config.ToJsonString();
    }

    private async Task<string> OpenPackageAsync(string name, string? config = null)
    {
        var id = await Pkg.CreateOpenAsync(_client, name);
        if (config != null)
        {
            Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config", config));
        }

        return id;
    }

    private async Task<HttpResponseMessage> SaveConfigAsync(string name, string packageId, string secrets = "keep", bool overwrite = false)
        => await _client.PostJsonAsync("/api/library/configs", new { name, fromPackage = packageId, secrets, overwrite });

    private async Task<JsonNode> PackageConfigAsync(string id)
        => (await (await _client.GetAsync($"/api/packages/{id}/config")).ReadJsonAsync())!;

    // ── List and read ────────────────────────────────────────────────────────

    [Fact]
    public async Task The_seeded_default_is_listed_and_read_and_unknown_things_are_clear_errors()
    {
        var list = (await (await _client.GetAsync("/api/library/configs")).ReadJsonAsync())!.AsArray();
        var seeded = list.Single(c => c!["name"]!.GetValue<string>() == "default")!;
        Assert.Equal("config", seeded["kind"]!.GetValue<string>());
        Assert.Equal("default.zip", seeded["file"]!.GetValue<string>());
        Assert.False(seeded["hasSecrets"]!.GetValue<bool>());
        Assert.Empty(seeded["problems"]!.AsArray());

        var read = (await (await _client.GetAsync("/api/library/configs/default")).ReadJsonAsync())!;
        Assert.NotNull(read["Providers"]);

        var missing = await _client.GetAsync("/api/library/configs/ghost");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("library_item_not_found", (await missing.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/library/configs/bad%20name")).StatusCode);

        var kind = await _client.GetAsync("/api/library/widgets");
        Assert.Equal(HttpStatusCode.NotFound, kind.StatusCode);
        Assert.Equal("library_kind_unknown", (await kind.ReadJsonAsync())!["code"]!.GetValue<string>());
    }

    // ── RF-10, RF-14: save from a package, edit, rename, export, import, delete ─────────────

    [Fact]
    public async Task A_configuration_is_saved_from_a_package_edited_renamed_exported_imported_and_deleted()
    {
        var id = await OpenPackageAsync("cfg-source", Config());

        var saved = await SaveConfigAsync("cfg-a", id);
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        var summary = (await saved.ReadJsonAsync())!;
        Assert.Equal("cfg-a", summary["name"]!.GetValue<string>());
        Assert.Equal("config", summary["kind"]!.GetValue<string>());
        Assert.True(File.Exists(LibraryZip("configs", "cfg-a")));

        var again = await SaveConfigAsync("cfg-a", id);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("library_name_conflict", (await again.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Created, (await SaveConfigAsync("cfg-a", id, overwrite: true)).StatusCode);

        // Errors of the request.
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/configs", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/configs", new { fromPackage = id })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SaveConfigAsync("cfg-x", id, secrets: "maybe")).StatusCode);
        var closed = await _client.PostJsonAsync("/api/library/configs", new { name = "cfg-y", fromPackage = new string('a', 32) });
        Assert.Equal(HttpStatusCode.NotFound, closed.StatusCode);

        // Edit with the same editor: valid is 204, invalid is 422 with messages and writes nothing.
        var body = (await (await _client.GetAsync("/api/library/configs/cfg-a")).ReadJsonAsync())!.AsObject();
        Assert.Equal("http://localhost:1", body["Providers"]!["alpha"]!["BaseUrl"]!.GetValue<string>());
        body["Providers"]!["alpha"]!["BaseUrl"] = "http://localhost:77";
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync("/api/library/configs/cfg-a", body.ToJsonString())).StatusCode);
        Assert.Equal("http://localhost:77", (await (await _client.GetAsync("/api/library/configs/cfg-a")).ReadJsonAsync())!["Providers"]!["alpha"]!["BaseUrl"]!.GetValue<string>());
        var invalid = await _client.PutJsonAsync("/api/library/configs/cfg-a",
            """{ "Providers": {}, "Profiles": { "r": { "Provider": "ghost", "Model": "m" } }, "DefaultProfile": "r" }""");
        Assert.Equal((HttpStatusCode)422, invalid.StatusCode);
        Assert.Contains("ghost", (await invalid.ReadJsonAsync())!["errors"]![0]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PutJsonAsync("/api/library/configs/ghost", Config())).StatusCode);

        // Rename (no package is touched), and onto a name in use.
        Assert.Equal(HttpStatusCode.OK, (await _client.PostJsonAsync("/api/library/configs/cfg-a/rename", new { name = "cfg-b" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/library/configs/cfg-a")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostJsonAsync("/api/library/configs/cfg-b/rename", new { name = "default" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/configs/cfg-b/rename", "{}")).StatusCode);

        // Export, import under another name, and hostile imports.
        var export = await _client.GetAsync("/api/library/configs/cfg-b/export");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Equal("cfg-b.zip", export.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        var bytes = await export.Content.ReadAsByteArrayAsync();
        Assert.Equal("config", PackageArchive.Read(bytes).Manifest.Kind);
        var imported = await _client.PostAsync("/api/library/configs/import?name=cfg-c", Pkg.ZipBody(bytes));
        Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
        Assert.Equal("cfg-c", (await imported.ReadJsonAsync())!["name"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync("/api/library/configs/import?name=cfg-c", Pkg.ZipBody(bytes))).StatusCode);

        var workflowZip = await (await _client.GetAsync($"/api/packages/{id}/export")).Content.ReadAsByteArrayAsync();
        var wrongKind = await _client.PostAsync("/api/library/configs/import?name=cfg-d", Pkg.ZipBody(workflowZip));
        Assert.Equal((HttpStatusCode)422, wrongKind.StatusCode);
        Assert.Equal("wrong-kind", (await wrongKind.ReadJsonAsync())!["code"]!.GetValue<string>());
        var junk = await _client.PostAsync("/api/library/configs/import?name=cfg-e", Pkg.ZipBody("this is not a zip"u8.ToArray()));
        Assert.Equal((HttpStatusCode)422, junk.StatusCode);
        Assert.Equal("not-a-zip", (await junk.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.False(File.Exists(LibraryZip("configs", "cfg-d")));
        Assert.False(File.Exists(LibraryZip("configs", "cfg-e")));
        var notZip = await _client.PostAsync("/api/library/configs/import", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, notZip.StatusCode);

        // Delete touches no package.
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync("/api/library/configs/cfg-b")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync("/api/library/configs/cfg-b")).StatusCode);
        Assert.Equal("http://localhost:1", (await PackageConfigAsync(id))["Providers"]!["alpha"]!["BaseUrl"]!.GetValue<string>());
    }

    // ── RF-10 and §5.6: with and without keys ─────────────────────────────────

    [Fact]
    public async Task A_configuration_saved_without_keys_holds_variables_and_an_export_without_keys_lists_them()
    {
        const string secret = "sk-library-0123456789-SECRET";
        var id = await OpenPackageAsync("cfg-keys", Config(secret: secret));

        Assert.Equal(HttpStatusCode.Created, (await SaveConfigAsync("with-keys", id, "keep")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SaveConfigAsync("no-keys", id, "strip")).StatusCode);

        var kept = PackageArchive.Read(LibraryZip("configs", "with-keys")).TryGetText("config.json")!;
        Assert.Contains("enc:", kept);
        Assert.DoesNotContain(secret, kept);
        var stripped = PackageArchive.Read(LibraryZip("configs", "no-keys")).TryGetText("config.json")!;
        Assert.DoesNotContain("enc:", stripped);
        Assert.Contains("${WD_ALPHA_APIKEY}", stripped);

        var list = (await (await _client.GetAsync("/api/library/configs")).ReadJsonAsync())!.AsArray();
        Assert.True(list.Single(c => c!["name"]!.GetValue<string>() == "with-keys")!["hasSecrets"]!.GetValue<bool>());
        Assert.False(list.Single(c => c!["name"]!.GetValue<string>() == "no-keys")!["hasSecrets"]!.GetValue<bool>());

        // Reading it never shows the key nor its encryption.
        var read = await (await _client.GetAsync("/api/library/configs/with-keys")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, read);
        Assert.DoesNotContain("enc:", read);

        // Exporting a stored configuration without keys.
        var export = await _client.GetAsync("/api/library/configs/with-keys/export?secrets=strip");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Equal("WD_ALPHA_APIKEY", Assert.Single(export.Headers.GetValues("X-Required-Variables")));
        var exported = PackageArchive.Read(await export.Content.ReadAsByteArrayAsync()).TryGetText("config.json")!;
        Assert.DoesNotContain("enc:", exported);
        Assert.Equal(new[] { "WD_ALPHA_APIKEY" }, (await (await _client.GetAsync("/api/library/configs/with-keys/export?secrets=strip&format=json")).ReadJsonAsync())!["requiredVariables"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/library/configs/with-keys/export?secrets=maybe")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/library/configs/ghost/export")).StatusCode);

        // Library configurations travel under the same names for the keys; the default (a ${VAR}) has none to strip.
        var defaultExport = await _client.GetAsync("/api/library/configs/default/export?secrets=strip");
        Assert.Equal(string.Empty, Assert.Single(defaultExport.Headers.GetValues("X-Required-Variables")));
    }

    // ── RF-11, RF-12: apply ───────────────────────────────────────────────────

    [Fact]
    public async Task Apply_replace_makes_the_package_configuration_the_librarys_and_leaves_it_unsaved()
    {
        var source = await OpenPackageAsync("apply-src", Config(provider: "gamma"));
        Assert.Equal(HttpStatusCode.Created, (await SaveConfigAsync("lib-replace", source)).StatusCode);
        var target = await OpenPackageAsync("apply-replace-target", Config(provider: "mine"));
        var before = File.ReadAllBytes(Pkg.ZipPath(_factory.Workspace, "apply-replace-target"));

        var response = await _client.PostJsonAsync("/api/library/configs/lib-replace/apply", new { package = target });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.ReadJsonAsync())!;
        Assert.Equal("replace", result["mode"]!.GetValue<string>());
        Assert.Empty(result["conflicts"]!.AsArray());
        Assert.Empty(result["reenter"]!.AsArray());
        Assert.NotNull(result["warnings"]);
        var providers = (await PackageConfigAsync(target))["Providers"]!.AsObject();
        Assert.Contains("gamma", providers.Select(p => p.Key));
        Assert.DoesNotContain("mine", providers.Select(p => p.Key));

        // Unsaved until «Guardar».
        var detail = (await (await _client.GetAsync($"/api/packages/{target}")).ReadJsonAsync())!;
        Assert.True(detail["session"]!["dirty"]!.GetValue<bool>());
        Assert.Equal(before, File.ReadAllBytes(Pkg.ZipPath(_factory.Workspace, "apply-replace-target")));
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{target}/save", null)).StatusCode);
        Assert.Contains("gamma", PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "apply-replace-target")).TryGetText("config.json")!);
    }

    [Fact]
    public async Task Apply_merge_keeps_what_the_package_has_and_lists_the_conflicts()
    {
        var source = await OpenPackageAsync("merge-src", Config(baseUrl: "http://library:1", provider: "alpha", extraProvider: "beta"));
        Assert.Equal(HttpStatusCode.Created, (await SaveConfigAsync("lib-merge", source)).StatusCode);
        var target = await OpenPackageAsync("merge-target", Config(baseUrl: "http://package:2", provider: "alpha", extraProvider: "own"));

        var response = await _client.PostJsonAsync("/api/library/configs/lib-merge/apply", new { package = target, mode = "merge" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.ReadJsonAsync())!;
        Assert.Equal("merge", result["mode"]!.GetValue<string>());
        Assert.Contains(result["conflicts"]!.AsArray(), c => c!["kind"]!.GetValue<string>() == "provider" && c["name"]!.GetValue<string>() == "alpha");
        var providers = (await PackageConfigAsync(target))["Providers"]!.AsObject();
        Assert.Equal(new[] { "alpha", "beta", "own" }, providers.Select(p => p.Key).Order());
        Assert.Equal("http://package:2", providers["alpha"]!["BaseUrl"]!.GetValue<string>());
    }

    [Fact]
    public async Task Import_from_another_package_merges_its_saved_configuration_without_the_library()
    {
        var source = await OpenPackageAsync("from-src", Config(baseUrl: "http://source:1", provider: "alpha", extraProvider: "beta"));
        var target = await OpenPackageAsync("from-target", Config(baseUrl: "http://package:2", provider: "alpha", extraProvider: "own"));

        var response = await _client.PostJsonAsync("/api/library/configs/from-package", new { package = target, fromPackage = source });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.ReadJsonAsync())!;
        Assert.Equal("merge", result["mode"]!.GetValue<string>());
        Assert.Contains(result["conflicts"]!.AsArray(), c => c!["kind"]!.GetValue<string>() == "provider" && c["name"]!.GetValue<string>() == "alpha");
        var providers = (await PackageConfigAsync(target))["Providers"]!.AsObject();
        Assert.Equal(new[] { "alpha", "beta", "own" }, providers.Select(p => p.Key).Order());
        Assert.Equal("http://package:2", providers["alpha"]!["BaseUrl"]!.GetValue<string>());

        // Unsaved until «Guardar», like apply.
        var detail = (await (await _client.GetAsync($"/api/packages/{target}")).ReadJsonAsync())!;
        Assert.True(detail["session"]!["dirty"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/configs/from-package", new { package = target })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/configs/from-package", new { package = target, fromPackage = source, mode = "overwrite" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync("/api/library/configs/from-package", new { package = target, fromPackage = "no-such-id" })).StatusCode);
        Assert.False((await _client.PostJsonAsync("/api/library/configs/from-package", new { package = target, fromPackage = target })).IsSuccessStatusCode);
    }

    [Fact]
    public async Task The_import_form_lists_the_sections_of_the_source_and_imports_only_the_chosen_ones()
    {
        var source = await OpenPackageAsync("sect-src", Config(baseUrl: "http://source:1", provider: "src", extraProvider: "src2", mcp: true));
        Assert.Equal(HttpStatusCode.Created, (await SaveConfigAsync("lib-sect", source)).StatusCode);
        var target = await OpenPackageAsync("sect-target", Config(baseUrl: "http://package:2", provider: "tgt"));

        var preview = (await (await _client.GetAsync($"/api/library/configs/from-package/{source}/sections")).ReadJsonAsync())!.AsArray();
        Assert.Equal(new[] { "providers", "profiles", "mcp" }, preview.Select(s => s!["id"]!.GetValue<string>()));
        Assert.Equal(2, preview[0]!["count"]!.GetValue<int>());
        Assert.Equal(new[] { "src", "src2" }, preview[0]!["names"]!.AsArray().Select(n => n!.GetValue<string>()));
        var libraryPreview = (await (await _client.GetAsync("/api/library/configs/lib-sect/sections")).ReadJsonAsync())!.AsArray();
        Assert.Equal(preview.Count, libraryPreview.Count);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/library/configs/from-package/no-such-id/sections")).StatusCode);

        var response = await _client.PostJsonAsync("/api/library/configs/from-package", new { package = target, fromPackage = source, sections = new[] { "providers" } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.ReadJsonAsync())!;
        Assert.Equal(new[] { "providers" }, result["sections"]!.AsArray().Select(s => s!.GetValue<string>()));
        var config = await PackageConfigAsync(target);
        Assert.Equal(new[] { "src", "src2", "tgt" }, config["Providers"]!.AsObject().Select(p => p.Key).Order());
        Assert.Equal(new[] { "tgt-role" }, config["Profiles"]!.AsObject().Select(p => p.Key));
        Assert.Null(config["Mcp"]);

        // Roles alone: the warning names the providers the target lacks, and nothing blocks.
        var roles = await _client.PostJsonAsync("/api/library/configs/lib-sect/apply", new { package = target, mode = "merge", sections = new[] { "profiles" } });
        Assert.Equal(HttpStatusCode.OK, roles.StatusCode);
        Assert.Equal(new[] { "src-role", "tgt-role" }, (await PackageConfigAsync(target))["Profiles"]!.AsObject().Select(p => p.Key).Order());
    }

    [Fact]
    public async Task Unknown_or_empty_sections_are_a_bad_request_and_change_nothing()
    {
        var source = await OpenPackageAsync("sect-bad-src", Config(provider: "src"));
        var target = await OpenPackageAsync("sect-bad-target", Config(provider: "tgt"));
        var before = (await PackageConfigAsync(target)).ToJsonString();

        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/configs/from-package", new { package = target, fromPackage = source, sections = new[] { "secrets" } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/configs/from-package", new { package = target, fromPackage = source, sections = Array.Empty<string>() })).StatusCode);

        Assert.Equal(before, (await PackageConfigAsync(target)).ToJsonString());
    }

    [Fact]
    public async Task Applying_a_configuration_with_mcp_servers_leaves_the_package_untrusted_until_confirmed()
    {
        var source = await OpenPackageAsync("trust-src", Config(provider: "delta", mcp: true));
        Assert.Equal(HttpStatusCode.Created, (await SaveConfigAsync("lib-mcp", source)).StatusCode);
        var target = await OpenPackageAsync("trust-target");
        Assert.True((await (await _client.GetAsync($"/api/packages/{target}/trust")).ReadJsonAsync())!["trusted"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.OK, (await _client.PostJsonAsync("/api/library/configs/lib-mcp/apply", new { package = target })).StatusCode);

        var trust = (await (await _client.GetAsync($"/api/packages/{target}/trust")).ReadJsonAsync())!;
        Assert.True(trust["required"]!.GetValue<bool>());
        Assert.False(trust["trusted"]!.GetValue<bool>());
        var run = await _client.PostJsonAsync("/api/runs", Samples.InlineRun(target, "t", "return 1;"));
        Assert.Equal(HttpStatusCode.Forbidden, run.StatusCode);
    }

    [Fact]
    public async Task Apply_errors_are_clear()
    {
        var target = await OpenPackageAsync("apply-errors");

        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync("/api/library/configs/ghost/apply", new { package = target })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/configs/default/apply", "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/library/configs/default/apply", new { package = target, mode = "overwrite" })).StatusCode);
        var closed = Pkg.WriteZip(_factory.Workspace, "apply-closed", Pkg.EmptyWorkflow);
        var notOpen = await _client.PostJsonAsync("/api/library/configs/default/apply", new { package = closed });
        Assert.Equal(HttpStatusCode.NotFound, notOpen.StatusCode);
        Assert.Equal("package_not_open", (await notOpen.ReadJsonAsync())!["code"]!.GetValue<string>());
    }

    // ── RF-13 ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_package_created_from_a_configuration_starts_with_a_copy_of_it()
    {
        var source = await OpenPackageAsync("fromcfg-src", Config(provider: "epsilon"));
        Assert.Equal(HttpStatusCode.Created, (await SaveConfigAsync("lib-from", source)).StatusCode);

        var created = await _client.PostJsonAsync("/api/packages", """{ "name": "fromcfg-new", "fromConfig": "lib-from", "description": "d" }""");

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.ReadJsonAsync())!["id"]!.GetValue<string>();
        Assert.Contains("epsilon", PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "fromcfg-new")).TryGetText("config.json")!);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/open", null)).StatusCode);
        Assert.Contains("epsilon", (await PackageConfigAsync(id))["Providers"]!.AsObject().Select(p => p.Key));
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostJsonAsync("/api/packages", """{ "name": "fromcfg-new", "fromConfig": "lib-from" }""")).StatusCode);
    }
}
