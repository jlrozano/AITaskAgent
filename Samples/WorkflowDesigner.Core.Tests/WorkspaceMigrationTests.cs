using System.Security.Cryptography;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Sessions;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary>The migration of the old flat workspace to packages (specification §11, case 19).</summary>
public sealed class WorkspaceMigrationTests
{
    private static void CopySample(string root)
    {
        // The repository example is now packages (workspace-src/ + zips); the flat layout is rebuilt from the sources.
        ExampleSources.CopyFlat(root);
    }

    /// <summary>One hash of every file under the workspace (relative names and bytes), ignoring working copies and locks.</summary>
    private static string Fingerprint(string root)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.StartsWith("data/work/", StringComparison.Ordinal) || relative.EndsWith(".lock", StringComparison.Ordinal))
            {
                continue;
            }

            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(relative));
            hash.AppendData(File.ReadAllBytes(file));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // ── Case 19 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_sample_workspace_becomes_valid_packages_a_default_configuration_and_a_legacy_folder_and_a_second_run_changes_nothing()
    {
        await using TestWorkspace ws = new();
        CopySample(ws.Root);

        MigrationReport report = ws.Migration.Run();

        Assert.True(report.Needed);
        Assert.False(report.DryRun);
        Assert.Empty(report.Errors);
        Assert.Equal(["advanced-story", "ask-and-continue"], report.Packages.Select(p => p.Name));
        Assert.All(report.Packages, p => Assert.True(p.Created && p.MissingSchemas.Count == 0));
        Assert.Contains("UserIntention", report.Packages[0].Schemas);
        Assert.Contains("classify_system", report.Packages[0].Prompts);
        Assert.Contains("Approval", report.Packages[1].Schemas);
        Assert.Equal(Path.Combine("library", "configs", "default.zip"), report.ConfigLibrary);
        Assert.NotNull(report.LegacyDirectory);

        string workflows = ws.Packages.WorkflowsDirectory;
        Assert.Equal(["advanced-story.zip", "ask-and-continue.zip", "main.zip"], Directory.GetFiles(workflows, "*.zip").Select(Path.GetFileName).Order());
        string legacy = Path.Combine(ws.Root, report.LegacyDirectory!);
        Assert.True(File.Exists(Path.Combine(legacy, "environment.json")));
        Assert.True(File.Exists(Path.Combine(legacy, "workflows", "advanced-story.yaml")));
        Assert.True(File.Exists(Path.Combine(legacy, "workflows", "advanced-story.layout.json")));
        Assert.True(Directory.Exists(Path.Combine(legacy, "schemas")));
        Assert.True(Directory.Exists(Path.Combine(legacy, "prompts")));
        Assert.False(File.Exists(Path.Combine(ws.Root, "environment.json")));
        Assert.False(Directory.Exists(Path.Combine(ws.Root, "schemas")));

        PackageContents library = PackageArchive.Read(Path.Combine(ws.Root, "library", "configs", "default.zip"));
        Assert.Equal(PackageFormat.KindConfig, library.Manifest.Kind);
        Assert.Equal(File.ReadAllText(Path.Combine(legacy, "environment.json")), library.TryGetText("config.json"));

        PackageContents story = PackageArchive.Read(Path.Combine(workflows, "advanced-story.zip"), ws.Reader);
        Assert.Equal(PackageFormat.KindWorkflow, story.Manifest.Kind);
        Assert.True(story.Has("layout.json"));
        Assert.Equal(File.ReadAllText(Path.Combine(legacy, "workflows", "advanced-story.yaml")), story.TryGetText("workflow.yaml"));
        Assert.Equal(File.ReadAllText(Path.Combine(legacy, "environment.json")), story.TryGetText("config.json"));

        string before = Fingerprint(ws.Root);
        MigrationReport again = ws.Migration.Run();
        Assert.False(again.Needed);
        Assert.Empty(again.Packages);
        Assert.Equal(before, Fingerprint(ws.Root));

        foreach (PackageSummary package in ws.Packages.List().Where(p => p.Name != "main"))
        {
            PackageSession session = ws.Packages.Open(package.Id!).Session!;
            ValidationResult result = await ws.Validator.ValidatePackageAsync(session);
            Assert.True(result.Ok, package.Name + ": " + string.Join(" | ", result.Errors.Select(e => e.Message)));
            Assert.Empty(result.Warnings);
            ws.Packages.Close(session);
        }
    }

    [Fact]
    public async Task A_dry_run_reports_what_would_happen_and_writes_nothing()
    {
        await using TestWorkspace ws = new();
        CopySample(ws.Root);
        string before = Fingerprint(ws.Root);

        MigrationReport dry = ws.Migration.Run(dryRun: true);

        Assert.True(dry.DryRun);
        Assert.True(dry.Needed);
        Assert.Equal(["advanced-story", "ask-and-continue"], dry.Packages.Select(p => p.Name));
        Assert.Equal(before, Fingerprint(ws.Root));
        Assert.True(ws.Migration.IsLegacy());
        Assert.False(Directory.Exists(Path.Combine(ws.Root, "legacy")));

        MigrationReport real = ws.Migration.Run();

        Assert.Equal(["advanced-story", "ask-and-continue"], real.Packages.Select(p => p.Name));
        Assert.False(ws.Migration.IsLegacy());
    }

    [Fact]
    public async Task A_workspace_with_nothing_old_needs_no_migration()
    {
        await using TestWorkspace ws = new();
        string before = Fingerprint(ws.Root);

        MigrationReport report = ws.Migration.Run();

        Assert.False(report.Needed);
        Assert.False(ws.Migration.IsLegacy());
        Assert.Equal(before, Fingerprint(ws.Root));
    }

    // ── Sessions, suspended runs, secrets and storage ────────────────────────

    private static string FlatWorkspace(string root, string runId)
    {
        Directory.CreateDirectory(Path.Combine(root, "workflows"));
        Directory.CreateDirectory(Path.Combine(root, "sessions"));
        Directory.CreateDirectory(Path.Combine(root, "runs", "suspended"));
        Directory.CreateDirectory(Path.Combine(root, "ctx"));
        Directory.CreateDirectory(Path.Combine(root, "prompts"));
        File.WriteAllText(Path.Combine(root, "ctx", "ctx-1.json"), "{ }");
        File.WriteAllText(Path.Combine(root, "prompts", "sys.md"), "SYSTEM");
        File.WriteAllText(Path.Combine(root, "prompts", "unused.md"), "never referenced");
        File.WriteAllText(Path.Combine(root, "environment.json"), """
            {
              "DefaultProfile": "default",
              "Providers": { "P": { "ServiceType": "openai", "BaseUrl": "http://localhost:1", "ApiKey": "enc:v1:AAAA" } },
              "Profiles": { "default": { "Provider": "P", "Model": "m" } },
              "Storage": { "Context": { "Type": "file", "Directory": "ctx" } }
            }
            """);
        File.WriteAllText(Path.Combine(root, "workflows", "flow.yaml"), """
            name: flow
            steps:
              - id: say
                type: LlmStep
                systemPrompt: sys
                userPrompt: "inline text, not a prompt file"
                outputSchema: Gone
            """);
        File.WriteAllText(Path.Combine(root, "workflows", "flow.layout.json"), """{ "version": 1, "positions": { "say": { "x": 1, "y": 2 } }, "collapsed": [] }""");
        string session = """
            { "version": 1, "autoTitle": true, "owners": {},
              "session": { "id": "SESSION", "workflow": "WORKFLOW", "title": "t", "conversationId": "sess-SESSION",
                           "memory": {}, "createdAt": "2026-10-18T10:00:00+00:00", "updatedAt": "2026-10-18T10:00:00+00:00", "items": [] } }
            """;
        File.WriteAllText(Path.Combine(root, "sessions", "abc.json"), session.Replace("SESSION", "abc").Replace("WORKFLOW", "flow"));
        File.WriteAllText(Path.Combine(root, "sessions", "ghost.json"), session.Replace("SESSION", "ghost").Replace("WORKFLOW", "vanished"));
        File.WriteAllText(Path.Combine(root, "runs", "suspended", runId + ".json"), $$"""
            { "version": 1, "runId": "{{runId}}", "workflow": "flow", "yaml": "name: flow\nsteps: []\n",
              "suspension": { "stepId": "ask", "stepPath": "ask", "marker": "m" },
              "startedAt": "2026-10-18T10:00:00+00:00", "suspendedAt": "2026-10-18T10:00:01+00:00",
              "correlationId": "c1", "contextStorage": "file", "contextDirectory": {{System.Text.Json.JsonSerializer.Serialize(Path.Combine(root, "ctx"))}} }
            """);
        return runId;
    }

    [Fact]
    public async Task Sessions_and_suspended_runs_get_the_package_id_secrets_are_copied_and_relative_storage_follows()
    {
        await using TestWorkspace ws = new();
        string runId = FlatWorkspace(ws.Root, new string('c', 32));

        MigrationReport report = ws.Migration.Run();

        Assert.Empty(report.Errors);
        MigratedPackage flow = Assert.Single(report.Packages);
        Assert.Equal(["Gone"], flow.MissingSchemas);
        Assert.Equal(["sys"], flow.Prompts);
        Assert.Contains(report.Warnings, w => w.Contains("Gone", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, w => w.Contains("ghost", StringComparison.Ordinal) || w.Contains("vanished", StringComparison.Ordinal));
        Assert.True(report.EncryptedKeysPending);
        Assert.Equal(2, report.Sessions);
        Assert.Equal(1, report.SuspendedRuns);

        PackageContents contents = ws.Packages.ReadSaved(flow.Id!);
        Assert.Contains("enc:v1:AAAA", contents.TryGetText("config.json"));
        Assert.False(contents.Has("prompts/unused.md"));
        Assert.True(ws.Packages.List().Single(p => p.Name == "flow").HasSecrets);

        // Sessions: the one of an existing workflow is linked, the other is an orphan.
        SessionDto linked = ws.Sessions.Get("abc");
        Assert.Equal(flow.Id, linked.PackageId);
        Assert.Null(linked.Orphaned == true ? "orphan" : null);
        Assert.True(ws.Sessions.Get("ghost").Orphaned);
        Assert.Null(ws.Sessions.Get("ghost").PackageId);
        Assert.True(File.Exists(ws.DataPath("sessions", "abc.json")));
        Assert.False(File.Exists(Path.Combine(ws.Root, "sessions", "abc.json")));

        // Suspended runs: linked to the package, moved to the data folder.
        SuspendedRunDto suspended = Assert.Single(ws.Runs.ListSuspended());
        Assert.Equal(runId, suspended.RunId);
        Assert.Equal(flow.Id, suspended.PackageId);
        Assert.Equal("flow", suspended.PackageName);
        Assert.False(File.Exists(Path.Combine(ws.Root, "runs", "suspended", runId + ".json")));
        string legacy = Path.Combine(ws.Root, report.LegacyDirectory!);
        Assert.True(File.Exists(Path.Combine(legacy, "sessions", "abc.json")));
        Assert.True(File.Exists(Path.Combine(legacy, "runs", "suspended", runId + ".json")));

        // The relative storage folder now lives in the package's data folder (copied; the original stays).
        Assert.True(File.Exists(ws.PackageData(Path.Combine("ctx", "ctx-1.json"), flow.Id)));
        Assert.True(File.Exists(Path.Combine(ws.Root, "ctx", "ctx-1.json")));
        Assert.Contains(report.Warnings, w => w.Contains("ctx", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_workflow_that_cannot_be_read_stops_the_second_half_and_a_rerun_after_fixing_it_finishes()
    {
        await using TestWorkspace ws = new();
        string runId = FlatWorkspace(ws.Root, new string('d', 32));
        File.WriteAllText(Path.Combine(ws.Root, "workflows", "broken.yaml"), "name: broken\nsteps:\n  - just text\n");

        MigrationReport first = ws.Migration.Run();

        Assert.Equal("flow", Assert.Single(first.Packages).Name);
        Assert.Contains("broken", Assert.Single(first.Errors));
        Assert.True(File.Exists(Path.Combine(ws.Packages.WorkflowsDirectory, "flow.zip")));
        Assert.False(File.Exists(Path.Combine(ws.Packages.WorkflowsDirectory, "broken.zip")));
        // The pieces that need every workflow are left for the rerun.
        Assert.True(File.Exists(Path.Combine(ws.Root, "environment.json")));
        Assert.True(File.Exists(Path.Combine(ws.Root, "sessions", "abc.json")));
        Assert.True(File.Exists(Path.Combine(ws.Root, "runs", "suspended", runId + ".json")));
        Assert.True(File.Exists(Path.Combine(ws.Root, "workflows", "broken.yaml")));
        Assert.False(File.Exists(Path.Combine(ws.Root, "workflows", "flow.yaml")));
        Assert.Null(first.LegacyDirectory);

        File.WriteAllText(Path.Combine(ws.Root, "workflows", "broken.yaml"), "name: broken\nsteps: []\n");
        MigrationReport second = ws.Migration.Run();

        Assert.Empty(second.Errors);
        Assert.Contains(second.Packages, p => p.Name == "broken" && p.Created);
        Assert.Equal("broken", Assert.Single(second.Packages).Name); // flow was converted by the first run
        Assert.False(File.Exists(Path.Combine(ws.Root, "environment.json")));
        Assert.True(File.Exists(ws.DataPath("sessions", "abc.json")));
        Assert.Equal(ws.Packages.List().Single(p => p.Name == "flow").Id, ws.Sessions.Get("abc").PackageId);
        Assert.False(ws.Migration.Run().Needed);
    }

    [Fact]
    public async Task An_environment_that_is_not_json_blocks_the_whole_migration_and_touches_nothing()
    {
        await using TestWorkspace ws = new();
        FlatWorkspace(ws.Root, new string('e', 32));
        File.WriteAllText(Path.Combine(ws.Root, "environment.json"), "{ not json");
        string before = Fingerprint(ws.Root);

        MigrationReport report = ws.Migration.Run();

        Assert.Contains("environment.json", Assert.Single(report.Errors));
        Assert.Empty(report.Packages);
        Assert.Equal(before, Fingerprint(ws.Root));
    }
}
