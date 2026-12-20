using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Sessions;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The packages of a workspace (specification §4, cases 1-11): create, edit sessions on a working copy, save with its 409,
/// save as, rename, delete, import, export, the index, locks and recovery of a copy left behind.
/// </summary>
public sealed class PackageStoreTests
{
    private const string FlowYaml = """
        name: flow
        steps:
          - id: hello
            type: ScriptStep
            script: |
              return { greeting: "hi " + input.name };
        """;

    private const string PersonSchema = """{ "type": "object", "properties": { "name": { "type": "string" } } }""";

    private static string ZipOf(TestWorkspace ws, string name = "main") => Path.Combine(ws.Packages.WorkflowsDirectory, name + ".zip");

    private static string Sha(string path) => PackageArchive.Sha256Of(path);

    private static List<string> Names(string path) => Zips.Names(File.ReadAllBytes(path));

    // ── Case 1 and 2: creating, saving, saving again ─────────────────────────

    [Fact]
    public async Task A_new_package_has_the_entries_of_the_format_in_order_and_saving_twice_changes_nothing()
    {
        await using TestWorkspace ws = new();
        Assert.Equal(["manifest.json", "workflow.yaml", "config.json"], Names(ZipOf(ws)));

        ws.Store.SaveWorkflow(FlowYaml, new WorkflowLayout { Positions = new() { ["hello"] = new LayoutPoint(10, 20) } });
        await ws.Store.SaveSchemaAsync("Person", PersonSchema);
        ws.Store.SavePrompt("greeter", "Hello");
        Assert.True(ws.Packages.HasChanges(ws.Main));

        SaveResult first = ws.Packages.Save(ws.Main);

        Assert.True(first.Changed);
        Assert.False(ws.Packages.HasChanges(ws.Main));
        Assert.Equal(["manifest.json", "workflow.yaml", "layout.json", "config.json", "schemas/Person.json", "prompts/greeter.md"], Names(ZipOf(ws)));
        string sha = Sha(ZipOf(ws));
        DateTimeOffset updatedAt = PackageArchive.Read(ZipOf(ws), ws.Reader).Manifest.UpdatedAt;

        SaveResult second = ws.Packages.Save(ws.Main);

        Assert.False(second.Changed);
        Assert.Equal(sha, Sha(ZipOf(ws)));
        Assert.Equal(updatedAt, PackageArchive.Read(ZipOf(ws), ws.Reader).Manifest.UpdatedAt);
    }

    [Fact]
    public async Task Editing_a_prompt_changes_only_that_entry_and_the_manifest_date()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(FlowYaml);
        await ws.Store.SaveSchemaAsync("Person", PersonSchema);
        ws.Store.SavePrompt("greeter", "Hello");
        ws.Packages.Save(ws.Main);
        PackageContents before = PackageArchive.Read(ZipOf(ws), ws.Reader);

        ws.Store.SavePrompt("greeter", "Hello there");
        ws.Packages.Save(ws.Main);
        PackageContents after = PackageArchive.Read(ZipOf(ws), ws.Reader);

