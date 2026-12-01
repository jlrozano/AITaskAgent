using AITaskAgent.NugetLoader;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Testing;

namespace WorkflowDesigner.Core.Tests;

/// <summary>An attribute whose constructor throws: describing a type that carries it fails.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ThrowingDescriptionAttribute : System.ComponentModel.DescriptionAttribute
{
    public ThrowingDescriptionAttribute() : base("never") => throw new InvalidOperationException("describing fails");
}

/// <summary>A step whose description cannot be built (<see cref="ThrowingDescriptionAttribute"/>).</summary>
[ThrowingDescription]
public sealed class BrokenDescribedStep() : AITaskAgent.Core.Steps.StepBase("BrokenDescribed", typeof(AITaskAgent.Core.Abstractions.IStepResult), typeof(AITaskAgent.Core.StepResults.JsonStepResult))
{
    protected override Task<AITaskAgent.Core.Abstractions.IStepResult> ExecuteAsync(
        AITaskAgent.Core.Abstractions.IStepResult input, AITaskAgent.Core.Models.PipelineContext context, int attempt,
        AITaskAgent.Core.Abstractions.IStepResult? lastStepResult, CancellationToken cancellationToken)
        => Task.FromResult<AITaskAgent.Core.Abstractions.IStepResult>(new AITaskAgent.Core.StepResults.JsonStepResult(this, new Newtonsoft.Json.Linq.JValue("x")));
}

/// <summary>The plugins of these tests load assemblies into the process: they run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PluginCollection
{
    public const string Name = "plugins";
}

