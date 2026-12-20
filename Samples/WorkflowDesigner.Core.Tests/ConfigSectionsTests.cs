using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>Architecture §20: importing only some sections of a configuration (providers, profiles, MCP, Timeouts, an extension's own section) and the user's NuGet settings.</summary>
public sealed class ConfigSectionsTests
{
    private static JsonObject Source() => new()
    {
        ["DefaultProfile"] = "analyst",
        ["Providers"] = new JsonObject
        {
            ["OpenAiBase"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:1", ["ApiKey"] = "${SOURCE_KEY}" },
            ["Azure"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:2", ["ApiKey"] = "${AZURE_KEY}" }
        },
        ["Profiles"] = new JsonObject
        {
            ["analyst"] = new JsonObject { ["Provider"] = "OpenAiBase", ["Model"] = "m1" },
            ["writer"] = new JsonObject { ["Provider"] = "Azure", ["Model"] = "m2" }
        },
        ["Mcp"] = new JsonArray(new JsonObject { ["Name"] = "docs", ["TransportType"] = "StreamableHttp", ["Url"] = "http://localhost:9/mcp" }),
        ["Timeouts"] = new JsonObject { ["DefaultStepTimeout"] = 90 },
        ["Storage"] = new JsonObject { ["Context"] = new JsonObject { ["Type"] = "memory" } },
        ["Extensions"] = new JsonObject
        {
            ["Acme.Analysis"] = new JsonObject { ["Mode"] = "A" },
            ["Other"] = new JsonObject { ["X"] = 1 }
        }
    };

    private static JsonObject Destination() => new()
    {
        ["DefaultProfile"] = "default",
        ["Providers"] = new JsonObject { ["Mine"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:3", ["ApiKey"] = "${MY_KEY}" } },
        ["Profiles"] = new JsonObject { ["default"] = new JsonObject { ["Provider"] = "Mine", ["Model"] = "mine-model" } }
    };

    private static JsonObject Raw(TestWorkspace ws) => (JsonObject)JsonNode.Parse(File.ReadAllText(ws.Main.Workspace.ConfigPath))!;

    private static async Task<TestWorkspace> WithDestinationAsync()
    {
        TestWorkspace ws = new();
        ws.Environment.Save(Destination());
        await Task.CompletedTask;
        return ws;
    }

    [Fact]
    public void Describe_lists_the_sections_the_configuration_has_with_their_names()
    {
        var sections = ConfigSections.Describe(Source());

        Assert.Equal(["providers", "profiles", "mcp", "timeouts", "storage", "plugins:Acme.Analysis", "plugins:Other"], sections.Select(s => s.Id));
        Assert.Equal(2, sections.Single(s => s.Id == "providers").Count);
        Assert.Equal(["OpenAiBase", "Azure"], sections.Single(s => s.Id == "providers").Names);
        Assert.Equal(["docs"], sections.Single(s => s.Id == "mcp").Names);
        Assert.DoesNotContain(sections, s => s.Id == "filetools");
        Assert.Empty(ConfigSections.Describe([]));
    }

    [Fact]
    public void Normalize_rejects_unknown_and_empty_selections_and_keeps_none_as_everything()
    {
        Assert.Null(ConfigSections.Normalize(null));
        Assert.Equal(["providers", "plugins:Acme.Analysis"], ConfigSections.Normalize(["Providers", " providers ", "Extensions:Acme.Analysis", "plugins:Acme.Analysis"]));
        Assert.Throws<ArgumentException>(() => ConfigSections.Normalize(["secrets"]));
        Assert.Throws<ArgumentException>(() => ConfigSections.Normalize([]));
        Assert.Throws<ArgumentException>(() => ConfigSections.Normalize(["extensions:"]));
        Assert.Throws<ArgumentException>(() => ConfigSections.Normalize(["plugins:"]));
    }

    [Fact]
    public async Task Merging_only_the_providers_adds_them_and_leaves_roles_mcp_and_the_rest_alone()
    {
        await using TestWorkspace ws = await WithDestinationAsync();

        ConfigApplyResult result = ws.Library.ApplyConfigObject(Source(), ws.Main, ApplyMode.Merge, ["providers"]);

        JsonObject config = Raw(ws);
        Assert.Equal(["Mine", "OpenAiBase", "Azure"], config["Providers"]!.AsObject().Select(p => p.Key));
        Assert.Equal(["default"], config["Profiles"]!.AsObject().Select(p => p.Key));
        Assert.Equal("default", config["DefaultProfile"]!.GetValue<string>());
        Assert.Null(config["Mcp"]);
        Assert.Null(config["Timeouts"]);
        Assert.Null(config["Extensions"]);
        Assert.Null(config["Plugins"]);
        Assert.Equal(["providers"], result.Sections);
    }

    [Fact]
    public async Task Importing_profiles_without_the_providers_they_point_to_warns_but_does_not_block()
    {
        await using TestWorkspace ws = await WithDestinationAsync();

        ConfigApplyResult result = ws.Library.ApplyConfigObject(Source(), ws.Main, ApplyMode.Merge, ["profiles"]);

        Assert.Equal(["default", "analyst", "writer"], Raw(ws)["Profiles"]!.AsObject().Select(p => p.Key));
        string warning = Assert.Single(result.Warnings, w => w.StartsWith("Los perfiles importados apuntan", StringComparison.Ordinal));
        Assert.Contains("'OpenAiBase'", warning);
        Assert.Contains("'Azure'", warning);
    }

    [Fact]
    public async Task Importing_providers_and_profiles_together_leaves_no_warning_about_missing_providers()
    {
        await using TestWorkspace ws = await WithDestinationAsync();

        ConfigApplyResult result = ws.Library.ApplyConfigObject(Source(), ws.Main, ApplyMode.Merge, ["providers", "profiles"]);

        Assert.DoesNotContain(result.Warnings, w => w.StartsWith("Los perfiles importados apuntan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replacing_only_the_profiles_swaps_them_and_keeps_the_destination_providers()
    {
        await using TestWorkspace ws = await WithDestinationAsync();

        // The former section id (roles) is read as profiles.
        ConfigApplyResult result = ws.Library.ApplyConfigObject(Source(), ws.Main, ApplyMode.Replace, ["roles"]);

        JsonObject config = Raw(ws);
        Assert.Equal(["analyst", "writer"], config["Profiles"]!.AsObject().Select(p => p.Key));
        Assert.Equal("analyst", config["DefaultProfile"]!.GetValue<string>());
        Assert.Equal(["Mine"], config["Providers"]!.AsObject().Select(p => p.Key));
        Assert.Contains(result.Warnings, w => w.StartsWith("Los perfiles importados apuntan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_plugin_section_is_copied_alone_from_a_source_not_migrated_yet_and_kept_as_a_conflict_when_it_differs()
    {
        await using TestWorkspace ws = await WithDestinationAsync();

        // The source still says Extensions (before plugins): it is read as Plugins, and the package gets Plugins.
        ws.Library.ApplyConfigObject(Source(), ws.Main, ApplyMode.Merge, ["plugins:Acme.Analysis"]);
        Assert.Null(Raw(ws)["Extensions"]);
        Assert.Equal(["Acme.Analysis"], Raw(ws)["Plugins"]!.AsObject().Select(p => p.Key));
        Assert.Equal("A", Raw(ws)["Plugins"]!["Acme.Analysis"]!["Mode"]!.GetValue<string>());

        JsonObject changed = Source();
        changed["Extensions"]!["Acme.Analysis"]!["Mode"] = "B";
        ConfigApplyResult again = ws.Library.ApplyConfigObject(changed, ws.Main, ApplyMode.Merge, ["plugins:Acme.Analysis"]);
        Assert.Equal("A", Raw(ws)["Plugins"]!["Acme.Analysis"]!["Mode"]!.GetValue<string>());
        ConfigConflict conflict = Assert.Single(again.Conflicts);
        Assert.Equal(("plugin", "Acme.Analysis"), (conflict.Kind, conflict.Name));

        ws.Library.ApplyConfigObject(changed, ws.Main, ApplyMode.Replace, ["extensions:Acme.Analysis"]);
        Assert.Equal("B", Raw(ws)["Plugins"]!["Acme.Analysis"]!["Mode"]!.GetValue<string>());
    }

    [Fact]
    public async Task Without_sections_the_whole_configuration_is_applied_as_before()
    {
        await using TestWorkspace ws = await WithDestinationAsync();

        ConfigApplyResult result = ws.Library.ApplyConfigObject(Source(), ws.Main, ApplyMode.Replace);

        JsonObject config = Raw(ws);
        Assert.Equal(["OpenAiBase", "Azure"], config["Providers"]!.AsObject().Select(p => p.Key));
        Assert.NotNull(config["Mcp"]);
        Assert.Null(config["Extensions"]);
        Assert.NotNull(config["Plugins"]);
        Assert.Null(result.Sections);
    }

    [Fact]
    public async Task An_unknown_section_is_an_error_and_changes_nothing()
    {
        await using TestWorkspace ws = await WithDestinationAsync();
        string before = File.ReadAllText(ws.Main.Workspace.ConfigPath);

        Assert.Throws<ArgumentException>(() => ws.Library.ApplyConfigObject(Source(), ws.Main, ApplyMode.Merge, ["nope"]));

        Assert.Equal(before, File.ReadAllText(ws.Main.Workspace.ConfigPath));
    }

    // ── User NuGet settings ──────────────────────────────────────────────────

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "wfd-nuget-settings-tests", Guid.NewGuid().ToString("N"), "settings.json");

    [Fact]
    public void Disabled_sources_are_kept_in_the_settings_but_not_used()
    {
        UserSettingsStore store = new(TempFile());
        Assert.True(store.SaveNuGet(new NuGetUserSettings
        {
            Sources =
            [
                new NuGetSourceEntry { Name = "interno", Source = "C:\\feeds\\interno" },
                new NuGetSourceEntry { Name = "nuget.org", Source = "https://api.nuget.org/v3/index.json", Enabled = false }
            ],
            CacheDirectory = "C:\\cache\\nuget"
        }));

        UserSettings settings = store.Load();
        Assert.Equal(["C:\\feeds\\interno"], NugetSourceConfig.Resolve(null, settings, environment: ""));
        Assert.Equal(2, settings.AllNuGetSources().Count);
        Assert.Equal(Path.GetFullPath("C:\\cache\\nuget"), NugetUserConfig.ResolveCache(null, settings));
    }

    [Fact]
    public void The_old_plain_list_is_still_read_and_is_folded_into_the_entries_on_the_first_save()
    {
        string file = TempFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{ "nugetSources": ["C:\\old"] }""");
        UserSettingsStore store = new(file);

        Assert.Equal(["C:\\old"], NugetSourceConfig.Resolve(null, store.Load(), environment: ""));
        NuGetUserSettings current = new() { Sources = store.Load().AllNuGetSources() };
        Assert.True(store.SaveNuGet(current));

        UserSettings after = store.Load();
        Assert.Empty(after.NuGetSources);
        Assert.Equal(["C:\\old"], after.NuGet!.Sources.Select(s => s.Source));
        Assert.Equal(["C:\\old"], NugetSourceConfig.Resolve(null, after, environment: ""));
    }

    [Fact]
    public void Saving_the_nuget_settings_keeps_the_workspaces_of_the_file()
    {
        UserSettingsStore store = new(TempFile());
        store.RecordOpened(Path.Combine(Path.GetTempPath(), "some-workspace"));

        store.SaveNuGet(new NuGetUserSettings { Sources = [new NuGetSourceEntry { Name = "a", Source = Path.GetTempPath() }] });

        Assert.NotNull(store.Load().LastWorkspace);
    }

    [Fact]
    public void Validation_rejects_blank_repeated_insecure_and_authenticated_sources()
    {
        Assert.Empty(NugetUserConfig.Validate([new NuGetSourceEntry { Name = "ok", Source = Path.GetTempPath() }, new NuGetSourceEntry { Name = "web", Source = "https://api.nuget.org/v3/index.json" }], null));

        List<string> problems = NugetUserConfig.Validate(
        [
            new NuGetSourceEntry { Name = "", Source = Path.GetTempPath() },
            new NuGetSourceEntry { Name = "dup", Source = "https://a.example/index.json" },
            new NuGetSourceEntry { Name = "DUP", Source = "https://a.example/index.json" },
            new NuGetSourceEntry { Name = "http", Source = "http://a.example/index.json" },
            new NuGetSourceEntry { Name = "auth", Source = "https://user:pass@a.example/index.json" },
            new NuGetSourceEntry { Name = "token", Source = "https://a.example/index.json?token=1" },
            new NuGetSourceEntry { Name = "rel", Source = "feeds\\x" },
            new NuGetSourceEntry { Name = "empty", Source = " " }
        ], "relative\\cache");

        Assert.Contains(problems, p => p.Contains("falta el nombre"));
        Assert.Contains(problems, p => p.Contains("nombre está repetido"));
        Assert.Contains(problems, p => p.Contains("origen está repetido"));
        Assert.Contains(problems, p => p.Contains("«http»") && p.Contains("https://"));
        Assert.Contains(problems, p => p.Contains("«auth»") && p.Contains("autenticación"));
        Assert.Contains(problems, p => p.Contains("«token»"));
        Assert.Contains(problems, p => p.Contains("«rel»") && p.Contains("absoluta"));
        Assert.Contains(problems, p => p.Contains("«empty»"));
        Assert.Contains(problems, p => p.Contains("caché"));
    }

    [Fact]
    public void Describe_says_where_each_source_comes_from_and_only_the_settings_ones_are_editable()
    {
        UserSettings settings = new() { NuGet = new NuGetUserSettings { Sources = [new NuGetSourceEntry { Name = "mine", Source = "C:\\mine", Enabled = false }] } };

        var views = NugetUserConfig.Describe(["C:\\host"], settings, environment: "C:\\env;C:\\host");

        Assert.Equal([("C:\\host", "appsettings", false), ("C:\\env", "env", false), ("mine", "settings", true)], views.Select(v => (v.Name, v.Origin, v.Editable)));
        Assert.False(views.Single(v => v.Name == "mine").Enabled);
    }

    [Fact]
    public void The_cache_folder_of_the_host_wins_over_the_one_of_the_settings()
    {
        UserSettings settings = new() { NuGet = new NuGetUserSettings { CacheDirectory = Path.Combine(Path.GetTempPath(), "from-settings") } };

        Assert.Equal(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "from-host")), NugetUserConfig.ResolveCache(Path.Combine(Path.GetTempPath(), "from-host"), settings));
        Assert.Equal(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "from-settings")), NugetUserConfig.ResolveCache(null, settings));
        Assert.Null(NugetUserConfig.ResolveCache(null, new UserSettings()));
    }

    [Fact]
    public async Task The_cache_is_measured_and_a_folder_source_is_probed_without_network()
    {
        string folder = Path.Combine(Path.GetTempPath(), "wfd-nuget-cache-tests", Guid.NewGuid().ToString("N"));
        Assert.False(NugetUserConfig.InspectCache(folder).Exists);

        Directory.CreateDirectory(Path.Combine(folder, "a", "1.0.0"));
        File.WriteAllBytes(Path.Combine(folder, "a", "1.0.0", "a.1.0.0.nupkg"), new byte[100]);
        File.WriteAllBytes(Path.Combine(folder, "a", "1.0.0", "a.dll"), new byte[50]);

        NugetCacheInfo info = NugetUserConfig.InspectCache(folder);
        Assert.Equal((true, 2, 1, 150L), (info.Exists, info.Files, info.Packages, info.Bytes));

        NuGetSourceProbe probe = await NugetUserConfig.ProbeAsync(folder);
        Assert.True(probe.Ok);
        Assert.Equal(1, probe.Packages);
        Assert.False((await NugetUserConfig.ProbeAsync(Path.Combine(folder, "missing"))).Ok);
        Assert.False((await NugetUserConfig.ProbeAsync("http://a.example/index.json")).Ok);
        Assert.False((await NugetUserConfig.ProbeAsync("relative")).Ok);
    }
}
