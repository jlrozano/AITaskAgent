using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// <c>GET /api/workspace</c> and <c>POST /api/workspace/open</c> (architecture §13.5): the open workspace, the recent ones, path
/// validation, the 409s (a run in progress, unsaved changes), the closing of the edit sessions, the master password that stays
/// unlocked, and the user settings. Every host runs over temporary folders (settings file included).
/// </summary>
public sealed class WorkspaceEndpointTests : IDisposable
{
    private readonly WebTestFactory _factory = new() { RequireMasterKey = true };
    private readonly HttpClient _client;

    public WorkspaceEndpointTests() => _client = _factory.CreateClient();

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private string Elsewhere(string name) => Path.Combine(_factory.BaseDirectory, name);

    private Task<HttpResponseMessage> OpenAsync(string path, bool? create = null, bool? discard = null)
        => _client.PostJsonAsync("/api/workspace/open", new { path, create, discard });

    private async Task<JsonNode> GetAsync() => (await (await _client.GetAsync("/api/workspace")).ReadJsonAsync())!;

    private static async Task<string> CodeAsync(HttpResponseMessage response) => (await response.ReadJsonAsync())!["code"]!.GetValue<string>();

    private UserSettings Settings() => new UserSettingsStore(_factory.SettingsFile).Load();

    [Fact]
    public async Task Get_reports_the_open_workspace_and_an_explicit_one_does_not_touch_the_user_settings()
    {
        JsonNode info = await GetAsync();

        Assert.Equal(Path.GetFullPath(_factory.Workspace), info["path"]!.GetValue<string>(), ignoreCase: true);
        Assert.Equal("workspace", info["name"]!.GetValue<string>());
        Assert.Equal("explicit", info["source"]!.GetValue<string>());
        Assert.True(info["isSample"]!.GetValue<bool>());
        Assert.False(info["isDefault"]!.GetValue<bool>());
        Assert.Null(info["gitRepository"]);
        Assert.Equal(Path.Combine(_factory.Workspace, "data"), info["dataDirectory"]!.GetValue<string>(), ignoreCase: true);
        Assert.False(File.Exists(_factory.SettingsFile));
    }

