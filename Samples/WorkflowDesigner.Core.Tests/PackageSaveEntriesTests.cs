using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// <see cref="PackageStore.SaveEntries(PackageSession, IReadOnlyCollection{string}, bool)"/>: the partial save that writes into the
/// zip only the entries a single edit touched (the configuration, the workflow, a schema or a prompt).
/// </summary>
public sealed class PackageSaveEntriesTests
{
    private const string FlowYaml = """
        name: flow
        steps:
          - id: hello
            type: ScriptStep
            script: |
              return { greeting: "hi" };
        """;

    private static string ZipOf(TestWorkspace ws) => Path.Combine(ws.Packages.WorkflowsDirectory, "main.zip");

    private static JsonObject Config(string key) => new()
    {
        ["DefaultProfile"] = "default",
        ["Providers"] = new JsonObject { ["Fake"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:1", ["ApiKey"] = key } },
        ["Profiles"] = new JsonObject { ["default"] = new JsonObject { ["Provider"] = "Fake", ["Model"] = "fake-model" } }
    };

    private static async Task<TestWorkspace> SavedWorkspaceAsync()
    {
        TestWorkspace ws = new();
        ws.Store.SaveWorkflow(FlowYaml);
        await ws.Store.SaveSchemaAsync("Person", """{ "type": "object" }""");
        ws.Store.SavePrompt("greeter", "Hello");
        ws.Packages.Save(ws.Main);
        return ws;
    }

    [Fact]
    public async Task Saving_the_config_changes_only_config_json_and_the_manifest_and_leaves_unsaved_edits_unsaved()
    {
        await using TestWorkspace ws = await SavedWorkspaceAsync();
        PackageContents before = PackageArchive.Read(ZipOf(ws), ws.Reader);

        // Unsaved edits of the workflow and a prompt, plus a new configuration.
        ws.Store.SaveWorkflow(FlowYaml.Replace("hi", "hello there", StringComparison.Ordinal));
        ws.Store.SavePrompt("greeter", "Changed");
        ws.Environment.Save(Config("${NEW_KEY}"));

        SaveResult result = ws.Packages.SaveEntries(ws.Main, [PackageFormat.ConfigEntry]);

        Assert.True(result.Changed);
        PackageContents after = PackageArchive.Read(ZipOf(ws), ws.Reader);
        Assert.Equal(before.Entries.Keys.Order(), after.Entries.Keys.Order());
        string[] changed = [.. after.Entries.Where(e => !e.Value.SequenceEqual(before.Entries[e.Key])).Select(e => e.Key).Order()];
        Assert.Contains("config.json", changed);
        Assert.All(changed, name => Assert.True(name is "config.json" or "manifest.json", name)); // the manifest's updatedAt moves unless it is the same instant
        Assert.Contains("${NEW_KEY}", after.TryGetText("config.json"));
        Assert.Equal("Hello", after.TryGetText("prompts/greeter.md"));
        Assert.True(after.Manifest.UpdatedAt >= before.Manifest.UpdatedAt);

        // What is still unsaved is still reported (the configuration no longer is).
        Assert.True(ws.Packages.HasChanges(ws.Main));
        ws.Packages.Save(ws.Main);
        Assert.False(ws.Packages.HasChanges(ws.Main));
        Assert.Equal("Changed", PackageArchive.Read(ZipOf(ws), ws.Reader).TryGetText("prompts/greeter.md"));
    }

    [Fact]
    public async Task Saving_only_the_config_leaves_nothing_pending_when_nothing_else_changed()
    {
        await using TestWorkspace ws = await SavedWorkspaceAsync();
        ws.Environment.Save(Config("${NEW_KEY}"));
        Assert.True(ws.Packages.HasChanges(ws.Main));

        ws.Packages.SaveEntries(ws.Main, [PackageFormat.ConfigEntry]);

        Assert.False(ws.Packages.HasChanges(ws.Main));
        string sha = PackageArchive.Sha256Of(ZipOf(ws));
        SaveResult again = ws.Packages.SaveEntries(ws.Main, [PackageFormat.ConfigEntry]);
        Assert.False(again.Changed);
        Assert.Equal(sha, PackageArchive.Sha256Of(ZipOf(ws))); // unchanged config: the zip is not rewritten
    }

    [Fact]
    public async Task Workflow_schemas_and_prompts_can_be_written_and_deleted_one_entry_at_a_time()
    {
        await using TestWorkspace ws = await SavedWorkspaceAsync();
        ws.Store.SavePrompt("greeter", "Changed");
        ws.Store.SavePrompt("other", "Other");
        ws.Store.SaveWorkflow(FlowYaml.Replace("hi", "bye", StringComparison.Ordinal), new WorkflowLayout { Positions = new() { ["hello"] = new LayoutPoint(1, 2) } });

        ws.Packages.SaveEntries(ws.Main, ["prompts/greeter.md"]);
        PackageContents one = PackageArchive.Read(ZipOf(ws), ws.Reader);
        Assert.Equal("Changed", one.TryGetText("prompts/greeter.md"));
        Assert.False(one.Has("prompts/other.md"));
        Assert.Contains("hi", one.TryGetText("workflow.yaml"));

        ws.Packages.SaveEntries(ws.Main, [PackageFormat.WorkflowEntry, PackageFormat.LayoutEntry]);
        PackageContents two = PackageArchive.Read(ZipOf(ws), ws.Reader);
        Assert.Contains("bye", two.TryGetText("workflow.yaml"));
        Assert.True(two.Has("layout.json"));
        Assert.False(two.Has("prompts/other.md"));

        ws.Store.DeleteSchema("Person");
        ws.Packages.SaveEntries(ws.Main, [], ["schemas/Person.json"]);
        Assert.False(PackageArchive.Read(ZipOf(ws), ws.Reader).Has("schemas/Person.json"));
        Assert.True(ws.Packages.HasChanges(ws.Main)); // prompts/other.md is still only in the working copy
    }

    [Fact]
    public async Task A_zip_modified_outside_is_a_409_and_the_zip_is_left_as_it_was()
    {
        await using TestWorkspace ws = await SavedWorkspaceAsync();
        PackageContents outside = PackageArchive.Read(ZipOf(ws), ws.Reader);
        outside.SetText("prompts/outside.md", "from outside");
        PackageArchive.WriteFile(ZipOf(ws), outside, ws.Reader);
        string sha = PackageArchive.Sha256Of(ZipOf(ws));
        ws.Environment.Save(Config("${NEW_KEY}"));

        PackageConflictException conflict = Assert.Throws<PackageConflictException>(() => ws.Packages.SaveEntries(ws.Main, [PackageFormat.ConfigEntry]));

        Assert.Equal("modified", conflict.Conflict);
        Assert.Equal(sha, PackageArchive.Sha256Of(ZipOf(ws)));
        Assert.True(ws.Packages.HasChanges(ws.Main)); // the configuration stays pending

        ws.Packages.SaveEntries(ws.Main, [PackageFormat.ConfigEntry], delete: null, force: true);
        Assert.Contains("${NEW_KEY}", PackageArchive.Read(ZipOf(ws), ws.Reader).TryGetText("config.json"));
    }

    [Fact]
    public async Task A_read_only_session_refuses_it_and_the_manifest_cannot_be_named()
    {
        await using TestWorkspace ws = await SavedWorkspaceAsync();
        using PackageStore second = ws.NewStore();
        PackageSession readOnly = second.Open(ws.Id).Session!;
        string sha = PackageArchive.Sha256Of(ZipOf(ws));

        Assert.Throws<PackageReadOnlyException>(() => second.SaveEntries(readOnly, [PackageFormat.ConfigEntry]));
        Assert.Equal(sha, PackageArchive.Sha256Of(ZipOf(ws)));
        Assert.Throws<ArgumentException>(() => ws.Packages.SaveEntries(ws.Main, [PackageFormat.ManifestEntry]));
    }

    [Fact]
    public async Task A_new_secret_with_the_password_locked_is_refused_before_the_zip_is_touched()
    {
        await using TestWorkspace ws = new(configure: o => o.RequireMasterKeyForNewSecrets = true);
        ws.Packages.Save(ws.Main);
        string sha = PackageArchive.Sha256Of(ZipOf(ws));

        SecretsLockedException locked = Assert.Throws<SecretsLockedException>(() => ws.Environment.Save(Config("sk-literal-secret")));

        Assert.Equal("secrets_locked", locked.Code);
        Assert.Equal(sha, PackageArchive.Sha256Of(ZipOf(ws)));
        // A variable needs no password: saving it goes through and reaches the zip.
        ws.Environment.Save(Config("${A_VARIABLE}"));
        ws.Packages.SaveEntries(ws.Main, [PackageFormat.ConfigEntry]);
        Assert.Contains("${A_VARIABLE}", PackageArchive.Read(ZipOf(ws), ws.Reader).TryGetText("config.json"));
    }

    [Fact]
    public async Task A_session_run_on_the_saved_zip_sees_the_new_configuration()
    {
        await using TestWorkspace ws = await SavedWorkspaceAsync();
        ws.Environment.Save(Config("${NEW_KEY}"));

        ws.Packages.SaveEntries(ws.Main, [PackageFormat.ConfigEntry]);

        Assert.Contains("${NEW_KEY}", ws.Packages.ReadSaved(ws.Id).TryGetText("config.json"));
    }
}