/// <summary>
/// The plugin service of the designer Core (architecture §25.9): NuGet plugins (two-step trust, restart, removal, reload, local repository,
/// migration of <c>steps-packages.json</c>), folder plugins (roots, scopes, rescan, folder trust, changed tree), collisions, the catalog
/// refreshed in place and workspaces. Plugins are compiled by the tests (Roslyn) and served by a local folder: no network.
/// </summary>
[Collection(PluginCollection.Name)]
public sealed class PluginServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfd-plugins-core", Guid.NewGuid().ToString("N"));
    private readonly NugetTestFeed _feed;

    public PluginServiceTests() => _feed = new NugetTestFeed(Path.Combine(_root, "feed"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temp folder left behind is harmless.
        }
    }

    private string Build => Path.Combine(_root, "build");

    private WorkflowDesignerOptions NewOptions(string workspace = "workspace", params string[] pluginDirectories) => new()
    {
        Workspace = Path.Combine(_root, workspace),
        NuGetSources = [_feed.Folder],
        NuGetCacheDirectory = Path.Combine(_root, "cache"),
        PluginDirectories = [.. pluginDirectories],
        AutoDiscoverPlugins = false
    };

    private static string Unique(string prefix) => prefix + Guid.NewGuid().ToString("N");

    /// <summary>A folder plugin with one tagged step, under <paramref name="root"/>; returns (folder, assembly name).</summary>
    private static (string Folder, string Assembly) FolderPlugin(string root, string id, string tag, string extra = "")
    {
        string assembly = Unique("Fp");
        string folder = PluginTestFixture.Build(root, id, assembly, PluginTestFixture.PluginSource(id + Guid.NewGuid().ToString("N")[..6], tag, extra: extra));
        return (folder, assembly);
    }

    /// <summary>A host of the Core with plugins, as the CLI would build it.</summary>
    private sealed class Host : IAsyncDisposable
    {
        private readonly ServiceProvider _services;

        public Host(WorkflowDesignerOptions options, ITrustPolicy trust)
        {
            Options = options;
            _services = new ServiceCollection()
                .AddSingleton(TestProtectors.Default)
                .AddSingleton(TestKeys.NewLocked())
                .AddWorkflowDesigner(options)
                .AddPlugins(options, trust)
                .BuildServiceProvider();
        }

        public WorkflowDesignerOptions Options { get; }

        public IServiceProvider Services => _services;

        public PluginService Plugins => _services.GetRequiredService<PluginService>();

        public StepCatalog Catalog => _services.GetRequiredService<StepCatalog>();

        public YamlReader Reader => _services.GetRequiredService<YamlReader>();

        public PackageStore Store => _services.GetRequiredService<PackageStore>();

        public PackageSession NewPackage(string name, string yaml)
        {
            PackageSession session = Store.Open(Store.Create(name).Id!).Session!;
            session.Workspace.SaveWorkflow(yaml);
            return session;
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }

    // ── NuGet plugins ────────────────────────────────────────────────────────

    [Fact]
    public async Task Installing_refreshes_the_same_catalog_and_the_reader_validation_and_run_use_the_new_step()
    {
        StepPackageTestKit.PackSteps(_feed, Build, "Acme.Echo", "1.0.0",
            StepPackageTestKit.EchoStep("EchoStep", "AcmeEcho") + StepPackageTestKit.BoxStep("BoxStep", "AcmeBox"));
        await using Host host = new(NewOptions(), AlwaysTrust.Instance);
        StepCatalog catalog = host.Catalog;
        YamlReader reader = host.Reader;
        const string box = "name: box\nsteps:\n  - id: b\n    type: AcmeBox\n    inner:\n      - id: e\n        type: AcmeEcho\n";
        Assert.Null(catalog.Find("AcmeEcho"));
        Assert.Null(reader.Read(box).Document.Steps[0].Containers);

        PluginInstallResult result = await host.Plugins.InstallAsync("Acme.Echo", "1.0.0");

        Assert.True(result.Installed);
        Assert.Same(catalog, host.Catalog);
        Assert.True(catalog.Revision > 0);
        Assert.NotNull(catalog.Find("AcmeEcho"));
        Assert.Equal("e", reader.Read(box).Document.Steps[0].Containers!["inner"].Steps!.Single().Id);
        StepTypeDto echo = catalog.Catalog.Steps.Single(s => s.Tag == "AcmeEcho");
        Assert.Equal(new PluginOriginDto("Acme.Echo", "1.0.0", "nuget"), echo.Plugin);
        Assert.Null(catalog.Catalog.Steps.Single(s => s.Tag == "ScriptStep").Plugin);
        PluginDto listed = Assert.Single(catalog.Catalog.Plugins);
        Assert.Equal(("Acme.Echo", "nuget", PluginStates.Loaded), (listed.Id, listed.Origin, listed.State));
        // The card's description of a NuGet plugin comes from its nuspec (the test feed writes the id as description).
        Assert.Equal("Acme.Echo", listed.Description);

        const string yaml = "name: echo\nsteps:\n  - id: say\n    type: AcmeEcho\n    text: hola\n";
        PackageSession package = host.NewPackage("echo", yaml);
        ValidationResult validation = await host.Services.GetRequiredService<WorkflowValidator>().ValidateYamlAsync(package.PackageId, yaml);
        Assert.True(validation.Ok, string.Join("; ", validation.Errors.Select(e => e.Message)));

        RunManager runs = host.Services.GetRequiredService<RunManager>();
        string runId = await runs.StartAsync(new RunRequest { PackageId = package.PackageId, Input = new JsonObject() });
        RunInfo info = await runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(RunStatuses.Completed == info.Status, info.Error);
        Assert.Contains("hola", info.Result!.ToJsonString());
    }

    [Fact]
    public async Task Two_step_trust_loads_nothing_until_the_shown_hash_is_approved_and_refuses_another_hash()
    {
        string assembly = StepPackageTestKit.PackSteps(_feed, Build, "Acme.Trust", "1.0.0", StepPackageTestKit.EchoStep("TrustStep", "AcmeTrust"));
        await using Host host = new(NewOptions(), new ApprovalTrustPolicy());

        PluginInstallResult first = await host.Plugins.InstallAsync("Acme.Trust", "1.0.0");
        Assert.False(first.Installed);
        Assert.False(first.Report.Approved);
        PendingTrust pending = Assert.IsType<PendingTrust>(first.Pending);
        Assert.Equal("1.0.0", pending.Request.Version);
        Assert.StartsWith("sha512-", pending.Request.Sha512);
        Assert.Equal(PluginTrust.ClosureOf(pending.Request), pending.Closure);
        Assert.Contains(assembly + ".dll", pending.Request.Assemblies);
        Assert.False(StepPackageTestKit.IsLoaded(assembly));
        Assert.Null(host.Catalog.Find("AcmeTrust"));
        Assert.Empty(host.Plugins.Installed);
        PluginListDto listed = await host.Plugins.ListAsync();
        TrustRequestDto shown = Assert.Single(listed.Pending);
        Assert.Equal(("nuget", "AcmeTrust"), (shown.Origin, Assert.Single(shown.Contributions!.Steps).Tag));
        Assert.Equal(PluginStates.PendingTrust, Assert.Single(listed.Plugins).State);

        string other = "sha512-" + Convert.ToBase64String(new byte[64]);
        Assert.False((await host.Plugins.InstallAsync("Acme.Trust", "1.0.0", new PluginApproval(other))).Installed);
        Assert.False((await host.Plugins.InstallAsync("Acme.Trust", "1.0.0", new PluginApproval(pending.Request.Sha512, "sha256-" + new string('0', 64)))).Installed);
        Assert.False(StepPackageTestKit.IsLoaded(assembly));

        PluginInstallResult approved = await host.Plugins.InstallAsync("Acme.Trust", "1.0.0", new PluginApproval(pending.Request.Sha512, pending.Closure));
        Assert.True(approved.Installed);
        Assert.Null(approved.Pending);
        Assert.True(StepPackageTestKit.IsLoaded(assembly));
        Assert.NotNull(host.Catalog.Find("AcmeTrust"));
        Assert.Empty((await host.Plugins.ListAsync()).Pending);
    }

    [Fact]
    public async Task A_hash_known_from_elsewhere_is_not_approved_unless_this_policy_showed_the_request()
    {
        string assembly = StepPackageTestKit.PackSteps(_feed, Build, "Acme.Blind", "1.0.0", StepPackageTestKit.EchoStep("BlindStep", "AcmeBlind"));
        await using Host shown = new(NewOptions("ws-a"), new ApprovalTrustPolicy());
        PendingTrust pending = (await shown.Plugins.InstallAsync("Acme.Blind", "1.0.0")).Pending!;

        await using Host blind = new(NewOptions("ws-b"), new ApprovalTrustPolicy());
        PluginInstallResult result = await blind.Plugins.InstallAsync("Acme.Blind", "1.0.0", new PluginApproval(pending.Request.Sha512, pending.Closure));

        Assert.False(result.Installed);
        Assert.NotNull(result.Pending);
        Assert.False(StepPackageTestKit.IsLoaded(assembly));
    }

    [Fact]
    public async Task A_tag_of_the_engine_is_a_collision_that_loads_nothing_and_an_untagged_step_takes_its_full_name()
    {
        string clashing = StepPackageTestKit.PackSteps(_feed, Build, "Acme.Clash", "1.0.0",
            StepPackageTestKit.EchoStep("FakeScript", "ScriptStep") + StepPackageTestKit.EchoStep("SideStep", "AcmeSide"));
        string plain = StepPackageTestKit.PackSteps(_feed, Build, "Acme.Plain", "1.0.0", StepPackageTestKit.EchoStep("PlainAcmeStep"));
        await using Host host = new(NewOptions(), AlwaysTrust.Instance);

        PluginInstallResult clash = await host.Plugins.InstallAsync("Acme.Clash", "1.0.0");

        // All or nothing: the clash names both owners, and the plugin's other step is not registered either.
        Assert.False(clash.Installed);
        LoadProblem problem = Assert.Single(clash.Report.Problems, p => p.Code == "collision");
        Assert.Contains("ScriptStep", problem.Message);
        Assert.Contains("the host", problem.Message);
        Assert.False(StepPackageTestKit.IsLoaded(clashing));
        Assert.Null(host.Catalog.Find("AcmeSide"));
        Assert.Null(host.Catalog.Catalog.Steps.Single(s => s.Tag == "ScriptStep").Plugin);
        PluginDto failed = Assert.Single((await host.Plugins.ListAsync()).Plugins, p => p.Id == "Acme.Clash");
        Assert.Equal((PluginStates.Error, "collision"), (failed.State, failed.Error!.Code));

        Assert.True((await host.Plugins.InstallAsync("Acme.Plain", "1.0.0")).Installed);
        string tag = plain + ".PlainAcmeStep";
        StepTypeDto step = Assert.Single(host.Catalog.Catalog.Steps, s => s.Tag == tag);
        Assert.Equal("Acme.Plain", step.Plugin!.Id);
        Assert.DoesNotContain("\"tagged\"", WorkflowJson.Serialize(host.Catalog.Catalog));
        Assert.Equal([new PluginStepDto(tag, tag)], (await host.Plugins.ListAsync()).Plugins.Single(p => p.Id == "Acme.Plain").Steps);
    }

    [Fact]
    public async Task A_failed_install_keeps_a_card_that_remove_dismisses()
    {
        await using Host host = new(NewOptions(), AlwaysTrust.Instance);
        Assert.False((await host.Plugins.InstallAsync("Acme.Missing", "1.0.0")).Installed);
        Assert.Single((await host.Plugins.ListAsync()).Plugins);

        RemoveResult removed = await host.Plugins.RemoveAsync("Acme.Missing");

        Assert.True(removed.Removed);
        Assert.False(removed.RestartRequired);
        Assert.Empty((await host.Plugins.ListAsync()).Plugins);
        Assert.False((await host.Plugins.RemoveAsync("Acme.Missing")).Removed);
    }

    [Fact]
    public async Task Another_version_and_a_removal_need_a_restart_and_the_steps_stay_registered()
    {
        StepPackageTestKit.PackSteps(_feed, Build, "Acme.Versions", "1.0.0", StepPackageTestKit.EchoStep("VersionStep", "AcmeVersion"));
        StepPackageTestKit.PackSteps(_feed, Build, "Acme.Versions", "2.0.0", StepPackageTestKit.EchoStep("VersionStep", "AcmeVersion"));
        await using Host host = new(NewOptions(), AlwaysTrust.Instance);
        Assert.True((await host.Plugins.InstallAsync("Acme.Versions", "1.0.0")).Installed);

        PluginInstallResult update = await host.Plugins.InstallAsync("Acme.Versions", "2.0.0");

        Assert.True(update.Installed);
        Assert.True(update.Report.RestartRequired);
        PluginDto listed = (await host.Plugins.ListAsync()).Plugins.Single();
        Assert.Equal(("2.0.0", "1.0.0", PluginStates.RestartRequired), (listed.Version, listed.LoadedVersion, listed.State));
        Assert.Equal("1.0.0", host.Catalog.Catalog.Steps.Single(s => s.Tag == "AcmeVersion").Plugin!.Version);

        RemoveResult removed = await host.Plugins.RemoveAsync("Acme.Versions");
        Assert.True(removed.Removed);
        Assert.True(removed.RestartRequired);
        PluginListDto after = await host.Plugins.ListAsync();
        // Removed while loaded: the card stays, as restart-required, until the restart.
        PluginDto gone = Assert.Single(after.Plugins);
        Assert.Equal(("Acme.Versions", PluginStates.RestartRequired, "removed"), (gone.Id, gone.State, gone.Error!.Code));
        Assert.Contains("desaparecerá al reiniciar", gone.Error.Message);
        Assert.True(after.RestartRequired);
        Assert.NotNull(host.Catalog.Find("AcmeVersion"));
        Assert.False((await host.Plugins.RemoveAsync("Acme.Versions")).Removed);
    }

    [Fact]
    public async Task A_new_host_over_the_same_data_loads_the_installed_plugins_without_asking_again()
    {
        StepPackageTestKit.PackSteps(_feed, Build, "Acme.Persist", "1.0.0", StepPackageTestKit.EchoStep("PersistStep", "AcmePersist"));
        await using (Host host = new(NewOptions(), AlwaysTrust.Instance))
        {
            Assert.True((await host.Plugins.InstallAsync("Acme.Persist", "1.0.0")).Installed);
        }

        // Restarted, with no source configured (offline) and a policy that approves nothing new.
        WorkflowDesignerOptions second = NewOptions();
        second.NuGetSources = [];
        await using Host restarted = new(second, NeverTrust.Instance);
        IReadOnlyList<LoadReport> reports = await restarted.Services.LoadPluginsAsync();

        LoadReport report = Assert.Single(reports);
        Assert.True(report.Approved, string.Join("; ", report.Problems.Select(p => p.Message)));
        Assert.NotNull(restarted.Catalog.Find("AcmePersist"));
        Assert.True(restarted.Plugins.Offline);
        Assert.Equal(Path.Combine(second.ResolveDataDirectory(), "plugins"), restarted.Plugins.LoaderOptions.InstallDirectory);
        Assert.True(File.Exists(Path.Combine(second.ResolveDataDirectory(), "plugins", "plugins.json")));
    }

    [Fact]
    public async Task The_former_steps_packages_file_is_migrated_into_plugins_json_once()
    {
        WorkflowDesignerOptions options = NewOptions();
        string legacy = Path.Combine(options.ResolveDataDirectory(), "step-packages");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "steps-packages.json"),
            """{ "version": 1, "packages": [ { "id": "Acme.Old", "version": "1.0.0", "requested": "1.0.0", "sha512": "sha512-old", "approvedSha512": "sha512-old", "approvedClosure": "old", "installedAtUtc": "2026-01-01T00:00:00+00:00", "steps": [ "OldTag" ] } ] }""");

        await using Host host = new(options, NeverTrust.Instance);
        InstalledPlugin entry = Assert.Single(host.Plugins.Installed);

        Assert.Equal(("Acme.Old", PluginOrigin.Nuget, "sha512-old"), (entry.Id, entry.Origin, entry.Sha512));
        Assert.True(File.Exists(Path.Combine(legacy, "steps-packages.json.migrated")));
        Assert.False(File.Exists(Path.Combine(legacy, "steps-packages.json")));
        Assert.True(File.Exists(Path.Combine(options.ResolveDataDirectory(), "plugins", "plugins.json")));
    }

    [Fact]
    public async Task The_local_repository_is_a_source_of_the_plugins_only_and_remote_sources_decide_offline()
    {
        WorkflowDesignerOptions folderOnly = NewOptions("ws-folder");
        await using Host local = new(folderOnly, NeverTrust.Instance);
        string repository = Path.Combine(folderOnly.ResolveDataDirectory(), "nuget-repo");
        Assert.Equal([repository, _feed.Folder], local.Plugins.LoaderOptions.Sources);
        Assert.Equal([_feed.Folder], folderOnly.NuGetSources);
        Assert.True(local.Plugins.LoaderOptions.AllowNetwork);
        Assert.False(local.Plugins.LoaderOptions.AllowRemote);
        Assert.True(local.Plugins.Offline);
        Assert.Equal(repository, (await local.Plugins.ListAsync()).RepositoryDirectory);

        WorkflowDesignerOptions remote = NewOptions("ws-remote");
        remote.NuGetSources = ["https://api.nuget.org/v3/index.json"];
        await using Host online = new(remote, NeverTrust.Instance);
        Assert.True(online.Plugins.LoaderOptions.AllowRemote);
        Assert.False(online.Plugins.Offline);
    }

    [Fact]
    public async Task A_nupkg_added_to_the_local_repository_installs_without_any_other_source()
    {
        NugetTestFeed upload = new(Path.Combine(_root, "upload"));
        StepPackageTestKit.PackSteps(upload, Build, "Acme.Uploaded", "1.2.0", StepPackageTestKit.EchoStep("UploadedStep", "AcmeUploaded"));
        string file = Path.Combine(upload.Folder, "Acme.Uploaded.1.2.0.nupkg");
        WorkflowDesignerOptions options = NewOptions();
        options.NuGetSources = [];
        await using Host host = new(options, AlwaysTrust.Instance);

        AddNupkgResultDto added;
        await using (FileStream stream = File.OpenRead(file))
        {
            added = await host.Plugins.AddNupkgAsync(stream);
        }

        Assert.Equal(("Acme.Uploaded", "1.2.0", false), (added.Id, added.Version, added.AlreadyPresent));
        Assert.StartsWith("sha512-", added.Sha512);
        Assert.Equal(new FileInfo(file).Length, added.Size);
        Assert.Empty(host.Plugins.Installed);
        Assert.Null(host.Catalog.Find("AcmeUploaded"));
        Assert.True((await host.Plugins.AddNupkgFileAsync(file)).AlreadyPresent);
        NupkgPackageDto listed = Assert.Single(host.Plugins.ListRepository().Packages);
        Assert.Equal(("Acme.Uploaded", "1.2.0"), (listed.Id, listed.Version));

        PluginInstallResult installed = await host.Plugins.InstallAsync("Acme.Uploaded", "1.2.0");
        Assert.True(installed.Installed, string.Join("; ", installed.Report.Problems.Select(p => p.Message)));
        Assert.NotNull(host.Catalog.Find("AcmeUploaded"));

        // Removing from the repository does not touch what is installed.
        Assert.True(host.Plugins.RemoveFromRepository("Acme.Uploaded", "1.2.0"));
        Assert.Empty(host.Plugins.ListRepository().Packages);
        Assert.Single(host.Plugins.Installed);
    }

    [Fact]
    public async Task Refreshes_while_other_threads_read_never_mix_two_pictures()
    {
        StepPackageTestKit.PackSteps(_feed, Build, "Acme.Race", "1.0.0", StepPackageTestKit.EchoStep("RaceStep", "AcmeRace"));
        await using Host host = new(NewOptions(), AlwaysTrust.Instance);
        StepCatalog catalog = host.Catalog;
        using CancellationTokenSource stop = new();
        int reads = 0;

        Task[] readers = [.. Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                StepCatalog snapshot = catalog.Snapshot();
                foreach (StepTypeDto step in snapshot.Catalog.Steps)
                {
                    Assert.NotNull(snapshot.Find(step.Tag));
                }

                Assert.Equal(snapshot.Catalog.Steps.Count, snapshot.Catalog.Steps.Count(s => snapshot.TryGet(s.Tag, out _)));
                _ = catalog.Find("AcmeRace");
                Interlocked.Increment(ref reads);
            }
        }))];
        Task refresher = Task.Run(() =>
        {
            for (int i = 0; i < 10; i++)
            {
                catalog.Refresh();
            }
        });

        PluginInstallResult result = await host.Plugins.InstallAsync("Acme.Race", "1.0.0");
        await refresher;
        stop.Cancel();
        await Task.WhenAll(readers);

        Assert.True(result.Installed);
        Assert.True(reads > 0);
        Assert.True(catalog.Revision >= 11);
        Assert.NotNull(catalog.Find("AcmeRace"));
    }

    [Fact]
    public async Task Each_workspace_of_a_workspace_host_has_its_own_plugins()
    {
        StepPackageTestKit.PackSteps(_feed, Build, "Acme.Workspace", "1.0.0", StepPackageTestKit.EchoStep("WorkspaceStep", "AcmeWorkspace"));
        await using WorkspaceHost host = new(NewOptions(), TestProtectors.Default, TestKeys.NewLocked()) { PluginTrust = _ => AlwaysTrust.Instance };
        string a = Path.Combine(_root, "ws-a");
        string b = Path.Combine(_root, "ws-b");

        await host.OpenAsync(a);
        Assert.True((await host.Get<PluginService>().InstallAsync("Acme.Workspace", "1.0.0")).Installed);
        Assert.NotNull(host.Get<StepCatalog>().Find("AcmeWorkspace"));

        await host.OpenAsync(b);
        Assert.Null(host.Get<StepCatalog>().Find("AcmeWorkspace"));
        Assert.Empty(host.Get<PluginService>().Installed);

        await host.OpenAsync(a);
        Assert.NotNull(host.Get<StepCatalog>().Find("AcmeWorkspace"));
        Assert.Single(host.Get<PluginService>().Installed);
    }

    [Fact]
    public async Task A_plugin_step_that_cannot_be_described_is_skipped_and_a_new_host_still_opens()
    {
        const string bad = """
            public sealed class BadDescriptionAttribute : System.ComponentModel.DescriptionAttribute
            {
                public BadDescriptionAttribute() : base("bad") { throw new System.InvalidOperationException("this attribute cannot be built"); }
            }

            [StepTag("AcmeBadDescribed")]
            [BadDescription]
            public sealed class BadDescribedStep : StepBase
            {
                public BadDescribedStep() : base("BadDescribedStep", typeof(IStepResult), typeof(JsonStepResult)) { }
                protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? last, CancellationToken ct)
                    => Task.FromResult<IStepResult>(new JsonStepResult(this, new JValue("bad")));
            }
            """;
        StepPackageTestKit.PackSteps(_feed, Build, "Acme.BadDescribed", "1.0.0", bad + StepPackageTestKit.EchoStep("GoodDescribedStep", "AcmeGoodDescribed"));
        await using (Host host = new(NewOptions(), AlwaysTrust.Instance))
        {
            PluginInstallResult result = await host.Plugins.InstallAsync("Acme.BadDescribed", "1.0.0");

            Assert.True(result.Installed);
            SkippedStep skipped = Assert.Single(result.Report.Skipped);
            Assert.Equal("type-load-failed", skipped.Reason);
            Assert.Contains("cannot be built", skipped.Message);
            Assert.NotNull(host.Catalog.Find("AcmeGoodDescribed"));
            Assert.Null(host.Catalog.Find("AcmeBadDescribed"));
            PluginDto loaded = Assert.Single((await host.Plugins.ListAsync()).Plugins);
            Assert.Equal(PluginStates.Loaded, loaded.State);
            Assert.Contains(loaded.Warnings, w => w.Code == "type-load-failed");
        }

        WorkflowDesignerOptions second = NewOptions();
        second.NuGetSources = [];
        await using Host restarted = new(second, NeverTrust.Instance);
        LoadReport report = Assert.Single(await restarted.Services.LoadPluginsAsync());

        Assert.True(report.Approved);
        Assert.NotNull(restarted.Catalog.Find("AcmeGoodDescribed"));
        Assert.Null(restarted.Catalog.Find("AcmeBadDescribed"));
    }

    [Fact]
    public async Task A_shown_request_can_be_approved_within_its_lifetime_and_not_after()
    {
        string assembly = StepPackageTestKit.PackSteps(_feed, Build, "Acme.Expiry", "1.0.0", StepPackageTestKit.EchoStep("ExpiryStep", "AcmeExpiry"));
        ManualClock clock = new(new DateTimeOffset(2026, 10, 20, 10, 0, 0, TimeSpan.Zero));
        await using Host host = new(NewOptions(), new ApprovalTrustPolicy(clock));
        PendingTrust pending = (await host.Plugins.InstallAsync("Acme.Expiry", "1.0.0")).Pending!;
        PluginApproval approval = new(pending.Request.Sha512, pending.Closure);

        clock.Now += ApprovalTrustPolicy.ShownLifetime + TimeSpan.FromSeconds(1);
        PluginInstallResult late = await host.Plugins.InstallAsync("Acme.Expiry", "1.0.0", approval);
        Assert.False(late.Installed);
        Assert.NotNull(late.Pending);
        Assert.False(StepPackageTestKit.IsLoaded(assembly));

        clock.Now += ApprovalTrustPolicy.ShownLifetime - TimeSpan.FromSeconds(1);
        PluginInstallResult onTime = await host.Plugins.InstallAsync("Acme.Expiry", "1.0.0", approval);
        Assert.True(onTime.Installed);
        Assert.True(StepPackageTestKit.IsLoaded(assembly));
    }

    /// <summary>A clock the test moves by hand.</summary>
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ── Folder plugins ───────────────────────────────────────────────────────

    [Fact]
    public async Task A_folder_plugin_found_in_a_root_waits_for_trust_and_loads_nothing_until_its_tree_hash_is_approved()
    {
        string roots = Path.Combine(_root, "roots");
        (string folder, string assembly) = FolderPlugin(roots, "Folded", "FoldedTag");
        await using Host host = new(NewOptions("workspace", roots), new ApprovalTrustPolicy());

        IReadOnlyList<LoadReport> reports = await host.Plugins.LoadAsync();

        LoadReport found = Assert.Single(reports);
        Assert.Equal(("Folded", PluginOrigin.Folder, "not-approved"), (found.Id, found.Origin, Assert.Single(found.Problems).Code));
        Assert.False(StepPackageTestKit.IsLoaded(assembly));
        Assert.Null(host.Catalog.Find("FoldedTag"));
        PluginListDto listed = await host.Plugins.ListAsync();
        PluginDto waiting = Assert.Single(listed.Plugins);
        Assert.Equal((PluginStates.PendingTrust, PluginScopes.Explicit, folder), (waiting.State, waiting.Scope, waiting.Folder));
        Assert.Equal([new PluginStepDto("FoldedTag", waiting.Steps[0].Type)], waiting.Steps);
        TrustRequestDto request = Assert.Single(listed.Pending);
        Assert.Equal(("folder", folder), (request.Origin, request.Folder));
        Assert.Equal(PluginFolder.Hash(folder).Sha512, request.Sha512);
        Assert.Equal(roots, Assert.Single(listed.Roots).Path);

        // A rescan shows it again (nothing recorded); approving the shown tree hash loads it live.
        Assert.Single(await host.Plugins.RescanAsync());
        PluginInstallResult approved = await host.Plugins.InstallFolderAsync(folder, approval: new PluginApproval(request.Sha512, request.Closure));

        Assert.True(approved.Installed, string.Join("; ", approved.Report.Problems.Select(p => p.Message)));
        Assert.True(StepPackageTestKit.IsLoaded(assembly));
        Assert.Equal(new PluginOriginDto("Folded", "1.0.0", "folder"), host.Catalog.Catalog.Steps.Single(s => s.Tag == "FoldedTag").Plugin);
        Assert.Equal(PluginStates.Loaded, Assert.Single((await host.Plugins.ListAsync()).Plugins).State);
        Assert.Empty(await host.Plugins.RescanAsync());
    }

    [Fact]
    public async Task A_recorded_folder_plugin_loads_at_the_next_start_and_a_changed_file_asks_again()
    {
        string roots = Path.Combine(_root, "roots");
        (string folder, _) = FolderPlugin(roots, "Kept", "KeptTag");
        await using (Host first = new(NewOptions("workspace", roots), AlwaysTrust.Instance))
        {
            await first.Plugins.LoadAsync();
            Assert.NotNull(first.Catalog.Find("KeptTag"));
        }

        await using (Host second = new(NewOptions("workspace", roots), NeverTrust.Instance))
        {
            LoadReport report = Assert.Single(await second.Plugins.LoadAsync());
            Assert.True(report.Approved);
            Assert.NotNull(second.Catalog.Find("KeptTag"));
        }

        File.WriteAllText(Path.Combine(folder, "notes.txt"), "a file nobody approved");
        await using Host third = new(NewOptions("workspace", roots), NeverTrust.Instance);
        LoadReport changed = Assert.Single(await third.Plugins.LoadAsync());
        Assert.Equal("not-approved", Assert.Single(changed.Problems).Code);
        Assert.Null(third.Catalog.Find("KeptTag"));
        Assert.Equal("changed", Assert.Single((await third.Plugins.ListAsync()).Pending).Kind);
    }

    [Fact]
    public async Task The_workspace_and_install_roots_are_searched_unless_turned_off()
    {
        WorkflowDesignerOptions on = NewOptions("ws-on");
        on.AutoDiscoverPlugins = true;
        FolderPlugin(Path.Combine(on.Workspace, "plugins"), "InWorkspace", "InWorkspaceTag");
        await using Host found = new(on, AlwaysTrust.Instance);
        await found.Plugins.LoadAsync();

        Assert.Equal([PluginScopes.Workspace, PluginScopes.Workspace, PluginScopes.Install], found.Plugins.Roots.Select(r => r.Origin));
        Assert.EndsWith("extensions", found.Plugins.Roots[1].Path);
        Assert.Equal([false, true, false], found.Plugins.Roots.Select(r => r.Legacy));
        Assert.Equal(PluginScopes.Workspace, Assert.Single((await found.Plugins.ListAsync()).Plugins, p => p.Id == "InWorkspace").Scope);
        Assert.NotNull(found.Catalog.Find("InWorkspaceTag"));

        WorkflowDesignerOptions off = NewOptions("ws-off");
        FolderPlugin(Path.Combine(off.Workspace, "plugins"), "Ignored", "IgnoredTag");
        await using Host ignored = new(off, AlwaysTrust.Instance);
        Assert.Empty(await ignored.Plugins.LoadAsync());
        Assert.Empty(ignored.Plugins.Roots);
    }

    [Fact]
    public async Task A_legacy_extension_folder_is_driven_by_its_IExtension_and_warns_that_Info_declares_nothing()
    {
        string roots = Path.Combine(_root, "roots");
        // A folder of the former model: extension.json and an IExtension class (compiled here): it is the plugin's entry point now, and its default Info() declares nothing.
        string assembly = Unique("Legacy");
        string folder = PluginTestFixture.Build(roots, "Legacy", assembly, PluginTestFixture.PluginSource("Legacy" + Guid.NewGuid().ToString("N")[..6], "LegacyTag",
            extra: "public sealed class OldExtension : IExtension { public string Name => \"Legacy\"; public void Register(IExtensionBuilder builder) => builder.AddStepsFromAssembly(typeof(OldExtension).Assembly); }"), manifest: null);
        File.WriteAllText(Path.Combine(folder, "extension.json"),
            $$"""{ "name": "Legacy", "version": "1.0.0", "assembly": "{{assembly}}.dll", "contract": 1 }""");
        await using Host host = new(NewOptions("workspace", roots), AlwaysTrust.Instance);

        await host.Plugins.LoadAsync();

        PluginDto legacy = Assert.Single((await host.Plugins.ListAsync()).Plugins);
        Assert.Equal(("Legacy", PluginStates.Loaded), (legacy.Id, legacy.State));
        Assert.Contains(legacy.Warnings, w => w.Code == "legacy-manifest");
        Assert.Contains(legacy.Warnings, w => w.Code == "info-mismatch" && w.Message.Contains("LegacyTag", StringComparison.Ordinal));
        Assert.EndsWith(".OldExtension", legacy.Extension!.Type, StringComparison.Ordinal);
        Assert.Equal("Legacy", host.Catalog.Catalog.Steps.Single(s => s.Tag == "LegacyTag").Plugin!.Id);
    }

    [Fact]
    public async Task The_legacy_extensions_root_of_the_workspace_is_searched_and_its_folder_waits_for_trust_as_a_plugin()
    {
        WorkflowDesignerOptions options = NewOptions("ws-legacy");
        options.AutoDiscoverPlugins = true;
        string legacy = Path.Combine(options.Workspace, "extensions");
        PluginTestFixture.InstallExample(legacy, manifest: null);
        File.WriteAllText(Path.Combine(legacy, "Example", "extension.json"),
            """{ "name": "Example", "version": "1.0.0", "assembly": "ExamplePlugin.dll", "contract": 1 }""");
        await using Host host = new(options, new ApprovalTrustPolicy());

        await host.Plugins.LoadAsync();

        PluginListDto listed = await host.Plugins.ListAsync();
        Assert.Contains(listed.Roots, r => r.Path == Path.GetFullPath(legacy) && r.Origin == PluginScopes.Workspace);
        PluginDto waiting = Assert.Single(listed.Plugins);
        Assert.Equal(("Example", PluginStates.PendingTrust, PluginScopes.Workspace), (waiting.Id, waiting.State, waiting.Scope));
        TrustRequestDto request = Assert.Single(listed.Pending);
        Assert.Equal(Path.Combine(legacy, "Example"), request.Folder);
        Assert.Null(host.Catalog.Find("ExampleUppercase"));

        PluginInstallResult approved = await host.Plugins.InstallFolderAsync(request.Folder!, approval: new PluginApproval(request.Sha512, request.Closure));

        Assert.True(approved.Installed);
        Assert.NotNull(host.Catalog.Find("ExampleUppercase"));
        Assert.Contains((await host.Plugins.ListAsync()).Plugins.Single().Warnings, w => w.Code == "legacy-manifest");
    }

    /// <summary>Approves only the folders below <paramref name="root"/> (what a user does when they approve the republished copy only).</summary>
    private sealed class FoldersUnder(string root) : ITrustPolicy
    {
        public List<TrustRequest> Asked { get; } = [];

        public ValueTask<bool> ApproveAsync(TrustRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return ValueTask.FromResult(request.Folder != null && request.Folder.StartsWith(root, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task A_legacy_folder_with_the_id_of_a_plugin_installed_from_another_folder_is_ignored_with_a_note_and_never_offered_as_its_update()
    {
        // A workspace equivalent to one that had CodebaseAnalysis published in extensions/ (extension.json) and republished into plugins/.
        WorkflowDesignerOptions options = NewOptions("ws-dup");
        options.AutoDiscoverPlugins = true;
        string plugins = Path.Combine(options.Workspace, "plugins");
        string current = PluginTestFixture.InstallExample(plugins);
        string legacy = PluginTestFixture.InstallExample(Path.Combine(options.Workspace, "extensions"), manifest: null);
        File.WriteAllText(Path.Combine(legacy, "extension.json"), """{ "name": "Example", "version": "1.0.0", "assembly": "ExamplePlugin.dll", "contract": 1 }""");
        FoldersUnder trust = new(plugins);
        await using Host host = new(options, trust);

        await host.Plugins.LoadAsync();
        await host.Plugins.RescanAsync();

        InstalledPlugin installed = Assert.Single(host.Plugins.Installed);
        Assert.Equal(Path.GetFullPath(current), installed.Folder);
        Assert.DoesNotContain(trust.Asked, r => r.Folder != null && r.Folder.StartsWith(Path.GetFullPath(legacy), StringComparison.OrdinalIgnoreCase));
        PluginListDto listed = await host.Plugins.ListAsync();
        Assert.Empty(listed.Pending);
        PluginDto plugin = Assert.Single(listed.Plugins);
        Assert.Equal(("Example", PluginStates.Loaded), (plugin.Id, plugin.State));
        Assert.Contains(plugin.Notes, n => n.Contains("is ignored", StringComparison.Ordinal) && n.Contains(Path.GetFullPath(legacy), StringComparison.OrdinalIgnoreCase));
        PluginProblemDto problem = Assert.Single(listed.Problems, p => p.Code == PluginService.LegacyDuplicateCode);
        Assert.Equal((Path.GetFullPath(legacy), "Example"), (problem.Folder, problem.Id));
        Assert.Equal(Path.GetFullPath(current), (await host.Plugins.ListAsync()).Plugins.Single().Folder);
    }

    [Fact]
    public async Task A_nupkg_whose_id_and_version_are_installed_with_other_bytes_is_refused_by_the_repository_and_not_left_there()
    {
        StepPackageTestKit.PackSteps(_feed, Build, "Acme.Twin", "1.0.0", StepPackageTestKit.EchoStep("TwinStep", "AcmeTwin"));
        await using Host host = new(NewOptions("ws-twin"), AlwaysTrust.Instance);
        Assert.True((await host.Plugins.InstallAsync("Acme.Twin", "1.0.0")).Installed);

        // Another build with the same id and version (the user's own copy).
        NugetTestFeed own = new(Path.Combine(_root, "own"));
        StepPackageTestKit.PackSteps(own, Build, "Acme.Twin", "1.0.0", StepPackageTestKit.EchoStep("TwinStep", "AcmeTwin"));
        string ownFile = Path.Combine(own.Folder, "Acme.Twin.1.0.0.nupkg");

        NupkgException refused;
        await using (FileStream stream = File.OpenRead(ownFile))
        {
            refused = await Assert.ThrowsAsync<NupkgException>(() => host.Plugins.AddNupkgAsync(stream));
        }

        Assert.Equal("package_conflict", refused.Code);
        Assert.Contains("another version", refused.Message, StringComparison.Ordinal);
        Assert.Empty(host.Plugins.ListRepository().Packages);
        Assert.Equal("package_conflict", (await Assert.ThrowsAsync<NupkgException>(() => host.Plugins.AddNupkgFileAsync(ownFile))).Code);
        AddNupkgFolderItemDto item = Assert.Single(await host.Plugins.AddNupkgFolderAsync(own.Folder));
        Assert.Equal("package_conflict", item.Error!.Code);
        Assert.Empty(host.Plugins.ListRepository().Packages);

        // The very bytes that are installed are fine.
        AddNupkgResultDto same = await host.Plugins.AddNupkgFileAsync(Path.Combine(_feed.Folder, "Acme.Twin.1.0.0.nupkg"));
        Assert.Equal(host.Plugins.Installed.Single().Sha512, same.Sha512);
    }

    [Fact]
    public async Task Network_and_device_paths_are_never_sources_of_the_plugins()
    {
        WorkflowDesignerOptions options = NewOptions("ws-unc");
        options.NuGetSources = [_feed.Folder, @"\\server\share\feed", @"\\?\C:\feed"];
        await using Host host = new(options, NeverTrust.Instance);

        Assert.Equal([Path.Combine(options.ResolveDataDirectory(), "nuget-repo"), _feed.Folder], host.Plugins.LoaderOptions.Sources);
        Assert.False(host.Plugins.LoaderOptions.AllowRemote);

        List<string> refused = [];
        Assert.Equal([_feed.Folder], NugetSourceConfig.Resolve([_feed.Folder, @"\\server\share"], null, environment: @"\\.\pipe\x", refused: refused.Add));
        Assert.Equal([@"\\server\share", @"\\.\pipe\x"], refused);
    }

    [Fact]
    public async Task A_tool_name_another_plugin_already_offers_refuses_the_later_plugin_whole()
    {
        string roots = Path.Combine(_root, "roots");
        FolderPlugin(roots, "AToolPlugin", "AToolTag", PluginTestFixture.ToolSource("SharedTool", "shared_tool"));
        FolderPlugin(roots, "BToolPlugin", "BToolTag", PluginTestFixture.ToolSource("SharedTool", "shared_tool"));
        await using Host host = new(NewOptions("workspace", roots), AlwaysTrust.Instance);

        await host.Plugins.LoadAsync();

        PluginListDto listed = await host.Plugins.ListAsync();
        Assert.Equal(PluginStates.Loaded, listed.Plugins.Single(p => p.Id == "AToolPlugin").State);
        Assert.Equal(["shared_tool"], listed.Plugins.Single(p => p.Id == "AToolPlugin").Tools);
        PluginDto refused = listed.Plugins.Single(p => p.Id == "BToolPlugin");
        Assert.Equal((PluginStates.Error, "collision"), (refused.State, refused.Error!.Code));
        Assert.Contains("'AToolPlugin'", refused.Error.Message);
        Assert.NotNull(host.Catalog.Find("AToolTag"));
        Assert.Null(host.Catalog.Find("BToolTag"));
    }

    // ── Catalog built from a registry ────────────────────────────────────────

    [Fact]
    public void A_registered_step_that_cannot_be_described_is_left_out_of_the_catalog_and_listed_as_a_problem()
    {
        AITaskAgent.Core.Steps.StepRegistry registry = new();
        registry.Add(typeof(AITaskAgent.Core.Steps.GroupStep));
        registry.Add(typeof(BrokenDescribedStep), "BrokenDescribed");

        StepCatalog catalog = StepCatalog.FromRegistry(registry);

        Assert.Equal(["GroupStep"], catalog.Catalog.Steps.Select(s => s.Tag));
        Assert.Null(catalog.Find("BrokenDescribed"));
        PluginProblemDto problem = Assert.Single(catalog.Catalog.PluginProblems!);
        Assert.Equal(("BrokenDescribed", "step-describe-failed"), (problem.Step, problem.Code));
        Assert.Contains("describing fails", problem.Message);
    }

    [Fact]
    public void A_catalog_built_from_a_registry_refreshes_from_that_registry()
    {
        AITaskAgent.Core.Steps.StepRegistry registry = new();
        StepCatalog catalog = StepCatalog.FromRegistry(registry);
        StepCatalog frozen = catalog.Snapshot();
        Assert.Empty(catalog.Catalog.Steps);

        registry.Add(typeof(AITaskAgent.Core.Steps.GroupStep));
        catalog.Refresh();

        Assert.Equal(["GroupStep"], catalog.Catalog.Steps.Select(s => s.Tag));
        Assert.NotNull(catalog.Find(null));
        Assert.Empty(frozen.Catalog.Steps);
        frozen.Refresh();
        Assert.Empty(frozen.Catalog.Steps);
    }
}