    [Fact]
    public async Task Creating_a_workspace_seeds_it_switches_the_packages_and_remembers_it()
    {
        string created = Elsewhere("created");

        HttpResponseMessage response = await OpenAsync(created, create: true);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonNode info = (await response.ReadJsonAsync())!;
        Assert.Equal(created, info["path"]!.GetValue<string>(), ignoreCase: true);
        Assert.Equal("opened", info["source"]!.GetValue<string>());
        Assert.True(info["isSample"]!.GetValue<bool>());
        Assert.True(File.Exists(Path.Combine(created, "workflows", "hello-script.zip")));
        Assert.Equal(created, _factory.Services.GetRequiredService<WorkflowDesignerOptions>().Workspace, ignoreCase: true);

        // The packages listed now are the new workspace's: a package made here lands in the new folder only.
        Assert.Equal(HttpStatusCode.Created, (await _client.PostJsonAsync("/api/packages", """{ "name": "only-in-created" }""")).StatusCode);
        Assert.True(File.Exists(Pkg.ZipPath(created, "only-in-created")));
        Assert.False(File.Exists(Pkg.ZipPath(_factory.Workspace, "only-in-created")));
        Assert.Contains(
            (await (await _client.GetAsync("/api/packages")).ReadJsonAsync())!.AsArray(), p => p!["name"]!.GetValue<string>() == "only-in-created");

        Assert.Equal(created, Settings().LastWorkspace, ignoreCase: true);
        Assert.False((await GetAsync())["isSample"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Opening_an_existing_workspace_goes_back_and_the_recent_list_keeps_the_latest_first()
    {
        string second = Elsewhere("second");
        Assert.Equal(HttpStatusCode.OK, (await OpenAsync(second, create: true)).StatusCode);

        HttpResponseMessage back = await OpenAsync(_factory.Workspace);

        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        JsonNode info = (await back.ReadJsonAsync())!;
        string[] recent = [.. info["recent"]!.AsArray().Select(r => r!["path"]!.GetValue<string>())];
        Assert.Equal([Path.GetFullPath(_factory.Workspace), second], recent, StringComparer.OrdinalIgnoreCase);
        Assert.True(info["recent"]![0]!["current"]!.GetValue<bool>());
        Assert.Equal(Path.GetFullPath(_factory.Workspace), Settings().LastWorkspace, ignoreCase: true);

        // The same workspace again is not an error and changes nothing.
        Assert.Equal(HttpStatusCode.OK, (await OpenAsync(_factory.Workspace)).StatusCode);
    }

    [Fact]
    public async Task Invalid_paths_are_400_with_a_code_and_nothing_is_written()
    {
        string notWorkspace = Elsewhere("plain");
        Directory.CreateDirectory(notWorkspace);
        string full = Elsewhere("full");
        Directory.CreateDirectory(full);
        File.WriteAllText(Path.Combine(full, "keep.txt"), "x");
        string aFile = Elsewhere("a-file.txt");
        File.WriteAllText(aFile, "x");

        (string? path, bool create, string code)[] cases =
        [
            (null, false, "invalid_path"),
            ("relative\\folder", false, "invalid_path"),
            (Path.GetPathRoot(_factory.Workspace), false, "invalid_path"),
            (Elsewhere("missing"), false, "invalid_path"),
            (aFile, false, "invalid_path"),
            (notWorkspace, false, "not_a_workspace"),
            (full, true, "not_empty"),
            (Path.Combine(_factory.BaseDirectory, "no-parent", "child"), true, "invalid_path"),
            (Path.Combine(_factory.Workspace, "inside"), true, "nested_workspace"),
            (Path.Combine(_factory.Workspace, "data", "packages"), false, "nested_workspace"),
            (_factory.BaseDirectory, false, "nested_workspace"),
            (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false, "invalid_path"),
        ];
        foreach ((string? path, bool create, string code) in cases)
        {
            HttpResponseMessage response = await OpenAsync(path!, create);
            Assert.True(HttpStatusCode.BadRequest == response.StatusCode, $"'{path}' (create={create}) answered {(int)response.StatusCode}.");
            Assert.Equal(code, await CodeAsync(response));
        }

        Assert.False(Directory.Exists(Path.Combine(_factory.Workspace, "inside")));
        Assert.False(Directory.Exists(Path.Combine(_factory.BaseDirectory, "no-parent")));
        Assert.Equal(["keep.txt"], Directory.EnumerateFileSystemEntries(full).Select(Path.GetFileName));
        Assert.Equal(Path.GetFullPath(_factory.Workspace), (await GetAsync())["path"]!.GetValue<string>(), ignoreCase: true);
        Assert.False(File.Exists(_factory.SettingsFile));
    }

    [Fact]
    public async Task A_run_in_progress_is_409_and_the_workspace_stays()
    {
        string package = await Pkg.OpenAsync(_client, "hello-script");
        string run = await Http.StartRunAsync(_client, Samples.EndlessDocumentRun(package));
        try
        {
            HttpResponseMessage refused = await OpenAsync(Elsewhere("while-running"), create: true);

            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal("runs_active", await CodeAsync(refused));
            Assert.Equal(Path.GetFullPath(_factory.Workspace), (await GetAsync())["path"]!.GetValue<string>(), ignoreCase: true);
            Assert.False(Directory.Exists(Elsewhere("while-running")));
        }
        finally
        {
            await _client.PostAsync($"/api/runs/{run}/cancel", null);
        }

        await Http.WaitRunAsync(_client, run);
        Assert.Equal(HttpStatusCode.OK, (await OpenAsync(Elsewhere("after-run"), create: true)).StatusCode);
    }

    [Fact]
    public async Task Unsaved_changes_are_409_until_discard_and_switching_closes_the_edit_sessions()
    {
        string id = await Pkg.CreateOpenAsync(_client, "pending");
        string zip = Pkg.ZipPath(_factory.Workspace, "pending");

        // The zip changes from outside: the next edit stays in the working copy only (see the package tests), so the session is dirty.
        PackageContents outside = PackageArchive.Read(zip);
        outside.SetText("README.md", "edited elsewhere");
        PackageArchive.WriteFile(zip, outside);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PutJsonAsync($"/api/packages/{id}/prompts/lost", """{ "text": "x" }""")).StatusCode);

        HttpResponseMessage refused = await OpenAsync(Elsewhere("after-unsaved"), create: true);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        JsonNode body = (await refused.ReadJsonAsync())!;
        Assert.Equal("unsaved_changes", body["code"]!.GetValue<string>());
        Assert.Equal(id, body["packages"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("pending", body["packages"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(Path.GetFullPath(_factory.Workspace), (await GetAsync())["path"]!.GetValue<string>(), ignoreCase: true);
        Assert.NotNull(_factory.Services.GetRequiredService<PackageStore>().GetOpen(id));

        Assert.Equal(HttpStatusCode.OK, (await OpenAsync(Elsewhere("after-unsaved"), create: true, discard: true)).StatusCode);

        Assert.Null(_factory.Services.GetRequiredService<PackageStore>().GetOpen(id));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/packages/{id}")).StatusCode);
        // The old workspace was left as it was: its zip has the outside edit, not the discarded one.
        Assert.DoesNotContain("lost", PackageArchive.Read(zip).PromptNames);
        Assert.Equal(HttpStatusCode.OK, (await OpenAsync(_factory.Workspace)).StatusCode);
        Assert.Equal(id, await Pkg.IdAsync(_client, "pending"));
    }

    [Fact]
    public async Task Open_sessions_without_changes_are_closed_without_asking()
    {
        string id = await Pkg.CreateOpenAsync(_client, "clean");

        Assert.Equal(HttpStatusCode.OK, (await OpenAsync(Elsewhere("clean-switch"), create: true)).StatusCode);

        Assert.Null(_factory.Services.GetRequiredService<PackageStore>().GetOpen(id));
        Assert.Equal(HttpStatusCode.OK, (await OpenAsync(_factory.Workspace)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/open", null)).StatusCode);
    }

    [Fact]
    public async Task The_unlocked_master_password_survives_a_workspace_change()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.PostJsonAsync("/api/secrets/unlock", new { password = "correct horse battery" })).StatusCode);
        Assert.True((await (await _client.GetAsync("/api/secrets/status")).ReadJsonAsync())!["unlocked"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.OK, (await OpenAsync(Elsewhere("with-key"), create: true)).StatusCode);

        Assert.True((await (await _client.GetAsync("/api/secrets/status")).ReadJsonAsync())!["unlocked"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_data_folder_follows_the_workspace_and_a_configured_data_folder_stays_with_the_startup_workspace()
    {
        string data = Elsewhere("custom-data");
        using WebTestFactory configured = new() { Extra = { ["WorkflowDesigner:DataDirectory"] = data } };
        using HttpClient client = configured.CreateClient();
        Assert.Equal(data, (await (await client.GetAsync("/api/workspace")).ReadJsonAsync())!["dataDirectory"]!.GetValue<string>(), ignoreCase: true);

        string other = Path.Combine(configured.BaseDirectory, "other");
        JsonNode moved = (await (await client.PostJsonAsync("/api/workspace/open", new { path = other, create = true })).ReadJsonAsync())!;
        Assert.Equal(Path.Combine(other, "data"), moved["dataDirectory"]!.GetValue<string>(), ignoreCase: true);

        JsonNode back = (await (await client.PostJsonAsync("/api/workspace/open", new { path = configured.Workspace })).ReadJsonAsync())!;
        Assert.Equal(Path.GetFullPath(data), back["dataDirectory"]!.GetValue<string>(), ignoreCase: true);
    }

    [Fact]
    public async Task A_workspace_inside_a_git_repository_is_reported()
    {
        string repository = Elsewhere("repo");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));

        JsonNode info = (await (await OpenAsync(Path.Combine(repository, "ws"), create: true)).ReadJsonAsync())!;

        Assert.Equal(repository, info["gitRepository"]!.GetValue<string>(), ignoreCase: true);
        Assert.Null((await (await OpenAsync(_factory.Workspace)).ReadJsonAsync())!["gitRepository"]);
    }

    [Fact]
    public async Task A_remembered_workspace_is_opened_at_the_next_start_and_an_explicit_one_wins()
    {
        string remembered = Elsewhere("remembered");
        Assert.Equal(HttpStatusCode.OK, (await OpenAsync(remembered, create: true)).StatusCode);

        // Same settings file, no explicit workspace: it starts on the remembered one.
        using (WebTestFactory restarted = new()
        {
            KeepFiles = true,
            Extra = { ["WorkflowDesigner:Workspace"] = "", ["WorkflowDesigner:SettingsFile"] = _factory.SettingsFile }
        })
        {
            using HttpClient client = restarted.CreateClient();
            JsonNode info = (await (await client.GetAsync("/api/workspace")).ReadJsonAsync())!;
            Assert.Equal(remembered, info["path"]!.GetValue<string>(), ignoreCase: true);
            Assert.Equal("last", info["source"]!.GetValue<string>());
        }

        // An explicit workspace beats the remembered one and is not recorded.
        using WebTestFactory explicitFactory = new() { Extra = { ["WorkflowDesigner:SettingsFile"] = _factory.SettingsFile } };
        using HttpClient explicitClient = explicitFactory.CreateClient();
        JsonNode explicitInfo = (await (await explicitClient.GetAsync("/api/workspace")).ReadJsonAsync())!;
        Assert.Equal(Path.GetFullPath(explicitFactory.Workspace), explicitInfo["path"]!.GetValue<string>(), ignoreCase: true);
        Assert.Equal(remembered, Settings().LastWorkspace, ignoreCase: true);
    }

    [Fact]
    public async Task Without_an_explicit_or_remembered_workspace_the_default_location_is_created_and_remembered()
    {
        using WebTestFactory fresh = new() { Extra = { ["WorkflowDesigner:Workspace"] = "" } };
        using HttpClient client = fresh.CreateClient();

        JsonNode info = (await (await client.GetAsync("/api/workspace")).ReadJsonAsync())!;

        Assert.Equal(fresh.DefaultWorkspace, info["path"]!.GetValue<string>(), ignoreCase: true);
        Assert.Equal("default", info["source"]!.GetValue<string>());
        Assert.True(info["isDefault"]!.GetValue<bool>());
        Assert.True(File.Exists(Path.Combine(fresh.DefaultWorkspace, "workflows", "hello-script.zip")));
        Assert.Equal(fresh.DefaultWorkspace, new UserSettingsStore(fresh.SettingsFile).Load().LastWorkspace, ignoreCase: true);
        Assert.False(File.Exists(Path.Combine(fresh.BaseDirectory, "workspace", "workflows", "hello-script.zip")));
    }

    [Fact]
    public async Task The_other_routes_keep_working_after_a_switch()
    {
        Assert.Equal(HttpStatusCode.OK, (await OpenAsync(Elsewhere("routes"), create: true)).StatusCode);

        string package = await Pkg.OpenAsync(_client, "hello-script");
        string run = await Http.StartRunAsync(_client, Samples.HelloRunBody(package));
        Assert.Equal("completed", (await Http.WaitRunAsync(_client, run))["status"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/library/configs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/sessions")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/runs/suspended")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostJsonAsync("/api/workspace/migrate", """{ "dryRun": true }""")).StatusCode);
        Assert.Empty(_factory.Services.GetRequiredService<RunManager>().ListSuspended());
    }
}
