using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Testing;

namespace WorkflowDesignerWeb.Tests;

/// <summary>The plugins of these tests load assemblies into the process: they run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PluginEndpointCollection
{
    public const string Name = "plugin endpoints";
}

internal static class PluginHttp
{
    public static async Task<JsonNode> JsonOf(HttpResponseMessage response, HttpStatusCode expected)
    {
        string text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }

    public static async Task<JsonObject?> CatalogStepAsync(HttpClient client, string tag)
        => (await JsonOf(await client.GetAsync("/api/catalog"), HttpStatusCode.OK))["steps"]!.AsArray()
            .OfType<JsonObject>().FirstOrDefault(s => s["tag"]!.GetValue<string>() == tag);
}

/// <summary>
/// Folder plugins over the API (architecture §25.9, §25.10): <c>GET /api/plugins</c> (what waits for trust, what failed, the roots), the
/// two-step approval of a folder, rescan, the legacy <c>extensions</c> root, the catalog and the trust of a package that uses a plugin's step, the
/// requirements recorded when a workflow is saved, and a restarted backend. The plugin is the real <c>Samples/ExamplePlugin</c>.
/// </summary>
[Collection(PluginEndpointCollection.Name)]
public sealed class PluginFolderEndpointTests : IDisposable
{
    private const string UpperYaml = "name: ext\nsteps:\n  - id: up\n    type: ExampleUppercase\n    text: hello\n";

