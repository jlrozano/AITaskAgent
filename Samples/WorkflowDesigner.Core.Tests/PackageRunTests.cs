using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// Runs of packages (specification §4.3, §4.5, §9.1; cases 10, 11 and 12 at the Core level): which copy runs, where relative
/// storage goes, what a resume reads from the snapshot and from the package, and the extraction folders that must not stay.
/// </summary>
public sealed class PackageRunTests
{
    private const string AskYaml = """
        name: ask
        steps:
          - id: ask
            type: SuspendStep
            message: "Name?"
            outputSchema: Approval
          - id: done
            type: ScriptStep
            script: |
              return { got: input, version: 1 };
        """;

    private const string ApprovalV1 = """{ "type": "object", "properties": { "approved": { "type": "boolean" } }, "required": ["approved"] }""";

    private const string AskLlmYaml = """
        name: ask-llm
        steps:
          - id: ask
            type: SuspendStep
            message: "Approve?"
            outputSchema: Approval
          - id: say
            type: LlmStep
            systemPrompt: sys
            userPrompt: "hello"
        """;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private static string[] RunFolders(TestWorkspace ws) => Directory.GetDirectories(ws.Packages.WorkDirectory, "run-*");

    private static void UseFileContexts(PackageSession package)
    {
        JsonObject config = package.Config.Read();
        config["Storage"] = JsonNode.Parse("""{ "Context": { "Type": "file", "Directory": "contexts" } }""");
        package.Config.Save(config);
    }

    private static async Task<string> SuspendAsync(TestWorkspace ws, RunRequest request)
    {
        string runId = await ws.Runs.StartAsync(request);
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(Wait);
        Assert.Equal(RunStatuses.Suspended, info.Status);
        return runId;
    }

    // ── Which copy runs ──────────────────────────────────────────────────────

    [Fact]
    public async Task A_working_run_sees_the_unsaved_edits_and_a_saved_run_the_zip()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow("name: v\nsteps:\n  - { id: s, type: ScriptStep, script: \"return 1;\" }\n");
        ws.Save();
        ws.Store.SaveWorkflow("name: v\nsteps:\n  - { id: s, type: ScriptStep, script: \"return 2;\" }\n");