        string[] changed = [.. after.Entries.Where(e => !e.Value.SequenceEqual(before.Entries[e.Key])).Select(e => e.Key).Order()];
        Assert.Contains("prompts/greeter.md", changed);
        Assert.All(changed, name => Assert.True(name is "manifest.json" or "prompts/greeter.md", name)); // the manifest only when the second changed too
        Assert.Equal(before.Entries.Keys.Order(), after.Entries.Keys.Order());
        Assert.Equal(before.Manifest.Id, after.Manifest.Id);
        Assert.Equal(before.Manifest.CreatedAt, after.Manifest.CreatedAt);
    }

    [Fact]
    public async Task A_save_whose_workflow_cannot_be_read_is_refused_and_the_zip_stays()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(FlowYaml);
        ws.Packages.Save(ws.Main);
        byte[] before = File.ReadAllBytes(ZipOf(ws));

        File.WriteAllText(ws.Store.WorkflowPath, "name: x\nsteps:\n  - just text\n");

        Assert.Equal("invalid-workflow", Assert.Throws<InvalidPackageException>(() => ws.Packages.Save(ws.Main)).Code);
        Assert.Equal(before, File.ReadAllBytes(ZipOf(ws)));
    }

    [Fact]
    public async Task A_crash_while_saving_leaves_the_previous_zip_readable_case_5()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(FlowYaml);
        ws.Packages.Save(ws.Main);
        byte[] before = File.ReadAllBytes(ZipOf(ws));
        ws.Store.SavePrompt("late", "never saved");

        ws.Packages.AfterTempValidated = _ => throw new IOException("the process was killed");
        Assert.Throws<IOException>(() => ws.Packages.Save(ws.Main));
        ws.Packages.AfterTempValidated = null;

        Assert.Equal(before, File.ReadAllBytes(ZipOf(ws)));
        Assert.Empty(Directory.GetFiles(ws.Packages.WorkflowsDirectory, ".*.tmp"));
        Assert.True(ws.Packages.HasChanges(ws.Main));
        ws.Packages.Save(ws.Main); // and the next one works
        Assert.Contains("prompts/late.md", Names(ZipOf(ws)));
    }

    // ── Case 3 and 4: importing what must not come in ────────────────────────

    [Theory]
    [MemberData(nameof(PackageArchiveTests.HostileEntries), MemberType = typeof(PackageArchiveTests))]
    public async Task Importing_a_hostile_zip_is_a_422_and_workflows_stay_as_they_were(string name, string code)
    {
        await using TestWorkspace ws = new();
        string[] before = [.. Directory.GetFiles(ws.Packages.WorkflowsDirectory)];

        InvalidPackageException ex = Assert.Throws<InvalidPackageException>(() =>
            ws.Packages.Import(new MemoryStream(Zips.ValidPlus((name, Zips.Text("x"), 0))), "imported"));

        Assert.Equal(code, ex.Code);
        Assert.Equal(before, Directory.GetFiles(ws.Packages.WorkflowsDirectory));
        Assert.Single(ws.Packages.List());
    }

    [Fact]
    public async Task Importing_a_symlink_a_case_duplicate_and_a_bomb_leaves_nothing_behind()
    {
        await using TestWorkspace ws = new();
        byte[][] zips =
        [
            Zips.ValidPlus(("schemas/l.json", Zips.Text("x"), unchecked((int)0xA1FF0000))),
            Zips.ValidPlus(("schemas/A.json", Zips.Text("{ }"), 0), ("schemas/a.json", Zips.Text("{ }"), 0)),
            Zips.ValidPlus(("prompts/huge.md", Zips.Text(new string('a', 6 * 1024 * 1024)), 0)),
            Zips.ValidPlus([.. Enumerable.Range(0, 501).Select(i => ($"prompts/p{i}.md", Zips.Text("x"), 0))])
        ];

        foreach (byte[] zip in zips)
        {
            Assert.IsAssignableFrom<InvalidPackageException>(Record.Exception(() => ws.Packages.Import(new MemoryStream(zip), "imported")));
        }

        Assert.Single(Directory.GetFiles(ws.Packages.WorkflowsDirectory, "*.zip"));
        Assert.Empty(Directory.GetFiles(ws.Packages.WorkflowsDirectory, ".*.tmp"));
    }

    [Fact]
    public async Task Import_and_export_round_trip_with_a_new_id_when_the_id_is_taken()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(FlowYaml);
        ws.Store.SavePrompt("greeter", "Hello");
        ws.Packages.Save(ws.Main);

        ExportedPackage export = ws.Packages.Export(ws.Id);
        PackageSummary imported = ws.Packages.Import(new MemoryStream(export.Content), "copy");

        Assert.Equal("main.zip", export.FileName);
        Assert.Equal(File.ReadAllBytes(ZipOf(ws)), export.Content);
        Assert.NotEqual(ws.Id, imported.Id);
        Assert.Equal("copy", imported.Name);
        PackageContents copy = PackageArchive.Read(ZipOf(ws, "copy"), ws.Reader);
        Assert.Equal("copy", copy.Manifest.Name);
        Assert.Equal("Hello", copy.TryGetText("prompts/greeter.md"));
        Assert.Throws<PackageNameConflictException>(() => ws.Packages.Import(new MemoryStream(export.Content), "copy"));
        Assert.Throws<InvalidWorkspaceNameException>(() => ws.Packages.Import(new MemoryStream(export.Content), "../escape"));
        Assert.Equal(["copy", "main"], ws.Packages.List().Select(p => p.Name));
    }

    // ── Case 6: the zip changed from outside ─────────────────────────────────

    [Fact]
    public async Task A_zip_modified_outside_is_a_conflict_force_overwrites_and_save_as_makes_another_package()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(FlowYaml);
        string originalId = ws.Id;

        PackageContents outside = PackageArchive.Read(ZipOf(ws), ws.Reader);
        outside.SetText("prompts/outside.md", "from outside");
        PackageArchive.WriteFile(ZipOf(ws), outside, ws.Reader);
        ws.Store.SavePrompt("mine", "from the editor");

        PackageConflictException conflict = Assert.Throws<PackageConflictException>(() => ws.Packages.Save(ws.Main));
        Assert.Equal("modified", conflict.Conflict);
        Assert.NotNull(conflict.SavedAt);
        Assert.Equal("from outside", PackageArchive.Read(ZipOf(ws), ws.Reader).TryGetText("prompts/outside.md"));

        ws.Packages.Save(ws.Main, force: true);
        PackageContents forced = PackageArchive.Read(ZipOf(ws), ws.Reader);
        Assert.Equal("from the editor", forced.TryGetText("prompts/mine.md"));
        Assert.False(forced.Has("prompts/outside.md"));

        // Save as: the content goes to a new package with a new id, and the session follows it.
        ws.Store.SavePrompt("after", "only in the copy");
        PackageSummary saved = ws.Packages.SaveAs(ws.Main, "other");
        Assert.NotEqual(originalId, saved.Id);
        Assert.Equal(saved.Id, ws.Main.PackageId);
        Assert.Equal("other", ws.Main.PackageName);
        Assert.Equal("only in the copy", PackageArchive.Read(ZipOf(ws, "other"), ws.Reader).TryGetText("prompts/after.md"));
        Assert.False(PackageArchive.Read(ZipOf(ws), ws.Reader).Has("prompts/after.md"));
        Assert.Equal(originalId, PackageArchive.Read(ZipOf(ws), ws.Reader).Manifest.Id);
        Assert.False(ws.Packages.HasChanges(ws.Main));
        Assert.Throws<PackageNameConflictException>(() => ws.Packages.SaveAs(ws.Main, "main"));
        ws.Store.SavePrompt("more", "x");
        Assert.True(ws.Packages.Save(ws.Main).Changed); // the session saves into the new zip
        Assert.Contains("prompts/more.md", Names(ZipOf(ws, "other")));
    }

    [Fact]
    public async Task A_zip_deleted_outside_is_a_conflict_too()
    {
        await using TestWorkspace ws = new();
        ws.Store.SavePrompt("p", "x");
        ws.Packages.Close(ws.Main, discard: true);
        PackageSession session = ws.Packages.Open(ws.Id).Session!;
        session.Lock?.Dispose();
        File.Delete(ZipOf(ws));

        Assert.Equal("deleted", Assert.Throws<PackageConflictException>(() => ws.Packages.Save(session)).Conflict);
        ws.Packages.Save(session, force: true);
        Assert.True(File.Exists(ZipOf(ws)));
    }

    // ── Open, close ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Opening_twice_returns_the_same_session_and_closing_with_changes_needs_discard()
    {
        await using TestWorkspace ws = new();
        Assert.Same(ws.Main, ws.Packages.Open(ws.Id).Session);
        Assert.Same(ws.Main, ws.Packages.GetByEditId(ws.Main.EditId));
        ws.Store.SavePrompt("unsaved", "x");

        Assert.Throws<PackageHasChangesException>(() => ws.Packages.Close(ws.Main));
        Assert.NotNull(ws.Packages.GetOpen(ws.Id));

        ws.Packages.Close(ws.Main, discard: true);

        Assert.Null(ws.Packages.GetOpen(ws.Id));
        Assert.Throws<PackageNotOpenException>(() => ws.Packages.RequireOpen(ws.Id));
        Assert.Empty(Directory.GetDirectories(ws.Packages.WorkDirectory));
        Assert.Empty(Directory.GetFiles(ws.Packages.WorkDirectory));
        Assert.Empty(Directory.GetFiles(ws.Packages.WorkflowsDirectory, ".*.lock"));
        PackageSession reopened = ws.Packages.Open(ws.Id).Session!;
        Assert.Empty(reopened.Workspace.ListPrompts());
    }

    [Fact]
    public async Task The_working_copy_path_never_leaves_the_core_and_unknown_or_ambiguous_ids_are_refused()
    {
        await using TestWorkspace ws = new();

        Assert.DoesNotContain(ws.Main.EditId, JsonSerializer.Serialize(ws.Packages.List()));
        Assert.Throws<PackageNotFoundException>(() => ws.Packages.Open(new string('0', 32)));
        Assert.Throws<PackageNotFoundException>(() => ws.Packages.Get("../../x"));
        Assert.False(ws.Packages.Exists("nope"));
        Assert.False(ws.Packages.Delete(new string('0', 32)));
    }

    // ── Case 7: renaming and moving ──────────────────────────────────────────

    [Fact]
    public async Task Renaming_keeps_the_id_follows_the_open_session_and_keeps_unsaved_changes_unsaved()
    {
        await using TestWorkspace ws = new();
        ws.Store.SavePrompt("unsaved", "still not saved");

        PackageSummary renamed = ws.Packages.Rename(ws.Id, "renamed");

        Assert.Equal(ws.Id, renamed.Id);
        Assert.Equal("renamed", ws.Main.PackageName);
        Assert.False(File.Exists(ZipOf(ws)));
        Assert.Equal("renamed", PackageArchive.Read(ZipOf(ws, "renamed"), ws.Reader).Manifest.Name);
        Assert.True(ws.Packages.HasChanges(ws.Main));
        Assert.False(PackageArchive.Read(ZipOf(ws, "renamed"), ws.Reader).Has("prompts/unsaved.md"));
        ws.Packages.Save(ws.Main);
        Assert.True(PackageArchive.Read(ZipOf(ws, "renamed"), ws.Reader).Has("prompts/unsaved.md"));
        Assert.Equal("renamed", PackageArchive.Read(ZipOf(ws, "renamed"), ws.Reader).Manifest.Name);

        ws.NewPackage("taken");
        Assert.Throws<PackageNameConflictException>(() => ws.Packages.Rename(ws.Id, "taken"));
        Assert.Throws<InvalidWorkspaceNameException>(() => ws.Packages.Rename(ws.Id, "bad name"));
        Assert.Equal("Renamed", ws.Packages.Rename(ws.Id, "Renamed").Name); // only the case changes
    }

    private const string AskYaml = """
        name: ask
        steps:
          - id: ask
            type: SuspendStep
            message: "Name?"
          - id: done
            type: ScriptStep
            script: |
              return { got: input };
        """;

    [Fact]
    public async Task Sessions_and_suspended_runs_stay_linked_through_a_rename_and_a_move_by_hand()
    {
        await using TestWorkspace ws = new();
        PackageSession flow = ws.NewPackage("flow", AskYaml);
        string id = flow.PackageId;
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = id, Source = PackageSource.Saved });
        Assert.Equal(RunStatuses.Suspended, (await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60))).Status);
        SessionDto session = ws.Sessions.Create(id);
        Assert.Equal("flow", session.Workflow);

        ws.Packages.Rename(id, "renamed");

        Assert.Equal("renamed", ws.Sessions.Get(session.Id).Workflow);
        Assert.Equal(id, ws.Sessions.List(id).Single().PackageId);
        SuspendedRunDto listed = Assert.Single(ws.Runs.ListSuspended());
        Assert.Equal("renamed", listed.PackageName);
        Assert.Equal(id, listed.PackageId);

        // A move by hand while the package is closed: the id is what is looked up.
        ws.Packages.Close(flow);
        File.Move(ZipOf(ws, "renamed"), ZipOf(ws, "moved"));
        Assert.Equal("moved", ws.Packages.Get(id).Name);
        Assert.Equal("moved", ws.Sessions.Get(session.Id).Workflow);

        string resumed = await ws.Runs.ResumeAsync(runId, JsonNode.Parse("\"Ana\""));
        RunInfo done = await ws.Runs.WaitAsync(resumed).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatuses.Completed, done.Status);
        Assert.Equal(id, done.PackageId);
        Assert.Equal("moved", done.Workflow);
    }

    [Fact]
    public async Task Deleting_a_package_leaves_its_sessions_as_orphans()
    {
        await using TestWorkspace ws = new();
        PackageSession flow = ws.NewPackage("flow", AskYaml);
        SessionDto session = ws.Sessions.Create(flow.PackageId);

        Assert.True(ws.Packages.Delete(flow.PackageId));

        Assert.False(File.Exists(ZipOf(ws, "flow")));
        Assert.Null(ws.Packages.GetOpen(flow.PackageId));
        SessionSummaryDto listed = ws.Sessions.List().Single(s => s.Id == session.Id);
        Assert.True(listed.Orphaned);
        Assert.True(ws.Sessions.Get(session.Id).Orphaned);
        await Assert.ThrowsAsync<PackageNotFoundException>(() => ws.Sessions.StartTurnAsync(session.Id, JsonNode.Parse("{}")));
        Assert.Single(ws.Sessions.List(flow.PackageId));
    }

    // ── Case 8: two zips with the same id ────────────────────────────────────

    [Fact]
    public async Task Two_zips_with_the_same_id_are_listed_as_duplicates_until_one_gets_a_new_id()
    {
        await using TestWorkspace ws = new();
        ws.Packages.Close(ws.Main);
        File.Copy(ZipOf(ws), ZipOf(ws, "copy"));

        IReadOnlyList<PackageSummary> list = ws.Packages.List();

        Assert.Equal(["copy", "main"], list.Select(p => p.Name));
        Assert.All(list, p => Assert.Contains("duplicate-id", p.Problems));
        DuplicatePackageIdException ex = Assert.Throws<DuplicatePackageIdException>(() => ws.Packages.Open(ws.Id));
        Assert.Equal(["copy.zip", "main.zip"], ex.Files);

        PackageSummary fixedUp = ws.Packages.AssignNewId("copy");

        Assert.NotEqual(ws.Id, fixedUp.Id);
        Assert.All(ws.Packages.List(), p => Assert.DoesNotContain("duplicate-id", p.Problems));
        Assert.NotNull(ws.Packages.Open(ws.Id).Session);
        Assert.Throws<PackageOpenException>(() => ws.Packages.AssignNewId("main"));
    }

    [Fact]
    public async Task A_zip_that_is_not_a_package_is_listed_with_its_problem_without_an_id()
    {
        await using TestWorkspace ws = new();
        File.WriteAllText(ZipOf(ws, "garbage"), "not a zip");
        File.WriteAllBytes(ZipOf(ws, "hostile"), Zips.ValidPlus(("../../evil", Zips.Text("x"), 0)));

        IReadOnlyList<PackageSummary> list = ws.Packages.List();

        PackageSummary garbage = list.Single(p => p.Name == "garbage");
        Assert.Null(garbage.Id);
        Assert.StartsWith("invalid:", Assert.Single(garbage.Problems));
        Assert.Null(list.Single(p => p.Name == "hostile").Id);
        Assert.NotNull(list.Single(p => p.Name == "main").Id);
    }

    // ── Case 9: a working copy left behind ───────────────────────────────────

    [Fact]
    public async Task A_working_copy_left_by_a_session_that_ended_is_offered_and_recovered()
    {
        await using TestWorkspace ws = new();
        ws.Store.SavePrompt("draft", "unsaved work");
        ws.Packages.Dispose(); // the process went away with changes not saved

        using PackageStore second = ws.NewStore();
        OpenResult asked = second.Open(ws.Id);
        Assert.True(asked.Recoverable);
        Assert.Null(asked.Session);
        Assert.Null(second.GetOpen(ws.Id));

        OpenResult recovered = second.Open(ws.Id, RecoveryChoice.Recover);

        Assert.True(recovered.Recovered);
        Assert.Equal("unsaved work", recovered.Session!.Workspace.ReadPrompt("draft"));
        Assert.True(second.HasChanges(recovered.Session));
        second.Save(recovered.Session);
        Assert.Contains("prompts/draft.md", Names(ZipOf(ws)));
        second.Close(recovered.Session);
        using PackageStore third = ws.NewStore();
        Assert.False(third.Open(ws.Id).Recoverable);
    }

    [Fact]
    public async Task A_working_copy_can_be_discarded_and_one_of_an_older_zip_is_not_offered()
    {
        await using TestWorkspace ws = new();
        ws.Store.SavePrompt("draft", "unsaved work");
        ws.Packages.Dispose();

        using PackageStore second = ws.NewStore();
        PackageSession discarded = second.Open(ws.Id, RecoveryChoice.Discard).Session!;
        Assert.False(discarded.Recovered);
        Assert.Empty(discarded.Workspace.ListPrompts());
        second.Close(discarded);
        Assert.Empty(Directory.GetFiles(second.WorkDirectory, "*.json"));

        // A second orphan whose zip has changed since it was opened (another save came in between): not the same origin.
        using PackageStore third = ws.NewStore();
        PackageSession editing = third.Open(ws.Id).Session!;
        editing.Workspace.SavePrompt("old", "x");
        third.Dispose();
        PackageContents moved = PackageArchive.Read(ZipOf(ws), ws.Reader);
        moved.SetText("prompts/other.md", "saved by somebody else");
        PackageArchive.WriteFile(ZipOf(ws), moved, ws.Reader);

        using PackageStore fourth = ws.NewStore();
        OpenResult fresh = fourth.Open(ws.Id);
        Assert.False(fresh.Recoverable);
        Assert.Equal(["other"], fresh.Session!.Workspace.ListPrompts());
    }

    // ── RN-08: locks ─────────────────────────────────────────────────────────

    [Fact]
    public async Task A_package_open_in_another_process_opens_read_only_and_refuses_every_write()
    {
        await using TestWorkspace ws = new();
        using PackageStore second = ws.NewStore();

        PackageSession readOnly = second.Open(ws.Id).Session!;

        Assert.True(readOnly.ReadOnly);
        Assert.Contains("pid", readOnly.LockedBy);
        Assert.Throws<PackageReadOnlyException>(() => readOnly.Workspace.SavePrompt("p", "x"));
        Assert.Throws<PackageReadOnlyException>(() => readOnly.Config.Save(ConfigStore.DefaultConfig()));
        Assert.Throws<PackageReadOnlyException>(() => second.Save(readOnly));
        Assert.Throws<PackageReadOnlyException>(() => second.Rename(ws.Id, "nope"));
        PackageSummary listed = second.List().Single(p => p.Id == ws.Id);
        Assert.True(listed.Open);
        Assert.True(listed.ReadOnly);
        second.Close(readOnly);
        Assert.Throws<PackageReadOnlyException>(() => second.Delete(ws.Id));
        Assert.True(File.Exists(ZipOf(ws)));
        PackageSummary seen = second.List().Single(p => p.Id == ws.Id);
        Assert.Contains(seen.Problems, p => p.StartsWith("locked:", StringComparison.Ordinal));

        // The first process lets go: the next one opens normally.
        ws.Packages.Dispose();
        using PackageStore third = ws.NewStore();
        PackageSession writable = third.Open(ws.Id).Session!;
        Assert.False(writable.ReadOnly);
        writable.Workspace.SavePrompt("p", "x");
    }

    [Fact]
    public async Task The_lock_of_a_dead_process_is_ignored_and_replaced_and_one_of_another_host_is_respected()
    {
        await using TestWorkspace ws = new();
        ws.Packages.Dispose();
        string lockFile = PackageLock.PathFor(ZipOf(ws));

        File.WriteAllText(lockFile, JsonSerializer.Serialize(new { owner = "999999:1", host = Environment.MachineName, instance = "gone" }));
        using (PackageStore second = ws.NewStore())
        {
            Assert.False(second.Open(ws.Id).Session!.ReadOnly);
            Assert.Contains(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), File.ReadAllText(lockFile));
        }

        File.WriteAllText(lockFile, JsonSerializer.Serialize(new { owner = "999999:1", host = "SOME-OTHER-HOST", instance = "far" }));
        using PackageStore third = ws.NewStore();
        PackageSession respected = third.Open(ws.Id).Session!;
        Assert.True(respected.ReadOnly);
        Assert.Contains("SOME-OTHER-HOST", respected.LockedBy);
        File.WriteAllText(lockFile, "{ broken");
        using PackageStore fourth = ws.NewStore();
        Assert.False(fourth.Open(ws.Id).Session!.ReadOnly);
    }

    // ── The listing ──────────────────────────────────────────────────────────

    [Fact]
    public async Task The_listing_reports_secrets_and_the_open_state_and_the_index_is_rebuilt_from_the_zips()
    {
        await using TestWorkspace ws = new();
        ws.Environment.Save(new JsonObject
        {
            ["Providers"] = new JsonObject { ["P"] = new JsonObject { ["BaseUrl"] = "http://localhost:1", ["ApiKey"] = "sk-literal-key" } },
            ["Profiles"] = new JsonObject()
        });
        PackageSummary other = ws.Packages.Create("other", "A description");

        PackageSummary main = ws.Packages.List().Single(p => p.Name == "main");
        Assert.False(main.HasSecrets); // not saved yet
        ws.Packages.Save(ws.Main);

        IReadOnlyList<PackageSummary> list = ws.Packages.List();
        Assert.True(list.Single(p => p.Name == "main").HasSecrets);
        Assert.True(list.Single(p => p.Name == "main").Open);
        Assert.False(list.Single(p => p.Name == "other").Open);
        Assert.False(list.Single(p => p.Name == "other").HasSecrets);
        Assert.Equal("A description", list.Single(p => p.Name == "other").Description);
        Assert.DoesNotContain("sk-literal-key", File.ReadAllText(ws.Packages.IndexPath));
        Assert.Contains(other.Id!, File.ReadAllText(ws.Packages.IndexPath));

        File.Delete(ws.Packages.IndexPath);
        using PackageStore rebuilt = ws.NewStore();
        Assert.Equal(["main", "other"], rebuilt.List().Select(p => p.Name));
        Assert.Contains(other.Id!, File.ReadAllText(ws.Packages.IndexPath));
    }

    [Fact]
    public async Task Creating_with_an_existing_name_or_an_invalid_one_is_refused_and_a_config_can_seed_the_package()
    {
        await using TestWorkspace ws = new();

        Assert.Throws<PackageNameConflictException>(() => ws.Packages.Create("main"));
        Assert.Throws<InvalidWorkspaceNameException>(() => ws.Packages.Create("../escape"));
        Assert.Throws<InvalidWorkspaceNameException>(() => ws.Packages.Create("con"));

        JsonObject config = new()
        {
            ["DefaultProfile"] = "default",
            ["Providers"] = new JsonObject { ["P"] = new JsonObject { ["BaseUrl"] = "http://localhost:1", ["ApiKey"] = "${K}" } },
            ["Profiles"] = new JsonObject { ["default"] = new JsonObject { ["Provider"] = "P", ["Model"] = "m" } }
        };
        PackageSummary seeded = ws.Packages.Create("seeded", config: config);
        Assert.Equal("${K}", JsonNode.Parse(ws.Packages.ReadSaved(seeded.Id!).TryGetText("config.json")!)!["Providers"]!["P"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("name: seeded\nsteps: []\n", ws.Packages.ReadSaved(seeded.Id!).TryGetText("workflow.yaml"));
    }
}
