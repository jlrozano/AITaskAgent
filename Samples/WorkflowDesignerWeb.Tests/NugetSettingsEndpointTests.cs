using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesignerWeb.Tests;

/// <summary>The application's NuGet settings over the API (architecture §20.2): sources with their origin, the cache folder, saving to the user's settings file, applying live, probing and measuring.</summary>
public sealed class NugetSettingsEndpointTests : IDisposable
{
    private readonly WebTestFactory _factory = new();
    private readonly string _hostFeed;
    private readonly HttpClient _client;

    public NugetSettingsEndpointTests()
    {
        _hostFeed = Path.Combine(_factory.BaseDirectory, "host-feed");
        Directory.CreateDirectory(_hostFeed);
        _factory.Extra["WorkflowDesigner:NuGetSources:0"] = _hostFeed;
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private string NewFolder(string name)
    {
        var path = Path.Combine(_factory.BaseDirectory, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public async Task The_sources_of_the_host_are_listed_read_only_and_the_cache_defaults_to_the_data_folder()
    {
        var state = (await (await _client.GetAsync("/api/nuget/sources")).ReadJsonAsync())!;

        Assert.Equal(new[] { _hostFeed }, state["sources"]!.AsArray().Select(s => s!.GetValue<string>()));
        var entry = state["entries"]!.AsArray().Single()!;
        Assert.Equal("appsettings", entry["origin"]!.GetValue<string>());
        Assert.False(entry["editable"]!.GetValue<bool>());
        Assert.Equal("default", state["cacheOrigin"]!.GetValue<string>());
        Assert.EndsWith("nuget", state["cacheDirectory"]!.GetValue<string>());
        Assert.Equal(_factory.SettingsFile, state["settingsFile"]!.GetValue<string>());
    }

    [Fact]
    public async Task Saving_writes_the_user_settings_and_applies_to_the_running_backend()
    {
        var mine = NewFolder("mine");
        var cache = Path.Combine(_factory.BaseDirectory, "my-cache");

        var response = await _client.PutJsonAsync("/api/nuget/sources", new
        {
            sources = new object[]
            {
                new { name = "interno", source = mine, enabled = true },
                new { name = "apagado", source = "https://api.nuget.org/v3/index.json", enabled = false }
            },
            cacheDirectory = cache
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var state = (await response.ReadJsonAsync())!;
        Assert.Equal(new[] { _hostFeed, mine }, state["sources"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.Equal(new[] { "appsettings", "settings", "settings" }, state["entries"]!.AsArray().Select(e => e!["origin"]!.GetValue<string>()));
        Assert.False(state["entries"]!.AsArray()[2]!["enabled"]!.GetValue<bool>());
        Assert.Equal("settings", state["cacheOrigin"]!.GetValue<string>());
        Assert.Equal(Path.GetFullPath(cache), state["cacheDirectory"]!.GetValue<string>());

        // On disk, in the user's file (and next to the other settings).
        var saved = new UserSettingsStore(_factory.SettingsFile).Load();
        Assert.Equal(new[] { "interno", "apagado" }, saved.NuGet!.Sources.Select(s => s.Name));
        Assert.Equal(cache, saved.NuGet.CacheDirectory);

        // The package sections read the same list without a restart.
        var id = await Pkg.CreateOpenAsync(_client, "nuget-settings");
        var package = (await (await _client.GetAsync($"/api/packages/{id}/nuget")).ReadJsonAsync())!;
        Assert.Equal(new[] { _hostFeed, mine }, package["sources"]!.AsArray().Select(s => s!.GetValue<string>()));
    }

    [Fact]
    public async Task Invalid_sources_are_refused_with_every_problem_and_nothing_is_saved()
    {
        var response = await _client.PutJsonAsync("/api/nuget/sources", new
        {
            sources = new object[]
            {
                new { name = "http", source = "http://a.example/index.json", enabled = true },
                new { name = "auth", source = "https://user:pass@a.example/index.json", enabled = true },
                new { name = "rel", source = "relative", enabled = true }
            },
            cacheDirectory = "relative-cache"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = (await response.ReadJsonAsync())!;
        Assert.Equal("invalid_nuget_settings", body["code"]!.GetValue<string>());
        Assert.Equal(4, body["problems"]!.AsArray().Count);
        Assert.False(File.Exists(_factory.SettingsFile));
    }

    [Fact]
    public async Task A_folder_source_is_probed_and_the_cache_is_measured()
    {
        var feed = NewFolder("probe-feed");
        File.WriteAllBytes(Path.Combine(feed, "x.1.0.0.nupkg"), new byte[10]);

        var probe = (await (await _client.PostJsonAsync("/api/nuget/sources/test", new { source = feed })).ReadJsonAsync())!;
        Assert.True(probe["ok"]!.GetValue<bool>());
        Assert.Equal(1, probe["packages"]!.GetValue<int>());
        var missing = (await (await _client.PostJsonAsync("/api/nuget/sources/test", new { source = Path.Combine(feed, "nope") })).ReadJsonAsync())!;
        Assert.False(missing["ok"]!.GetValue<bool>());

        var cache = NewFolder("measured-cache");
        File.WriteAllBytes(Path.Combine(cache, "a.nupkg"), new byte[100]);
        Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync("/api/nuget/sources", new { sources = Array.Empty<object>(), cacheDirectory = cache })).StatusCode);
        var info = (await (await _client.GetAsync("/api/nuget/cache")).ReadJsonAsync())!;
        Assert.Equal((true, 1, 1, 100L), (info["exists"]!.GetValue<bool>(), info["files"]!.GetValue<int>(), info["packages"]!.GetValue<int>(), info["bytes"]!.GetValue<long>()));
    }
}