        RunInfo working = await ws.Runs.WaitAsync(await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id })).WaitAsync(Wait);
        RunInfo saved = await ws.Runs.WaitAsync(await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Source = PackageSource.Saved })).WaitAsync(Wait);

        Assert.Equal(2, working.Result!.GetValue<int>());
        Assert.Equal(1, saved.Result!.GetValue<int>());
        Assert.Equal(ws.Id, saved.PackageId);
        Assert.Equal("main", saved.Workflow);
        Assert.Empty(RunFolders(ws));
    }

    [Fact]
    public async Task A_working_run_needs_an_open_package_and_exactly_one_package_is_named()
    {
        await using TestWorkspace ws = new();
        PackageSummary closed = ws.Packages.Create("closed");

        await Assert.ThrowsAsync<PackageNotOpenException>(() => ws.Runs.StartAsync(new RunRequest { PackageId = closed.Id }));
        await Assert.ThrowsAsync<PackageNotFoundException>(() => ws.Runs.StartAsync(new RunRequest { PackageId = new string('0', 32), Source = PackageSource.Saved }));
        await Assert.ThrowsAsync<ArgumentException>(() => ws.Runs.StartAsync(new RunRequest()));
        await Assert.ThrowsAsync<ArgumentException>(() => ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, PackageFile = "x.zip" }));
        Assert.Empty(ws.Runs.ListRuns());
        Assert.Empty(RunFolders(ws));
    }

    [Fact]
    public async Task A_document_replaces_the_workflow_but_not_the_schemas_prompts_or_configuration_of_the_package()
    {
        await using TestWorkspace ws = new(respond: _ => "ok");
        ws.UseScriptedEnvironment();
        ws.Store.SavePrompt("sys", "SYSTEM");
        WorkflowDocument document = new()
        {
            Name = "doc",
            Steps = [new StepNode { Id = "s", Type = "LlmStep", Properties = new JsonObject { ["systemPrompt"] = "sys", ["userPrompt"] = "hi" } }]
        };

        RunInfo info = await ws.Runs.WaitAsync(await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = document })).WaitAsync(Wait);

        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal("SYSTEM", ws.Llm.Requests.Single().System);
    }

    // ── Case 10: storage relative to the package's data ──────────────────────

    [Fact]
    public async Task A_relative_storage_directory_goes_under_the_data_folder_of_the_package_for_every_way_to_run_it()
    {
        await using TestWorkspace ws = new();
        UseFileContexts(ws.Main);
        await ws.Store.SaveSchemaAsync("Approval", ApprovalV1);
        ws.Store.SaveWorkflow(AskYaml);
        ws.Save();
        string zip = Path.Combine(ws.Packages.WorkflowsDirectory, "main.zip");

        string byId = await SuspendAsync(ws, new RunRequest { PackageId = ws.Id, Source = PackageSource.Saved });
        string byFile = await SuspendAsync(ws, new RunRequest { PackageFile = zip });

        string[] contexts = Directory.GetFiles(ws.PackageData("contexts"), "ctx-*.json");
        Assert.Equal(2, contexts.Length);
        Assert.StartsWith(Path.Combine(ws.Options.ResolveDataDirectory(), "packages", ws.Id), contexts[0]);
        Assert.False(Directory.Exists(Path.Combine(ws.Root, "contexts")));
        Assert.All(ws.Runs.ListSuspended(), s => Assert.True(s.Resumable));
        Assert.Empty(RunFolders(ws));

        string resumed = await ws.Runs.ResumeAsync(byFile, JsonNode.Parse("""{ "approved": true }"""));
        Assert.Equal(RunStatuses.Completed, (await ws.Runs.WaitAsync(resumed).WaitAsync(Wait)).Status);
        Assert.Equal(byId, Assert.Single(ws.Runs.ListSuspended()).RunId);
    }

    // ── Case 11: a resume reads the snapshot, plus the package's current configuration ──

    [Fact]
    public async Task A_resume_uses_the_snapshot_schema_and_prompt_and_the_current_configuration_of_the_package()
    {
        Environment.SetEnvironmentVariable("WFD_TEST_KEY_A", "key-a");
        Environment.SetEnvironmentVariable("WFD_TEST_KEY_B", "key-b");
        await using TestWorkspace ws = new(respond: _ => "answered");
        ws.UseScriptedEnvironment();
        JsonObject config = ws.Environment.Read();
        config["Providers"]!["Fake"]!["ApiKey"] = "${WFD_TEST_KEY_A}";
        config["Storage"] = JsonNode.Parse("""{ "Context": { "Type": "file", "Directory": "contexts" } }""");
        ws.Environment.Save(config);
        await ws.Store.SaveSchemaAsync("Approval", ApprovalV1);
        ws.Store.SavePrompt("sys", "SYS-1");
        ws.Store.SaveWorkflow(AskLlmYaml);
        ws.Save();

        string runId = await SuspendAsync(ws, new RunRequest { PackageId = ws.Id, Source = PackageSource.Saved });
        Assert.True(File.Exists(ws.DataPath("runs", "suspended", runId + ".package.zip")));
        PackageContents snapshot = PackageArchive.Read(ws.DataPath("runs", "suspended", runId + ".package.zip"), ws.Reader);
        Assert.Equal("SYS-1", snapshot.TryGetText("prompts/sys.md"));
        Assert.Equal(ws.Id, snapshot.Manifest.Id);

        // The package moves on: another prompt, a stricter schema, and a corrected key.
        ws.Store.SavePrompt("sys", "SYS-2");
        await ws.Store.SaveSchemaAsync("Approval", """{ "type": "object", "required": ["approved", "extra"] }""");
        JsonObject fixedConfig = ws.Environment.Read();
        fixedConfig["Providers"]!["Fake"]!["ApiKey"] = "${WFD_TEST_KEY_B}";
        ws.Environment.Save(fixedConfig);
        ws.Save();

        string resumed = await ws.Runs.ResumeAsync(runId, JsonNode.Parse("""{ "approved": true }"""));
        RunInfo done = await ws.Runs.WaitAsync(resumed).WaitAsync(Wait);

        Assert.True(done.Status == RunStatuses.Completed, done.Error); // the old schema accepted a response the new one would refuse
        Assert.Equal("SYS-1", ws.Llm.Requests.Single().System);
        Assert.Equal("key-b", ws.Llm.ApiKeys.Single());
        Assert.False(File.Exists(ws.DataPath("runs", "suspended", runId + ".package.zip")));
        Assert.Empty(RunFolders(ws));
    }

    [Fact]
    public async Task A_resume_still_works_when_the_package_was_deleted_or_the_snapshot_is_missing()
    {
        await using TestWorkspace ws = new();
        UseFileContexts(ws.Main);
        await ws.Store.SaveSchemaAsync("Approval", ApprovalV1);
        ws.Store.SaveWorkflow(AskYaml);
        ws.Save();
        string first = await SuspendAsync(ws, new RunRequest { PackageId = ws.Id, Source = PackageSource.Saved });
        string second = await SuspendAsync(ws, new RunRequest { PackageId = ws.Id, Source = PackageSource.Saved });
        File.Delete(ws.DataPath("runs", "suspended", second + ".package.zip"));
        string snapshotOnly = ws.DataPath("runs", "suspended", first + ".package.zip");
        Assert.True(File.Exists(snapshotOnly));

        // Without a snapshot the package's saved schemas and prompts serve, with the record's YAML.
        string resumedSecond = await ws.Runs.ResumeAsync(second, JsonNode.Parse("""{ "approved": true }"""));
        Assert.Equal(RunStatuses.Completed, (await ws.Runs.WaitAsync(resumedSecond).WaitAsync(Wait)).Status);

        // Without the package the snapshot serves.
        Assert.True(ws.Packages.Delete(ws.Id));
        SuspendedRunDto listed = Assert.Single(ws.Runs.ListSuspended());
        Assert.True(listed.PackageMissing);
        Assert.Equal("main", listed.PackageName);
        string resumedFirst = await ws.Runs.ResumeAsync(first, JsonNode.Parse("""{ "approved": true }"""));
        RunInfo done = await ws.Runs.WaitAsync(resumedFirst).WaitAsync(Wait);
        Assert.True(done.Status == RunStatuses.Completed, done.Error);
        Assert.Equal(1, done.Result!["version"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_record_of_the_old_format_without_a_package_cannot_be_resumed_until_it_is_migrated()
    {
        await using TestWorkspace ws = new();
        UseFileContexts(ws.Main);
        await ws.Store.SaveSchemaAsync("Approval", ApprovalV1);
        ws.Store.SaveWorkflow(AskYaml);
        ws.Save();
        string runId = await SuspendAsync(ws, new RunRequest { PackageId = ws.Id, Source = PackageSource.Saved });
        string record = ws.DataPath("runs", "suspended", runId + ".json");
        JsonObject json = JsonNode.Parse(File.ReadAllText(record))!.AsObject();
        json.Remove("packageId");
        json["version"] = 1;
        File.WriteAllText(record, json.ToJsonString());

        Assert.False(Assert.Single(ws.Runs.ListSuspended()).Resumable);
        SuspendedRunConflictException ex = await Assert.ThrowsAsync<SuspendedRunConflictException>(() => ws.Runs.ResumeAsync(runId, JsonNode.Parse("""{ "approved": true }""")));
        Assert.Contains("migration", ex.Message);
        Assert.Empty(RunFolders(ws));
    }

    // ── Case 12 at the Core: the extraction never stays ──────────────────────

    private static string SaveAs(TestWorkspace ws, string name, string yaml, bool fileContexts = false)
    {
        PackageSession package = ws.NewPackage(name);
        if (fileContexts)
        {
            UseFileContexts(package);
        }

        package.Workspace.SaveWorkflow(yaml);
        ws.Packages.Save(package);
        ws.Packages.Close(package);
        return Path.Combine(ws.Packages.WorkflowsDirectory, name + ".zip");
    }

    [Fact]
    public async Task The_extraction_of_a_zip_run_is_deleted_after_success_failure_and_suspension()
    {
        await using TestWorkspace ws = new();
        string ok = SaveAs(ws, "ok", "name: ok\nsteps:\n  - { id: s, type: ScriptStep, script: \"return 1;\" }\n");
        string failing = SaveAs(ws, "failing", "name: f\nsteps:\n  - { id: s, type: ScriptStep, script: \"throw new Error('kaput');\" }\n");
        string asking = SaveAs(ws, "asking", "name: a\nsteps:\n  - { id: ask, type: SuspendStep, message: \"?\" }\n", fileContexts: true);

        RunInfo success = await ws.Runs.WaitAsync(await ws.Runs.StartAsync(new RunRequest { PackageFile = ok })).WaitAsync(Wait);
        Assert.Equal(RunStatuses.Completed, success.Status);
        Assert.Empty(RunFolders(ws));

        RunInfo failed = await ws.Runs.WaitAsync(await ws.Runs.StartAsync(new RunRequest { PackageFile = failing })).WaitAsync(Wait);
        Assert.Equal(RunStatuses.Failed, failed.Status);
        Assert.Empty(RunFolders(ws));

        RunInfo suspended = await ws.Runs.WaitAsync(await ws.Runs.StartAsync(new RunRequest { PackageFile = asking })).WaitAsync(Wait);
        Assert.Equal(RunStatuses.Suspended, suspended.Status);
        Assert.Empty(RunFolders(ws));
        Assert.True(File.Exists(ws.DataPath("runs", "suspended", suspended.RunId + ".package.zip")));

        // A zip that is not a package never leaves a folder either.
        string hostile = Path.Combine(ws.Root, "hostile.zip");
        File.WriteAllBytes(hostile, Zips.ValidPlus(("../../evil", Zips.Text("x"), 0)));
        await Assert.ThrowsAsync<InvalidPackageException>(() => ws.Runs.StartAsync(new RunRequest { PackageFile = hostile }));
        // And a workflow that does not compile.
        string broken = SaveAs(ws, "broken", "name: b\nsteps:\n  - { id: s, type: ScriptStep, script: \"return 1;\", bogus: true }\n");
        await Assert.ThrowsAsync<WorkflowValidationException>(() => ws.Runs.StartAsync(new RunRequest { PackageFile = broken }));
        Assert.Empty(RunFolders(ws));
        Assert.DoesNotContain(ws.Runs.ListRuns(), r => r.Status == RunStatuses.Running);
    }

    [Fact]
    public async Task The_extraction_of_a_zip_run_is_deleted_after_a_cancellation()
    {
        await using TestWorkspace ws = new();
        string endless = SaveAs(ws, "endless", "name: e\nsteps:\n  - { id: spin, type: ScriptStep, script: \"while (true) {}\", timeoutMs: 60000 }\n");

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageFile = endless });
        Assert.Single(RunFolders(ws)); // it exists while the run does
        RunEventLog log = ws.Runs.GetEvents(runId)!;
        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (!log.Snapshot().Any(e => e.Type == RunEventTypes.StepStarted) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(ws.Runs.Cancel(runId));
        Assert.Equal(RunStatuses.Cancelled, (await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(30))).Status);

        Assert.Empty(RunFolders(ws));
    }

    [Fact]
    public async Task The_extraction_of_a_zip_run_is_deleted_after_a_timeout()
    {
        await using TestWorkspace ws = new(configure: o => o.RunTimeout = TimeSpan.FromSeconds(2));
        string endless = SaveAs(ws, "endless", "name: e\nsteps:\n  - { id: spin, type: ScriptStep, script: \"while (true) {}\", timeoutMs: 60000 }\n");

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageFile = endless });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(40));

        Assert.True(info.Status is RunStatuses.Failed or RunStatuses.Cancelled, info.Status);
        Assert.Empty(RunFolders(ws));
    }

    [Fact]
    public async Task Stale_run_folders_are_swept_when_a_store_starts()
    {
        await using TestWorkspace ws = new();
        string stale = Path.Combine(ws.Packages.WorkDirectory, "run-" + new string('a', 32));
        string fresh = Path.Combine(ws.Packages.WorkDirectory, "run-" + new string('b', 32));
        Directory.CreateDirectory(stale);
        Directory.CreateDirectory(fresh);
        Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-2));

        using PackageStore another = ws.NewStore();

        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(fresh));
    }

    // ── A folder given by the host ───────────────────────────────────────────

    [Fact]
    public async Task A_source_folder_runs_as_it_is_and_is_left_in_place()
    {
        await using TestWorkspace ws = new();
        PackageContents contents = Zips.Contents("folder");
        contents.SetText("workflow.yaml", "name: f\nsteps:\n  - { id: s, type: ScriptStep, script: \"return 7;\" }\n");
        string folder = Path.Combine(ws.Root, "source");
        PackageArchive.ExtractTo(contents, folder);

        RunInfo info = await ws.Runs.WaitAsync(await ws.Runs.StartAsync(new RunRequest { PackageDirectory = folder })).WaitAsync(Wait);

        Assert.Equal(7, info.Result!.GetValue<int>());
        Assert.Equal(contents.Manifest.Id, info.PackageId);
        Assert.True(File.Exists(Path.Combine(folder, "workflow.yaml")));
        Assert.False(Directory.Exists(Path.Combine(folder, "schemas")), "the user's folder is left exactly as it was");
        Assert.False(Directory.Exists(Path.Combine(folder, "prompts")));
        Assert.Empty(RunFolders(ws));
        await Assert.ThrowsAsync<InvalidPackageException>(() => ws.Runs.StartAsync(new RunRequest { PackageDirectory = ws.Root }));
    }

    // ── Cheap purge of suspended records ─────────────────────────────────────

    [Fact]
    public async Task Purging_deletes_old_suspended_runs_with_their_snapshot_and_stored_context()
    {
        await using TestWorkspace ws = new();
        UseFileContexts(ws.Main);
        await ws.Store.SaveSchemaAsync("Approval", ApprovalV1);
        ws.Store.SaveWorkflow(AskYaml);
        ws.Save();
        string runId = await SuspendAsync(ws, new RunRequest { PackageId = ws.Id, Source = PackageSource.Saved });
        Assert.Equal(0, ws.Runs.PurgeSuspended(TimeSpan.FromHours(1)));
        Assert.Single(ws.Runs.ListSuspended());

        Assert.Equal(1, ws.Runs.PurgeSuspended(TimeSpan.Zero));

        Assert.Empty(ws.Runs.ListSuspended());
        Assert.False(File.Exists(ws.DataPath("runs", "suspended", runId + ".json")));
        Assert.False(File.Exists(ws.DataPath("runs", "suspended", runId + ".package.zip")));
        Assert.Empty(Directory.GetFiles(ws.PackageData("contexts"), "ctx-*.json"));
    }

    [Fact]
    public async Task The_retention_option_purges_when_the_manager_starts()
    {
        await using TestWorkspace ws = new();
        UseFileContexts(ws.Main);
        await ws.Store.SaveSchemaAsync("Approval", ApprovalV1);
        ws.Store.SaveWorkflow(AskYaml);
        ws.Save();
        await SuspendAsync(ws, new RunRequest { PackageId = ws.Id, Source = PackageSource.Saved });

        await using ServiceProvider restarted = new ServiceCollection()
            .AddSingleton(ws.Protector)
            .AddWorkflowDesigner(new WorkflowDesignerOptions { Workspace = ws.Root, SuspendedRunRetention = TimeSpan.Zero })
            .BuildServiceProvider();

        Assert.Empty(restarted.GetRequiredService<RunManager>().ListSuspended());
    }
}