    private readonly string _root = PluginTestFixture.NewRoot();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Temp folder.
        }
    }

    private string Roots => Path.Combine(_root, "all");

    private WebTestFactory Factory(bool broken = false, bool keep = false)
    {
        PluginTestFixture.InstallExample(Roots);
        if (broken)
        {
            PluginTestFixture.InstallExample(Roots, "Broken", "{ nope");
        }

        return new WebTestFactory { KeepFiles = keep, Extra = new() { ["WorkflowDesigner:PluginDirectories:0"] = Roots } };
    }

    private static async Task<JsonNode> PendingOfAsync(HttpClient client, string id)
        => (await PluginHttp.JsonOf(await client.GetAsync("/api/plugins"), HttpStatusCode.OK))["pending"]!.AsArray()
            .Single(p => p!["id"]!.GetValue<string>() == id)!;

    private static async Task<JsonNode> ApproveFolderAsync(HttpClient client, string id)
    {
        JsonNode pending = await PendingOfAsync(client, id);
        return await PluginHttp.JsonOf(await client.PostJsonAsync("/api/plugins", new
        {
            folder = pending["folder"]!.GetValue<string>(),
            approvedSha512 = pending["sha512"]!.GetValue<string>(),
            approvedClosure = pending["closure"]!.GetValue<string>()
        }), HttpStatusCode.OK);
    }

    private static async Task<string> ImportAsync(HttpClient client, string name, string yaml, IReadOnlyList<PluginRequirement>? requires = null)
    {
        PackageContents contents = Pkg.Contents(name, yaml);
        if (requires != null)
        {
            PackageManifest manifest = contents.Manifest.Clone();
            manifest.Requires = new ManifestRequires { Plugins = [.. requires] };
            contents.SetManifest(manifest);
        }

        HttpResponseMessage response = await client.PostAsync($"/api/packages/import?name={name}", Pkg.ZipBody(PackageArchive.Write(contents)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.ReadJsonAsync())!["id"]!.GetValue<string>();
    }

    // ── Listing ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_list_shows_a_folder_waiting_for_trust_a_broken_one_and_the_roots_and_loads_nothing()
    {
        using WebTestFactory factory = Factory(broken: true);
        HttpClient client = factory.CreateClient();

        JsonNode body = await PluginHttp.JsonOf(await client.GetAsync("/api/plugins"), HttpStatusCode.OK);

        JsonNode example = body["plugins"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "Example")!;
        Assert.Equal("pending-trust", example["state"]!.GetValue<string>());
        Assert.Equal("folder", example["origin"]!.GetValue<string>());
        Assert.Equal("explicit", example["scope"]!.GetValue<string>());
        Assert.Equal("not-approved", example["error"]!["code"]!.GetValue<string>());
        Assert.Equal("ExampleUppercase", example["steps"]![0]!["tag"]!.GetValue<string>());
        // The entry point comes from metadata, before approval: nothing of the plugin has run, so nothing is declared yet.
        Assert.Equal("ExamplePlugin.ExampleExtension", example["extension"]!["type"]!.GetValue<string>());
        Assert.Empty(example["extension"]!["declared"]!.AsArray());
        JsonNode broken = body["plugins"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "Broken")!;
        Assert.Equal("error", broken["state"]!.GetValue<string>());
        JsonNode pending = Assert.Single(body["pending"]!.AsArray())!;
        Assert.Equal("Example", pending["id"]!.GetValue<string>());
        Assert.Equal("folder", pending["origin"]!.GetValue<string>());
        Assert.StartsWith("sha512-", pending["sha512"]!.GetValue<string>());
        Assert.StartsWith("sha256-", pending["closure"]!.GetValue<string>());
        Assert.Contains("ExamplePlugin.dll", pending["assemblies"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Equal("ExamplePlugin.ExampleExtension", pending["contributions"]!["extension"]!["type"]!.GetValue<string>());
        Assert.Equal(["ExamplePlugin.ExampleExtension"], pending["contributions"]!["extensions"]!.AsArray().Select(a => a!.GetValue<string>()));
        string explicitPath = Path.GetFullPath(Roots);
        JsonNode root = body["roots"]!.AsArray().First(r => r!["path"]!.GetValue<string>() == explicitPath)!;
        Assert.Equal("explicit", root["origin"]!.GetValue<string>());
        Assert.True(root["exists"]!.GetValue<bool>());
        Assert.EndsWith("nuget-repo", body["repositoryDirectory"]!.GetValue<string>());
        Assert.Equal(body["repositoryDirectory"]!.GetValue<string>(), body["sources"]![0]!.GetValue<string>());

        // Nothing of it is loaded: not in the catalog, not in its plugins.
        Assert.Null(await PluginHttp.CatalogStepAsync(client, "ExampleUppercase"));
        JsonNode catalog = await PluginHttp.JsonOf(await client.GetAsync("/api/catalog"), HttpStatusCode.OK);
        Assert.Empty(catalog["plugins"]!.AsArray());
    }

    [Fact]
    public async Task The_old_extension_and_step_package_routes_are_gone()
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/extensions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/step-packages")).StatusCode);
        // No route for a POST either: 404, or 405 where the SPA fallback answers GET only.
        Assert.Contains((await client.PostJsonAsync("/api/step-packages", new { id = "A.B", version = "1.0.0" })).StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.Contains((await client.DeleteAsync("/api/step-packages/A.B")).StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
    }

    // ── Approval of a folder ─────────────────────────────────────────────────

    [Fact]
    public async Task A_folder_is_approved_in_two_steps_and_then_it_is_live_in_the_catalog()
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();
        string folder = Path.GetFullPath(Path.Combine(Roots, "Example"));

        JsonNode first = await PluginHttp.JsonOf(await client.PostJsonAsync("/api/plugins", new { folder }), HttpStatusCode.Accepted);
        Assert.False(first["installed"]!.GetValue<bool>());
        JsonNode pending = first["pending"]!;
        Assert.Equal(("Example", "folder", "install"), (pending["id"]!.GetValue<string>(), pending["origin"]!.GetValue<string>(), pending["kind"]!.GetValue<string>()));
        Assert.Null(await PluginHttp.CatalogStepAsync(client, "ExampleUppercase"));

        JsonNode stale = await PluginHttp.JsonOf(await client.PostJsonAsync("/api/plugins", new
        {
            folder,
            approvedSha512 = "sha512-" + Convert.ToBase64String(new byte[64])
        }), HttpStatusCode.Conflict);
        Assert.Equal("trust_stale", stale["code"]!.GetValue<string>());
        Assert.Equal(pending["sha512"]!.GetValue<string>(), stale["pending"]!["sha512"]!.GetValue<string>());
        Assert.Null(await PluginHttp.CatalogStepAsync(client, "ExampleUppercase"));

        JsonNode done = await PluginHttp.JsonOf(await client.PostJsonAsync("/api/plugins", new
        {
            folder,
            approvedSha512 = pending["sha512"]!.GetValue<string>(),
            approvedClosure = pending["closure"]!.GetValue<string>()
        }), HttpStatusCode.OK);
        Assert.True(done["installed"]!.GetValue<bool>());
        Assert.False(done["restartRequired"]!.GetValue<bool>());
        Assert.Equal("ExampleUppercase", done["report"]!["registered"]![0]!["tag"]!.GetValue<string>());

        JsonObject step = (await PluginHttp.CatalogStepAsync(client, "ExampleUppercase"))!;
        Assert.Equal(("Example", "1.0.0", "folder"), (step["plugin"]!["id"]!.GetValue<string>(), step["plugin"]!["version"]!.GetValue<string>(), step["plugin"]!["origin"]!.GetValue<string>()));
        Assert.Null(step["extension"]);
        Assert.Null(step["tagged"]);
        Assert.Null((await PluginHttp.CatalogStepAsync(client, "GroupStep"))!["plugin"]);
        JsonNode catalog = await PluginHttp.JsonOf(await client.GetAsync("/api/catalog"), HttpStatusCode.OK);
        JsonNode dto = catalog["plugins"]!.AsArray().Single(e => e!["id"]!.GetValue<string>() == "Example")!;
        Assert.Equal("loaded", dto["state"]!.GetValue<string>());
        // After approval the loader ran Info() and Register: the declaration and the real registration, compared.
        JsonNode extension = dto["extension"]!;
        Assert.Equal("ExamplePlugin.ExampleExtension", extension["type"]!.GetValue<string>());
        Assert.Equal(["configuration", "step"], extension["declared"]!.AsArray().Select(e => e!["kind"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.Equal("ExampleUppercase", extension["registered"]!.AsArray().Single(e => e!["kind"]!.GetValue<string>() == "step")!["name"]!.GetValue<string>());
        Assert.Empty(extension["missing"]!.AsArray());
        Assert.Empty(extension["extra"]!.AsArray());
        Assert.Empty(dto["warnings"]!.AsArray());
        Assert.Null(catalog["extensions"]);

        JsonNode list = await PluginHttp.JsonOf(await client.GetAsync("/api/plugins"), HttpStatusCode.OK);
        Assert.Empty(list["pending"]!.AsArray());
        Assert.Equal("loaded", list["plugins"]!.AsArray().Single()!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task What_the_list_showed_can_be_approved_directly()
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();

        JsonNode done = await ApproveFolderAsync(client, "Example");

        Assert.True(done["installed"]!.GetValue<bool>());
        Assert.NotNull(await PluginHttp.CatalogStepAsync(client, "ExampleUppercase"));
    }

    [Theory]
    [InlineData("""{ }""")]
    [InlineData("""{ "id": "Acme.Steps" }""")]
    [InlineData("""{ "id": "bad id", "version": "1.0.0" }""")]
    [InlineData("""{ "id": "../evil", "version": "1.0.0" }""")]
    [InlineData("""{ "id": "Acme.Steps", "version": "1.*" }""")]
    [InlineData("""{ "id": "Acme.Steps", "version": "1.0.0", "approvedSha512": "not-a-hash" }""")]
    [InlineData("""{ "id": "Acme.Steps", "version": "1.0.0", "approvedClosure": "sha256-00" }""")]
    [InlineData("""{ "folder": "x", "version": "1.0.0" }""")]
    public async Task Invalid_requests_are_400_invalid_plugin(string body)
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();

        JsonNode error = await PluginHttp.JsonOf(await client.PostJsonAsync("/api/plugins", body), HttpStatusCode.BadRequest);

        Assert.Equal("invalid_plugin", error["code"]!.GetValue<string>());
        Assert.NotEmpty(error["problems"]!.AsArray());
    }

    [Fact]
    public async Task A_folder_outside_the_plugin_roots_is_422_folder_not_allowed_and_nothing_is_loaded()
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();
        string elsewhere = PluginTestFixture.InstallExample(Path.Combine(_root, "elsewhere"));

        JsonNode outside = await PluginHttp.JsonOf(await client.PostJsonAsync("/api/plugins", new { folder = elsewhere }), HttpStatusCode.UnprocessableEntity);
        JsonNode dotdot = await PluginHttp.JsonOf(await client.PostJsonAsync("/api/plugins", new { folder = Path.Combine(Roots, "..", "elsewhere", "Example") }), HttpStatusCode.UnprocessableEntity);
        JsonNode unc = await PluginHttp.JsonOf(await client.PostJsonAsync("/api/plugins", new { folder = @"\\server\share\plugin" }), HttpStatusCode.UnprocessableEntity);

        Assert.All([outside, dotdot, unc], e => Assert.Equal("folder_not_allowed", e["code"]!.GetValue<string>()));
        Assert.DoesNotContain((await PluginHttp.JsonOf(await client.GetAsync("/api/plugins"), HttpStatusCode.OK))["plugins"]!.AsArray(), p => p!["folder"]?.GetValue<string>() == elsewhere);
        Assert.Null(await PluginHttp.CatalogStepAsync(client, "ExampleUppercase"));
    }

    // ── Rescan, workspace roots, removal ─────────────────────────────────────

    [Fact]
    public async Task Rescan_finds_a_folder_that_appeared_after_start_and_leaves_it_waiting_for_trust()
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();
        string assembly = "Later" + Guid.NewGuid().ToString("N");
        PluginTestFixture.Build(Roots, "Later", assembly, PluginTestFixture.PluginSource("Late" + Guid.NewGuid().ToString("N")[..6], "LaterTag"));

        JsonNode body = await PluginHttp.JsonOf(await client.PostAsync("/api/plugins/rescan", null), HttpStatusCode.OK);

        // One report per folder looked at that is not recorded: the one that was already waiting and the new one.
        Assert.Equal(["Example", "Later"], body["reports"]!.AsArray().Select(r => r!["id"]!.GetValue<string>()).Order());
        JsonNode later = body["list"]!["plugins"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "Later")!;
        Assert.Equal("pending-trust", later["state"]!.GetValue<string>());
        Assert.Contains(body["list"]!["pending"]!.AsArray(), p => p!["id"]!.GetValue<string>() == "Later");
        Assert.False(StepPackageTestKit.IsLoaded(assembly));
        Assert.Null(await PluginHttp.CatalogStepAsync(client, "LaterTag"));

        JsonNode done = await ApproveFolderAsync(client, "Later");
        Assert.True(done["installed"]!.GetValue<bool>());
        Assert.NotNull(await PluginHttp.CatalogStepAsync(client, "LaterTag"));
    }

    [Fact]
    public async Task The_workspace_plugins_folder_and_the_legacy_extensions_folder_are_found_without_any_setting()
    {
        using WebTestFactory factory = new();
        // The factory's workspace is under its own folder; the plugins go where the app looks (before the host starts).
        PluginTestFixture.InstallExample(Path.Combine(factory.Workspace, "plugins"));
        string legacy = PluginTestFixture.InstallExample(Path.Combine(factory.Workspace, "extensions"), "Old", manifest: null);
        File.WriteAllText(Path.Combine(legacy, "extension.json"), """{ "name": "OldExample", "version": "1.0.0", "assembly": "ExamplePlugin.dll", "contract": 1 }""");
        HttpClient client = factory.CreateClient();

        JsonNode body = await PluginHttp.JsonOf(await client.GetAsync("/api/plugins"), HttpStatusCode.OK);

        Assert.Equal(["OldExample", "Example"], body["plugins"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).OrderDescending());
        Assert.All(body["plugins"]!.AsArray(), p =>
        {
            Assert.Equal("pending-trust", p!["state"]!.GetValue<string>());
            Assert.Equal("workspace", p["scope"]!.GetValue<string>());
        });
        Assert.Equal(2, body["pending"]!.AsArray().Count);
        Assert.Contains(body["roots"]!.AsArray(), r => r!["path"]!.GetValue<string>().EndsWith("extensions", StringComparison.Ordinal));

        // Approved, the legacy one loads with the warning of its manifest.
        JsonNode done = await ApproveFolderAsync(client, "OldExample");
        Assert.True(done["installed"]!.GetValue<bool>());
        JsonNode old = (await PluginHttp.JsonOf(await client.GetAsync("/api/plugins"), HttpStatusCode.OK))["plugins"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "OldExample")!;
        Assert.Contains(old["warnings"]!.AsArray(), w => w!["code"]!.GetValue<string>() == "legacy-manifest");
    }

    [Fact]
    public async Task Delete_removes_a_folder_plugin_for_the_next_start_and_reports_what_is_not_there()
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();
        await ApproveFolderAsync(client, "Example");

        JsonNode removed = await PluginHttp.JsonOf(await client.DeleteAsync("/api/plugins/Example"), HttpStatusCode.OK);

        Assert.True(removed["removed"]!.GetValue<bool>());
        Assert.True(removed["restartRequired"]!.GetValue<bool>());
        Assert.Equal("plugin_not_found", (await PluginHttp.JsonOf(await client.DeleteAsync("/api/plugins/Nothing"), HttpStatusCode.NotFound))["code"]!.GetValue<string>());
        Assert.Equal("invalid_plugin", (await PluginHttp.JsonOf(await client.DeleteAsync("/api/plugins/bad%20id"), HttpStatusCode.BadRequest))["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Cross_site_mutations_are_rejected_and_change_nothing()
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();
        await ApproveFolderAsync(client, "Example");

        foreach ((HttpMethod method, string url, HttpContent? content) in new (HttpMethod, string, HttpContent?)[]
        {
            (HttpMethod.Post, "/api/plugins", Http.JsonBody(new { folder = Path.Combine(Roots, "Example") })),
            (HttpMethod.Post, "/api/plugins/rescan", null),
            (HttpMethod.Delete, "/api/plugins/Example", null),
            (HttpMethod.Delete, "/api/plugins/repo/Acme.X/1.0.0", null)
        })
        {
            using HttpRequestMessage request = new(method, url) { Content = content };
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);
        }

        Assert.Equal("loaded", (await PluginHttp.JsonOf(await client.GetAsync("/api/plugins"), HttpStatusCode.OK))["plugins"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "Example")!["state"]!.GetValue<string>());
    }

    // ── Packages that use a plugin ───────────────────────────────────────────

    [Fact]
    public async Task A_package_using_a_plugin_step_has_to_be_trusted_and_the_dialog_shows_the_plugin()
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();
        await ApproveFolderAsync(client, "Example");
        string id = await ImportAsync(client, "ext-imported", UpperYaml);

        JsonNode trust = (await (await client.GetAsync($"/api/packages/{id}/trust")).ReadJsonAsync())!;

        Assert.False(trust["trusted"]!.GetValue<bool>());
        Assert.True(trust["required"]!.GetValue<bool>());
        Assert.Null(trust["extensions"]);
        JsonNode item = Assert.Single(trust["plugins"]!.AsArray())!;
        Assert.Equal(("Example", "1.0.0", "folder"), (item["id"]!.GetValue<string>(), item["version"]!.GetValue<string>(), item["origin"]!.GetValue<string>()));
        Assert.Equal("explicit", item["scope"]!.GetValue<string>());
        Assert.StartsWith("sha512-", item["sha512"]!.GetValue<string>());
        Assert.Equal("up", item["steps"]![0]!.GetValue<string>());
        Assert.Contains("Example", item["folder"]!.GetValue<string>());

        HttpResponseMessage run = await client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "saved", "input": "x" }""");
        Assert.Equal(HttpStatusCode.Forbidden, run.StatusCode);
        Assert.Equal("untrusted_package", (await run.ReadJsonAsync())!["code"]!.GetValue<string>());

        string hash = trust["hash"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await client.PostJsonAsync($"/api/packages/{id}/trust", $$"""{ "hash": "{{hash}}" }""")).StatusCode);
        string runId = await Http.StartRunAsync(client, $$"""{ "package": "{{id}}", "source": "saved", "input": "x" }""");
        JsonNode finished = await Http.WaitRunAsync(client, runId);
        Assert.Equal("completed", finished["status"]!.GetValue<string>());
        Assert.Equal("HELLO", finished["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_trust_hash_covers_the_plugin_and_a_package_without_plugin_steps_is_unchanged()
    {
        const string builtin = "name: b\nsteps:\n  - id: g\n    type: GroupStep\n";
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();
        await ApproveFolderAsync(client, "Example");
        string plain = await ImportAsync(client, "ext-plain", builtin);

        JsonNode trust = (await (await client.GetAsync($"/api/packages/{plain}/trust")).ReadJsonAsync())!;

        Assert.False(trust["required"]!.GetValue<bool>());
        Assert.Null(trust["plugins"]);
        string withPlugin = await ImportAsync(client, "ext-a", UpperYaml);
        string hashWith = (await (await client.GetAsync($"/api/packages/{withPlugin}/trust")).ReadJsonAsync())!["hash"]!.GetValue<string>();
        Assert.NotEqual(trust["hash"]!.GetValue<string>(), hashWith);
    }

    [Fact]
    public async Task Saving_the_workflow_records_the_plugin_the_package_needs_in_the_manifest()
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();
        await ApproveFolderAsync(client, "Example");
        string id = await Pkg.CreateOpenAsync(client, "ext-mine");

        HttpResponseMessage saved = await client.PutJsonAsync($"/api/packages/{id}/workflow",
            """{ "document": { "name": "w", "steps": [ { "id": "up", "type": "ExampleUppercase", "properties": { "text": "hello" } } ] } }""");
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        PackageManifest manifest = PackageArchive.Read(Pkg.ZipPath(factory.Workspace, "ext-mine")).Manifest;
        Assert.Equal("Example", Assert.Single(manifest.Requires!.Plugins!).Id);
        Assert.Equal("1.0.0", manifest.Requires.Plugins![0].Min);

        // Built-in steps only again: the requirement goes.
        HttpResponseMessage plain = await client.PutJsonAsync($"/api/packages/{id}/workflow",
            """{ "document": { "name": "w", "steps": [ { "id": "g", "type": "GroupStep", "properties": {} } ] } }""");
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        Assert.Null(PackageArchive.Read(Pkg.ZipPath(factory.Workspace, "ext-mine")).Manifest.Requires);
    }

    [Fact]
    public async Task A_package_whose_plugin_is_not_installed_fails_validation_naming_it()
    {
        using WebTestFactory factory = new();
        HttpClient client = factory.CreateClient();
        string id = await ImportAsync(client, "ext-missing", UpperYaml, [new PluginRequirement("Example", Min: "1.2.0")]);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/packages/{id}/open", null)).StatusCode);

        HttpResponseMessage validate = await client.PostJsonAsync($"/api/packages/{id}/validate",
            """{ "document": { "name": "w", "steps": [ { "id": "up", "type": "ExampleUppercase", "properties": { "text": "hello" } } ] } }""");

        JsonNode body = (await validate.ReadJsonAsync())!;
        Assert.False(body["ok"]!.GetValue<bool>());
        JsonNode error = body["errors"]!.AsArray().Single(e => e!["code"]?.GetValue<string>() == "plugin_missing")!;
        Assert.Contains("needs plugin 'Example' >= 1.2.0, which is not installed", error["message"]!.GetValue<string>());
        Assert.Equal("up", error["stepId"]!.GetValue<string>());
    }

    // ── A restarted backend ──────────────────────────────────────────────────

    [Fact]
    public async Task A_restarted_backend_loads_an_approved_folder_and_asks_again_when_its_content_changed()
    {
        string workspace;
        string settings;
        using (WebTestFactory first = Factory(keep: true))
        {
            HttpClient client = first.CreateClient();
            await ApproveFolderAsync(client, "Example");
            workspace = first.Workspace;
            settings = first.SettingsFile;
        }

        await using (WebTestFactory same = new()
        {
            KeepFiles = true,
            Extra = { ["WorkflowDesigner:Workspace"] = workspace, ["WorkflowDesigner:SettingsFile"] = settings, ["WorkflowDesigner:PluginDirectories:0"] = Roots }
        })
        {
            HttpClient client = same.CreateClient();
            Assert.NotNull(await PluginHttp.CatalogStepAsync(client, "ExampleUppercase"));
            JsonNode list = await PluginHttp.JsonOf(await client.GetAsync("/api/plugins"), HttpStatusCode.OK);
            Assert.Equal("loaded", list["plugins"]!.AsArray().Single()!["state"]!.GetValue<string>());
            Assert.Empty(list["pending"]!.AsArray());
        }

        // Another build (a byte more in the tree): the recorded approval does not cover it.
        File.AppendAllText(Path.Combine(Roots, "Example", "notes.txt"), "changed");
        await using WebTestFactory changed = new()
        {
            Extra = { ["WorkflowDesigner:Workspace"] = workspace, ["WorkflowDesigner:SettingsFile"] = settings, ["WorkflowDesigner:PluginDirectories:0"] = Roots }
        };
        HttpClient second = changed.CreateClient();
        Assert.Null(await PluginHttp.CatalogStepAsync(second, "ExampleUppercase"));
        JsonNode after = await PluginHttp.JsonOf(await second.GetAsync("/api/plugins"), HttpStatusCode.OK);
        Assert.Equal("changed", Assert.Single(after["pending"]!.AsArray())!["kind"]!.GetValue<string>());
        Assert.Equal("pending-trust", after["plugins"]!.AsArray().Single()!["state"]!.GetValue<string>());
    }
}

/// <summary>
/// NuGet plugins over the API (architecture §25.9): listing, input validation, the two-step install (202 with what would be loaded, 409 when
/// another hash is approved, 200 with the exact one), the catalog refreshed with the plugin's origin, removal and reload by a restarted
/// backend. Packages are built by the tests and served by a local folder source: no network.
/// </summary>
[Collection(PluginEndpointCollection.Name)]
public sealed class PluginNugetEndpointTests : IDisposable
{
    private readonly WebTestFactory _factory = new() { KeepFiles = true };
    private readonly string _feed;
    private readonly HttpClient _client;

    public PluginNugetEndpointTests()
    {
        _feed = Path.Combine(_factory.BaseDirectory, "feed");
        Directory.CreateDirectory(_feed);
        _factory.Extra["WorkflowDesigner:NuGetSources:0"] = _feed;
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        try
        {
            Directory.Delete(_factory.BaseDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temp folder left behind is harmless.
        }
    }

    private string Pack(string id, string version, string body)
        => StepPackageTestKit.PackSteps(new NugetTestFeed(_feed), Path.Combine(_factory.BaseDirectory, "build"), id, version, body);

    /// <summary>First step and approval: returns the 200 body.</summary>
    private async Task<JsonNode> InstallApprovedAsync(string id, string version)
    {
        JsonNode pending = (await PluginHttp.JsonOf(await _client.PostJsonAsync("/api/plugins", new { id, version }), HttpStatusCode.Accepted))["pending"]!;
        return await PluginHttp.JsonOf(await _client.PostJsonAsync("/api/plugins", new
        {
            id,
            version = pending["version"]!.GetValue<string>(),
            approvedSha512 = pending["sha512"]!.GetValue<string>(),
            approvedClosure = pending["closure"]!.GetValue<string>()
        }), HttpStatusCode.OK);
    }

    private Task<JsonObject?> CatalogStepAsync(string tag) => PluginHttp.CatalogStepAsync(_client, tag);

    [Fact]
    public async Task The_list_starts_empty_with_the_repository_first_and_the_configured_sources()
    {
        JsonNode list = await PluginHttp.JsonOf(await _client.GetAsync("/api/plugins"), HttpStatusCode.OK);

        Assert.Empty(list["plugins"]!.AsArray());
        Assert.Empty(list["problems"]!.AsArray());
        Assert.Empty(list["pending"]!.AsArray());
        string repository = list["repositoryDirectory"]!.GetValue<string>();
        Assert.Equal([repository, _feed], list["sources"]!.AsArray().Select(s => s!.GetValue<string>()));
        // No https source: installs read the repository, the folder source and the cache.
        Assert.True(list["offline"]!.GetValue<bool>());
        Assert.False(list["restartRequired"]!.GetValue<bool>());
        string install = list["installDirectory"]!.GetValue<string>();
        Assert.True(Path.IsPathRooted(install));
        Assert.EndsWith("plugins", install);
        Assert.True(Path.IsPathRooted(list["cacheDirectory"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("""{ "id": "bad id", "version": "1.0.0" }""")]
    [InlineData("""{ "id": "../evil", "version": "1.0.0" }""")]
    [InlineData("""{ "id": "Acme.Steps", "version": "1.*" }""")]
    [InlineData("""{ "id": "Acme.Steps", "version": "" }""")]
    [InlineData("""{ "id": "Acme.Steps", "version": "1.0.0", "approvedSha512": "not-a-hash" }""")]
    [InlineData("""{ "id": "Acme.Steps", "version": "1.0.0", "approvedClosure": "sha256-00" }""")]
    public async Task Invalid_requests_are_400_invalid_plugin(string body)
    {
        JsonNode error = await PluginHttp.JsonOf(await _client.PostJsonAsync("/api/plugins", body), HttpStatusCode.BadRequest);

        Assert.Equal("invalid_plugin", error["code"]!.GetValue<string>());
        Assert.NotEmpty(error["problems"]!.AsArray());
    }

    [Fact]
    public async Task Install_is_202_with_nothing_loaded_then_409_for_another_hash_then_200_with_the_shown_one()
    {
        string assembly = Pack("Acme.Web", "1.0.0", StepPackageTestKit.EchoStep("WebEcho", "AcmeWebEcho") + StepPackageTestKit.EchoStep("WebPlain"));

        JsonNode first = await PluginHttp.JsonOf(await _client.PostJsonAsync("/api/plugins", new { id = "Acme.Web", version = "1.0.0" }), HttpStatusCode.Accepted);
        Assert.False(first["installed"]!.GetValue<bool>());
        Assert.False(first["report"]!["approved"]!.GetValue<bool>());
        JsonNode pending = first["pending"]!;
        Assert.Equal(("Acme.Web", "install", "nuget"), (pending["id"]!.GetValue<string>(), pending["kind"]!.GetValue<string>(), pending["origin"]!.GetValue<string>()));
        Assert.StartsWith("sha512-", pending["sha512"]!.GetValue<string>());
        Assert.StartsWith("sha256-", pending["closure"]!.GetValue<string>());
        Assert.Contains(assembly + ".dll", pending["assemblies"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.False(StepPackageTestKit.IsLoaded(assembly));
        Assert.Null(await CatalogStepAsync("AcmeWebEcho"));
        Assert.Single((await PluginHttp.JsonOf(await _client.GetAsync("/api/plugins"), HttpStatusCode.OK))["pending"]!.AsArray());

        JsonNode stale = await PluginHttp.JsonOf(await _client.PostJsonAsync("/api/plugins", new
        {
            id = "Acme.Web",
            version = "1.0.0",
            approvedSha512 = "sha512-" + Convert.ToBase64String(new byte[64])
        }), HttpStatusCode.Conflict);
        Assert.Equal("trust_stale", stale["code"]!.GetValue<string>());
        Assert.Equal(pending["sha512"]!.GetValue<string>(), stale["pending"]!["sha512"]!.GetValue<string>());
        Assert.False(StepPackageTestKit.IsLoaded(assembly));

        JsonNode installed = await PluginHttp.JsonOf(await _client.PostJsonAsync("/api/plugins", new
        {
            id = "Acme.Web",
            version = "1.0.0",
            approvedSha512 = stale["pending"]!["sha512"]!.GetValue<string>()
        }), HttpStatusCode.OK);
        Assert.True(installed["installed"]!.GetValue<bool>());
        Assert.False(installed["restartRequired"]!.GetValue<bool>());
        Assert.Contains(installed["report"]!["registered"]!.AsArray(), r => r!["tag"]!.GetValue<string>() == "AcmeWebEcho");
        Assert.True(StepPackageTestKit.IsLoaded(assembly));

        JsonObject echo = (await CatalogStepAsync("AcmeWebEcho"))!;
        Assert.Equal(("Acme.Web", "1.0.0", "nuget"), (echo["plugin"]!["id"]!.GetValue<string>(), echo["plugin"]!["version"]!.GetValue<string>(), echo["plugin"]!["origin"]!.GetValue<string>()));
        Assert.Null(echo["nuget"]);
        Assert.Null(echo["tagged"]);
        // A step without [StepTag] is registered under its full class name.
        Assert.NotNull(await CatalogStepAsync(assembly + ".WebPlain"));
        Assert.Null((await CatalogStepAsync("ScriptStep"))!["plugin"]);

        JsonNode list = await PluginHttp.JsonOf(await _client.GetAsync("/api/plugins"), HttpStatusCode.OK);
        JsonNode plugin = list["plugins"]!.AsArray().Single()!;
        Assert.Equal(("1.0.0", "loaded", "nuget"), (plugin["version"]!.GetValue<string>(), plugin["state"]!.GetValue<string>(), plugin["origin"]!.GetValue<string>()));
        Assert.Contains(plugin["steps"]!.AsArray(), s => s!["tag"]!.GetValue<string>() == assembly + ".WebPlain");
        Assert.Empty(list["pending"]!.AsArray());
    }

    [Fact]
    public async Task A_plugin_that_cannot_be_resolved_is_422_plugin_install_failed()
    {
        JsonNode error = await PluginHttp.JsonOf(await _client.PostJsonAsync("/api/plugins", new { id = "Acme.Missing", version = "1.0.0" }), HttpStatusCode.UnprocessableEntity);

        Assert.Equal("plugin_install_failed", error["code"]!.GetValue<string>());
        Assert.StartsWith("nuget-", error["report"]!["problems"]![0]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Another_version_and_delete_report_restart_required()
    {
        Pack("Acme.Upd", "1.0.0", StepPackageTestKit.EchoStep("UpdEcho", "AcmeUpd"));
        Pack("Acme.Upd", "2.0.0", StepPackageTestKit.EchoStep("UpdEcho", "AcmeUpd"));
        await InstallApprovedAsync("Acme.Upd", "1.0.0");

        JsonNode update = await InstallApprovedAsync("Acme.Upd", "2.0.0");
        Assert.True(update["installed"]!.GetValue<bool>());
        Assert.True(update["restartRequired"]!.GetValue<bool>());
        JsonNode listed = (await PluginHttp.JsonOf(await _client.GetAsync("/api/plugins"), HttpStatusCode.OK))["plugins"]![0]!;
        Assert.Equal("2.0.0", listed["version"]!.GetValue<string>());
        Assert.Equal("1.0.0", listed["loadedVersion"]!.GetValue<string>());
        Assert.Equal("restart-required", listed["state"]!.GetValue<string>());

        JsonNode removed = await PluginHttp.JsonOf(await _client.DeleteAsync("/api/plugins/Acme.Upd"), HttpStatusCode.OK);
        Assert.True(removed["removed"]!.GetValue<bool>());
        Assert.True(removed["restartRequired"]!.GetValue<bool>());
        JsonNode list = await PluginHttp.JsonOf(await _client.GetAsync("/api/plugins"), HttpStatusCode.OK);
        // Removed while loaded: still listed, as restart-required with its own message, until the restart.
        JsonNode gone = Assert.Single(list["plugins"]!.AsArray())!;
        Assert.Equal(("Acme.Upd", "restart-required", "removed"), (gone["id"]!.GetValue<string>(), gone["state"]!.GetValue<string>(), gone["error"]!["code"]!.GetValue<string>()));
        Assert.Contains("desaparecerá al reiniciar", gone["error"]!["message"]!.GetValue<string>());
        Assert.True(list["restartRequired"]!.GetValue<bool>());
        Assert.NotNull(await CatalogStepAsync("AcmeUpd"));

        Assert.Equal("plugin_not_found",
            (await PluginHttp.JsonOf(await _client.DeleteAsync("/api/plugins/Acme.Upd"), HttpStatusCode.NotFound))["code"]!.GetValue<string>());
        Assert.Equal("invalid_plugin",
            (await PluginHttp.JsonOf(await _client.DeleteAsync("/api/plugins/bad%20id"), HttpStatusCode.BadRequest))["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_cross_site_install_is_rejected()
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "/api/plugins") { Content = Http.JsonBody(new { id = "Acme.X", version = "1.0.0" }) };
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task A_cross_site_delete_is_rejected_and_removes_nothing()
    {
        Pack("Acme.Keep", "1.0.0", StepPackageTestKit.EchoStep("KeepEcho", "AcmeKeep"));
        await InstallApprovedAsync("Acme.Keep", "1.0.0");
        using HttpRequestMessage request = new(HttpMethod.Delete, "/api/plugins/Acme.Keep");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(request)).StatusCode);
        Assert.Single((await PluginHttp.JsonOf(await _client.GetAsync("/api/plugins"), HttpStatusCode.OK))["plugins"]!.AsArray());
    }

    [Fact]
    public async Task Concurrent_installs_with_and_without_approval_load_nothing_unapproved_and_install_once()
    {
        string assembly = Pack("Acme.Race", "1.0.0", StepPackageTestKit.EchoStep("RaceEcho", "AcmeRaceEcho"));

        HttpResponseMessage[] firsts = await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => _client.PostJsonAsync("/api/plugins", new { id = "Acme.Race", version = "1.0.0" })));
        JsonNode[] pendings = await Task.WhenAll(firsts.Select(r => PluginHttp.JsonOf(r, HttpStatusCode.Accepted)));
        Assert.Single(pendings.Select(p => p["pending"]!["sha512"]!.GetValue<string>()).Distinct());
        Assert.False(StepPackageTestKit.IsLoaded(assembly));

        JsonNode pending = pendings[0]["pending"]!;
        object approval = new
        {
            id = "Acme.Race",
            version = pending["version"]!.GetValue<string>(),
            approvedSha512 = pending["sha512"]!.GetValue<string>(),
            approvedClosure = pending["closure"]!.GetValue<string>()
        };
        HttpResponseMessage[] mixed = await Task.WhenAll(
            _client.PostJsonAsync("/api/plugins", approval),
            _client.PostJsonAsync("/api/plugins", new { id = "Acme.Race", version = "1.0.0" }),
            _client.PostJsonAsync("/api/plugins", approval));

        // Installs are serialized: the first approval installs; the other calls find it installed (no approval needed any more) or, if they
        // ran before it, are refused as shown above. Nothing is installed twice and nothing is loaded without the approval.
        Assert.All(mixed, r => Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted or HttpStatusCode.Conflict, r.StatusCode.ToString()));
        Assert.Contains(mixed, r => r.StatusCode == HttpStatusCode.OK);
        Assert.True(StepPackageTestKit.IsLoaded(assembly));
        Assert.Single(AppDomain.CurrentDomain.GetAssemblies(), a => a.GetName().Name == assembly);
        JsonNode list = await PluginHttp.JsonOf(await _client.GetAsync("/api/plugins"), HttpStatusCode.OK);
        Assert.Single(list["plugins"]!.AsArray());
        Assert.Empty(list["pending"]!.AsArray());
    }

    [Fact]
    public async Task A_restarted_backend_loads_the_installed_plugins_into_its_catalog()
    {
        Pack("Acme.Again", "1.0.0", StepPackageTestKit.EchoStep("AgainEcho", "AcmeAgain"));
        await InstallApprovedAsync("Acme.Again", "1.0.0");

        await using WebTestFactory restarted = new()
        {
            KeepFiles = true,
            Extra = { ["WorkflowDesigner:Workspace"] = _factory.Workspace, ["WorkflowDesigner:SettingsFile"] = _factory.SettingsFile }
        };
        using HttpClient client = restarted.CreateClient();

        JsonNode catalog = await PluginHttp.JsonOf(await client.GetAsync("/api/catalog"), HttpStatusCode.OK);
        Assert.Contains(catalog["steps"]!.AsArray(), s => s!["tag"]!.GetValue<string>() == "AcmeAgain" && s["plugin"]!["id"]!.GetValue<string>() == "Acme.Again");
        Assert.Contains(catalog["plugins"]!.AsArray(), p => p!["id"]!.GetValue<string>() == "Acme.Again");
        JsonNode list = await PluginHttp.JsonOf(await client.GetAsync("/api/plugins"), HttpStatusCode.OK);
        Assert.Equal("loaded", list["plugins"]![0]!["state"]!.GetValue<string>());
        Assert.Empty(list["problems"]!.AsArray());
    }
}

/// <summary>
/// The read-only prompts of a loaded plugin (<c>GET /api/plugins/{id}/prompts[/{name}]</c>, architecture §25.10) and the qualified tool names
/// (<c>/api/packages/{id}/tools</c>): a plugin that has a template source and a tool named like a FileTools one.
/// </summary>
[Collection(PluginEndpointCollection.Name)]
public sealed class PluginPromptsEndpointTests : IDisposable
{
    private const string Source = """
        public sealed class TplTemplates : AITaskAgent.Support.Template.ITemplateSource
        {
            public AITaskAgent.Support.Template.ITemplateProvider? Create(PluginContext context) => null;
        }
        """;

    private readonly string _root = PluginTestFixture.NewRoot();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Temp folder.
        }
    }

    private WebTestFactory Factory()
    {
        string folder = PluginTestFixture.Build(_root, "Tpl", "TplPlugin" + Guid.NewGuid().ToString("N")[..6],
            PluginTestFixture.PluginSource("Tpl" + Guid.NewGuid().ToString("N")[..6], "TplEcho", extra: Source + PluginTestFixture.ToolSource("TplView", "view_file")));
        Directory.CreateDirectory(Path.Combine(folder, "templates"));
        File.WriteAllText(Path.Combine(folder, "templates", "tpl_prompt.md"), "Hello @[_part.md]");
        File.WriteAllText(Path.Combine(folder, "templates", "_part.md"), "the part");
        File.WriteAllText(Path.Combine(_root, "secret.md"), "outside the plugin");
        return new WebTestFactory { Extra = new() { ["WorkflowDesigner:PluginDirectories:0"] = _root } };
    }

    private static async Task ApproveAsync(HttpClient client)
    {
        JsonNode pending = (await PluginHttp.JsonOf(await client.GetAsync("/api/plugins"), HttpStatusCode.OK))["pending"]!.AsArray()
            .Single(p => p!["id"]!.GetValue<string>() == "Tpl")!;
        await PluginHttp.JsonOf(await client.PostJsonAsync("/api/plugins", new
        {
            folder = pending["folder"]!.GetValue<string>(),
            approvedSha512 = pending["sha512"]!.GetValue<string>(),
            approvedClosure = pending["closure"]!.GetValue<string>()
        }), HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_loaded_plugins_prompts_are_listed_and_read_but_never_written_and_names_cannot_escape()
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();

        // Not loaded yet (waiting for trust): nothing to show.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/plugins/Tpl/prompts")).StatusCode);
        await ApproveAsync(client);

        JsonNode list = await PluginHttp.JsonOf(await client.GetAsync("/api/plugins/Tpl/prompts"), HttpStatusCode.OK);
        Assert.Equal(["tpl_prompt", "_part"], list.AsArray().Select(n => n!.GetValue<string>()));
        JsonNode body = await PluginHttp.JsonOf(await client.GetAsync("/api/plugins/Tpl/prompts/tpl_prompt"), HttpStatusCode.OK);
        Assert.Equal("Hello @[_part.md]", body["text"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/plugins/Tpl/prompts/missing")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/plugins/Nope/prompts")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/plugins/bad%20id/prompts")).StatusCode);
        foreach (string name in new[] { "a..b", "..%2Fsecret", "%2E%2E%2Fsecret", "..%5Csecret", "a%2Fb", "CON" })
        {
            HttpResponseMessage response = await client.GetAsync($"/api/plugins/Tpl/prompts/{name}");
            Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, $"{name}: {(int)response.StatusCode}");
            Assert.DoesNotContain("outside the plugin", await response.Content.ReadAsStringAsync());
        }

        // Read-only: there is no write route.
        Assert.True((await client.PutJsonAsync("/api/plugins/Tpl/prompts/tpl_prompt", """{ "text": "x" }""")).StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound);
        Assert.True((await client.DeleteAsync("/api/plugins/Tpl/prompts/tpl_prompt")).StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound);
        Assert.True((await client.PostJsonAsync("/api/plugins/Tpl/prompts/tpl_prompt", """{ "text": "x" }""")).StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound);
        Assert.Equal("Hello @[_part.md]", File.ReadAllText(Path.Combine(_root, "Tpl", "templates", "tpl_prompt.md")));
    }

    [Fact]
    public async Task Tools_carry_a_qualified_name_and_a_shadowed_file_tool_is_listed_under_it()
    {
        using WebTestFactory factory = Factory();
        HttpClient client = factory.CreateClient();
        await ApproveAsync(client);
        string id = await Pkg.OpenAsync(client, "hello-script");

        JsonArray tools = (await PluginHttp.JsonOf(await client.GetAsync($"/api/packages/{id}/tools"), HttpStatusCode.OK)).AsArray();

        JsonNode winner = tools.Single(t => t!["name"]!.GetValue<string>() == "view_file")!;
        Assert.Equal("Plugin:Tpl", winner["source"]!.GetValue<string>());
        Assert.Equal("Plugin:Tpl:view_file", winner["qualifiedName"]!.GetValue<string>());
        JsonNode shadowed = tools.Single(t => t!["name"]!.GetValue<string>() == "FileTools:view_file")!;
        Assert.Equal("FileTools", shadowed["source"]!.GetValue<string>());
        Assert.Equal("FileTools:view_file", shadowed["qualifiedName"]!.GetValue<string>());
        Assert.Equal("FileTools:list_dir", tools.Single(t => t!["name"]!.GetValue<string>() == "list_dir")!["qualifiedName"]!.GetValue<string>());
    }
}
