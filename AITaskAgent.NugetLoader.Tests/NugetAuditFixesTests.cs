using AITaskAgent.Core.Steps;
using WorkflowDesigner.Testing;
using static AITaskAgent.NugetLoader.Tests.PluginTestKit;

namespace AITaskAgent.NugetLoader.Tests;

/// <summary>Medio/Bajo rows of the 2026-11-15 audit for the NuGet resolver and the plugin loader.</summary>
[Collection(PluginCollection.Name)]
public sealed class NugetAuditFixesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfd-nuget-audit", Guid.NewGuid().ToString("N"));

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

    private string Feed => Path.Combine(_root, "feed");

    private string CacheFolder => Path.Combine(_root, "cache");

    private NugetTestFeed? _packs;

    private NugetTestFeed Packs => _packs ??= new NugetTestFeed(Feed);

    private static byte[] Dll => NugetTestFeed.GreeterDll;

    private NugetOptions Options(string? cache = null, params string[] sources) => new()
    {
        CacheDirectory = cache ?? CacheFolder,
        Sources = sources.Length == 0 ? [Feed] : sources
    };

    private static NugetRequirement Need(string id, string version) => new(id, version);

    // ── Resolver ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_package_no_longer_reached_does_not_keep_constraining_the_others()
    {
        // Main 1.0 needs Orphan, which pins Shared [1.0.0]; Pusher moves Main to 2.0, which does not need Orphan. The root wants Shared 2.0.
        Packs.Pack("Shared", "1.0.0", new() { ["lib/net10.0/Shared.dll"] = Dll });
        Packs.Pack("Shared", "2.0.0", new() { ["lib/net10.0/Shared.dll"] = Dll });
        Packs.Pack("Orphan", "1.0.0", new() { ["lib/net10.0/Orphan.dll"] = Dll }, ("net10.0", "Shared", "[1.0.0]"));
        Packs.Pack("Main", "1.0.0", new() { ["lib/net10.0/Main.dll"] = Dll }, ("net10.0", "Orphan", "1.0.0"));
        Packs.Pack("Main", "2.0.0", new() { ["lib/net10.0/Main.dll"] = Dll });
        Packs.Pack("Pusher", "1.0.0", new() { ["lib/net10.0/Pusher.dll"] = Dll }, ("net10.0", "Main", "2.0.0"));

        NugetLock lockFile = (await new NugetResolver().RestoreAsync([Need("Main", "1.0.0"), Need("Pusher", "1.0.0"), Need("Shared", "2.0.0")], Options())).Lock;

        Assert.Equal(["Main/2.0.0", "Pusher/1.0.0", "Shared/2.0.0"], lockFile.Packages.Select(p => $"{p.Id}/{p.Version}"));
    }

    [Fact]
    public async Task A_package_folder_held_by_another_process_is_waited_for()
    {
        Packs.Pack("Held", "1.0.0", new() { ["lib/net10.0/Held.dll"] = Dll });
        string folder = Path.Combine(CacheFolder, "packages", "held", "1.0.0");
        Directory.CreateDirectory(folder);
        Task<NugetRestoreResult> restore;
        using (new FileStream(Path.Combine(folder, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
        {
            restore = Task.Run(() => new NugetResolver().RestoreAsync([Need("Held", "1.0.0")], Options()));
            await Task.Delay(1500);
            Assert.False(restore.IsCompleted, "the restore must wait while another process holds the package folder");
        }

        NugetRestoreResult result = await restore.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal("Held", Assert.Single(result.Lock.Packages).Id);
    }

    [Fact]
    public async Task A_source_that_fails_to_download_does_not_hide_the_next_one()
    {
        Packs.Pack("Pkg", "1.0.0", new() { ["lib/net10.0/Pkg.dll"] = Dll });
        NugetLock lockFile = (await new NugetResolver().RestoreAsync([Need("Pkg", "1.0.0")], Options())).Lock;
        string broken = Path.Combine(_root, "broken");
        Directory.CreateDirectory(broken);
        File.WriteAllBytes(Path.Combine(broken, "Pkg.1.0.0.nupkg"), [1, 2, 3, 4]);

        // The broken source alone fails the download (it throws, it does not just say «not here»)...
        NugetException alone = await Assert.ThrowsAsync<NugetException>(
            () => new NugetResolver().MaterializeAsync(lockFile, Options(Path.Combine(_root, "cache-a"), broken)));
        Assert.Contains("could not be downloaded", alone.Message, StringComparison.Ordinal);

        // ...and before a source that has the package it is skipped.
        NugetEnvironment environment = await new NugetResolver().MaterializeAsync(lockFile, Options(Path.Combine(_root, "cache-b"), broken, Feed));
        Assert.Equal("Pkg.dll", Path.GetFileName(Assert.Single(environment.References)));
    }

    [Fact]
    public async Task The_extraction_of_the_cache_is_redone_for_another_target_framework()
    {
        byte[] older = [8, 8, 8];
        Packs.Pack("Multi", "1.0.0", new() { ["lib/net10.0/Multi.dll"] = Dll, ["lib/net8.0/Multi.dll"] = older });
        NugetLock lockFile = (await new NugetResolver().RestoreAsync([Need("Multi", "1.0.0")], Options())).Lock;

        // Each materialization is read at once: a cache shared by hosts of different frameworks re-extracts (one folder per package).
        NugetEnvironment net8 = await new NugetResolver().MaterializeAsync(lockFile, new NugetOptions { CacheDirectory = CacheFolder, Sources = [Feed], TargetFramework = "net8.0" });
        Assert.Equal(older, File.ReadAllBytes(Assert.Single(net8.References)));
        NugetEnvironment net10 = await new NugetResolver().MaterializeAsync(lockFile, Options());
        Assert.Equal(Dll, File.ReadAllBytes(Assert.Single(net10.References)));
    }

    [Fact]
    public async Task The_most_specific_runtime_identifier_wins_for_managed_libraries()
    {
        byte[] generic = [1, 1, 1];
        byte[] specific = [2, 2, 2];
        Packs.Pack("Rid", "1.0.0", new()
        {
            ["lib/net10.0/Rid.dll"] = Dll,
            ["runtimes/win/lib/net10.0/Rid.dll"] = generic,
            ["runtimes/win-x64/lib/net10.0/Rid.dll"] = specific,
        });

        NugetEnvironment environment = (await new NugetResolver().RestoreAsync(
            [Need("Rid", "1.0.0")], new NugetOptions { CacheDirectory = CacheFolder, Sources = [Feed], RuntimeIdentifier = "win-x64" })).Environment;

        Assert.Equal(specific, File.ReadAllBytes(Assert.Single(environment.References)));
    }

    [Fact]
    public async Task A_plain_http_source_is_warned_about_and_its_credentials_never_appear_in_messages()
    {
        Packs.Pack("Lib", "1.0.0", new() { ["lib/net10.0/Lib.dll"] = Dll });
        const string remote = "http://user:s3cr3t@127.0.0.1:1/v3/index.json?token=t0k3n";

        NugetRestoreResult result = await new NugetResolver().RestoreAsync([Need("Lib", "1.0.0")], Options(null, Feed, remote));
        NugetException missing = await Assert.ThrowsAsync<NugetException>(
            () => new NugetResolver().RestoreAsync([Need("Nope", "1.0.0")], Options(Path.Combine(_root, "cache-2"), remote)));

        NugetNote warning = Assert.Single(result.Notes, n => n.Level == NugetNoteLevel.Warning && n.Message.Contains("plain http", StringComparison.Ordinal));
        Assert.Contains("http://127.0.0.1:1/v3/index.json", warning.Message, StringComparison.Ordinal);
        Assert.All(result.Notes, n => Assert.DoesNotContain("s3cr3t", n.Message, StringComparison.Ordinal));
        Assert.DoesNotContain("s3cr3t", missing.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("t0k3n", missing.Message, StringComparison.Ordinal);
    }

    // ── Loader ───────────────────────────────────────────────────────────────

    private string Install => Path.Combine(_root, "install");

    private PluginLoaderOptions LoaderOptions() => new() { CacheDirectory = CacheFolder, InstallDirectory = Install };

    private string FolderPlugin(string id)
    {
        string assembly = NewAssembly();
        string folder = Path.Combine(_root, "plugins", id);
        Compile(Path.Combine(folder, assembly + ".dll"), assembly, Step(id.Replace(".", "") + "Step", id.Replace(".", "") + "Tag"));
        WriteText(Path.Combine(folder, PluginFolder.ManifestName),
            $$"""{ "id": "{{id}}", "version": "1.0.0", "contract": 1, "assemblies": [ "{{assembly}}.dll" ] }""");
        return folder;
    }

    private FileStream HoldStoreLock()
    {
        Directory.CreateDirectory(Install);
        return new FileStream(Path.Combine(Install, "plugins.json.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    [Fact]
    public async Task An_install_whose_record_cannot_be_written_is_reported_not_thrown()
    {
        string folder = FolderPlugin("Store.Fail");
        PluginLoader loader = new(LoaderOptions(), new StepRegistry(), AlwaysTrust.Instance);

        LoadReport report;
        using (HoldStoreLock())
        {
            report = await loader.InstallFolderAsync(folder);
        }

        Assert.Equal("store-failed", Assert.Single(report.Problems).Code);
        Assert.Empty(loader.Installed);
    }

    [Fact]
    public async Task A_plugin_whose_record_cannot_be_updated_at_start_does_not_stop_the_next_ones()
    {
        string first = FolderPlugin("Aaa.Folder");
        string second = FolderPlugin("Bbb.Folder");
        PluginLoader installer = new(LoaderOptions(), new StepRegistry(), AlwaysTrust.Instance);
        Assert.True((await installer.InstallFolderAsync(first)).Recorded);
        Assert.True((await installer.InstallFolderAsync(second)).Recorded);
        // A changed file: reloading the first one approves it again and has to update its record.
        WriteText(Path.Combine(first, "notes.txt"), "changed");

        StepRegistry registry = new();
        IReadOnlyList<LoadReport> reports;
        using (HoldStoreLock())
        {
            reports = await new PluginLoader(LoaderOptions(), registry, AlwaysTrust.Instance).LoadInstalledAsync();
        }

        Assert.Equal(2, reports.Count);
        Assert.Contains(reports.Single(r => r.Id == "Aaa.Folder").Problems, p => p.Code == "store-failed");
        Assert.NotNull(reports.Single(r => r.Id == "Bbb.Folder").Plugin);
        Assert.True(registry.TryGetType("BbbFolderTag", out _));
    }
}
