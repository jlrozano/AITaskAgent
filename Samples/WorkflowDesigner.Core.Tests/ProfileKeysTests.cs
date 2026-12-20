using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The LLM part of a package's <c>config.json</c> with the current keys (<c>Profiles</c>, <c>DefaultProfile</c>,
/// <c>ProfileDefaults</c>) and the former ones (<c>Roles</c>, <c>DefaultRole</c>, <c>RoleDefaults</c>) read as aliases.
/// </summary>
public sealed class ProfileKeysTests : IAsyncLifetime
{
    private readonly TestWorkspace _ws = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _ws.DisposeAsync();

    private static JsonObject Legacy() => new()
    {
        ["Providers"] = new JsonObject { ["Fake"] = new JsonObject { ["BaseUrl"] = "http://fake.test/v1", ["ApiKey"] = "${K}" } },
        ["Roles"] = new JsonObject { ["writer"] = new JsonObject { ["Provider"] = "Fake", ["Model"] = "m" } },
        ["DefaultRole"] = "writer",
        ["RoleDefaults"] = new JsonObject { ["Inference"] = new JsonObject { ["MaxTokens"] = 10 } }
    };

    [Fact]
    public void A_new_package_has_profiles_and_no_roles()
    {
        JsonObject config = ConfigStore.DefaultConfig();

        Assert.Equal(["Providers", "Profiles", "DefaultProfile"], config.Select(p => p.Key));
    }

    [Fact]
    public void A_file_with_the_former_keys_reads_and_saves_with_the_current_ones()
    {
        File.WriteAllText(_ws.Store.ConfigPath, Legacy().ToJsonString());

        JsonObject read = _ws.Environment.Read();
        Assert.Equal(["Providers", "Profiles", "DefaultProfile", "ProfileDefaults"], read.Select(p => p.Key));
        Assert.Equal(["writer"], ConfigStore.ProfileNames(read));
        Assert.Equal("writer", ConfigStore.DefaultProfile(read));

        _ws.Environment.Save(read);
        JsonObject saved = JsonNode.Parse(File.ReadAllText(_ws.Store.ConfigPath))!.AsObject();
        Assert.Null(saved["Roles"]);
        Assert.Null(saved["DefaultRole"]);
        Assert.Null(saved["RoleDefaults"]);
        Assert.Equal("writer", saved["DefaultProfile"]!.GetValue<string>());
    }

    [Fact]
    public void Saving_the_former_keys_writes_the_current_ones()
    {
        _ws.Environment.Save(Legacy());

        JsonObject saved = JsonNode.Parse(File.ReadAllText(_ws.Store.ConfigPath))!.AsObject();
        Assert.Equal(["writer"], saved["Profiles"]!.AsObject().Select(p => p.Key));
        Assert.Null(saved["Roles"]);
    }

    [Fact]
    public void When_both_keys_are_present_the_current_one_wins()
    {
        JsonObject config = Legacy();
        config["Profiles"] = new JsonObject { ["editor"] = new JsonObject { ["Provider"] = "Fake", ["Model"] = "m" } };
        config["DefaultProfile"] = "editor";
        File.WriteAllText(_ws.Store.ConfigPath, config.ToJsonString());

        JsonObject read = _ws.Environment.Read();

        Assert.Equal(["editor"], ConfigStore.ProfileNames(read));
        Assert.Equal("editor", ConfigStore.DefaultProfile(read));
        Assert.Null(read["Roles"]);
    }

    [Fact]
    public void The_name_helpers_and_the_validation_accept_a_raw_object_with_the_former_keys()
    {
        JsonObject legacy = Legacy();

        Assert.Equal(["writer"], ConfigStore.ProfileNames(legacy));
        Assert.Equal("writer", ConfigStore.DefaultProfile(legacy));
        Assert.Empty(ConfigStore.Validate(legacy));
        legacy["DefaultRole"] = "ghost";
        Assert.Contains(ConfigStore.Validate(legacy), e => e.StartsWith("Default LLM profile 'ghost' is not configured. Available profiles: writer.", StringComparison.Ordinal));
        Assert.NotNull(legacy["Roles"]);
    }

    [Fact]
    public void The_former_section_id_is_read_as_profiles_and_a_legacy_source_is_described_with_profiles()
    {
        Assert.Equal([ConfigSections.Profiles, ConfigSections.Providers], ConfigSections.Normalize(["roles", "providers", "Profiles"]));

        IReadOnlyList<ConfigSectionInfo> sections = ConfigSections.Describe(Legacy());

        ConfigSectionInfo profiles = Assert.Single(sections, s => s.Id == ConfigSections.Profiles);
        Assert.Equal(["writer"], profiles.Names);
    }

    [Fact]
    public void Merging_a_legacy_source_adds_its_roles_as_profiles()
    {
        _ws.Environment.Save(ConfigStore.DefaultConfig());

        ConfigApplyResult result = _ws.Library.ApplyConfigObject(Legacy(), _ws.Main, ApplyMode.Merge);

        JsonObject config = JsonNode.Parse(File.ReadAllText(_ws.Store.ConfigPath))!.AsObject();
        Assert.Equal(["writer"], config["Profiles"]!.AsObject().Select(p => p.Key));
        Assert.Equal("writer", config["DefaultProfile"]!.GetValue<string>());
        Assert.NotNull(config["ProfileDefaults"]);
        Assert.Null(config["Roles"]);
        Assert.Empty(result.Conflicts);
    }
}
