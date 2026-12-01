using AITaskAgent.NugetLoader;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Testing;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>
/// NuGet packages of a workflow package in the CLI (architecture §16.5): <c>package restore</c> is the one command that reaches the sources
/// (here a folder of <c>.nupkg</c> files the tests build), <c>package info</c> lists the lock, <c>validate</c> reads the cache and never
/// fetches, and <c>run</c> loads the locked libraries and announces them. Cache and sources are the sandbox's, never the user's.
/// </summary>
public sealed class NugetCommandTests : IDisposable
{
    private const string Yaml = """
        name: nu
        steps:
          - id: hello
            type: CSharpStep
            code: |
              return call.Ok(Greeter.Hello(call.InputAs<string>() ?? ""));
        """;

    private readonly CliSandbox _sandbox = new();
    private readonly NugetTestFeed _feed;

    public NugetCommandTests() => _feed = new NugetTestFeed(_sandbox.PathOf("feed"));

    public void Dispose() => _sandbox.Dispose();

    private string Cache => _sandbox.PathOf("nuget-cache");

    private string ZipWithRequires(string name, string requiresId = "TestLib", string requiresVersion = "1.0.0", string yaml = Yaml)
    {
        var contents = CliSandbox.Package(Path.GetFileNameWithoutExtension(name), yaml);
        var manifest = contents.Manifest.Clone();
        manifest.Requires = new ManifestRequires { Nuget = [new NugetRequirement(requiresId, requiresVersion)] };
        contents.SetManifest(manifest);
        var path = _sandbox.PathOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, PackageArchive.Write(contents));
        return path;
    }

    private Task<CliResult> Restore(string package, params string[] extra)
        => CliSandbox.InvokeAsync(["package", "restore", package, "--nuget-source", _feed.Folder, "--nuget-cache", Cache, .. extra]);

    [Fact]
    public async Task Package_info_says_nothing_declared_and_then_not_restored_and_then_lists_the_lock()
    {
        var plain = await CliSandbox.InvokeAsync(["package", "info", _sandbox.Zip("plain.zip", "name: d\nsteps:\n  - id: s\n    type: ScriptStep\n    script: return 1;\n")]);
        Assert.Contains("nuget:       (none)", plain.Out);
        Assert.Equal("none", JsonNode.Parse((await CliSandbox.InvokeAsync(["package", "info", _sandbox.PathOf("plain.zip"), "--json"])).Out)!["nuget"]!["status"]!.GetValue<string>());

        _feed.PackGreeter("TestLib", "1.0.0");
        var zip = ZipWithRequires("nu.zip");
        var before = await CliSandbox.InvokeAsync(["package", "info", zip]);
        Assert.Contains("nuget:       TestLib 1.0.0 (not restored)", before.Out);
        Assert.Contains("warning: this package needs NuGet packages that were never restored (TestLib)", before.Out);

        Assert.Equal(0, (await Restore(zip)).ExitCode);

        var after = await CliSandbox.InvokeAsync(["package", "info", zip]);
        Assert.Matches(@"nuget:\s+TestLib 1\.0\.0 \(sha512 [A-Za-z0-9+/]{12}\)", after.Out);
        Assert.Contains("warning: this package loads NuGet package 'TestLib' 1.0.0 into this process", after.Out);
        var json = JsonNode.Parse((await CliSandbox.InvokeAsync(["package", "info", zip, "--json"])).Out)!["nuget"]!;
        Assert.Equal("ready", json["status"]!.GetValue<string>());
        Assert.Equal("TestLib", json["requires"]![0]!["id"]!.GetValue<string>());
        Assert.StartsWith("sha512-", json["packages"]![0]!["hash"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_writes_the_lock_into_the_zip_fills_the_cache_and_a_second_restore_keeps_the_lock()
    {
        _feed.PackGreeter("TestLib", "1.0.0");
        var zip = ZipWithRequires("nu.zip");

        var first = await Restore(zip);

        Assert.True(first.ExitCode == 0, first.Err);
        Assert.Contains("resolved 1 NuGet package(s)", first.Out);
        Assert.Contains("TestLib 1.0.0 (sha512 ", first.Out);
        var contents = PackageArchive.Read(zip);
        Assert.True(contents.Has(PackageFormat.NugetLockEntry));
        Assert.Equal("TestLib", Assert.Single(contents.Manifest.Requires!.Nuget!).Id);
        Assert.True(File.Exists(Path.Combine(Cache, "packages", "testlib", "1.0.0", "testlib.1.0.0.nupkg")));

        var second = await Restore(zip);
        Assert.Contains("kept the lock of 1 NuGet package(s)", second.Out);
        Assert.Contains("resolved 1", (await Restore(zip, "--force")).Out);
    }

    [Fact]
    public async Task Restore_to_another_file_leaves_the_original_and_a_folder_gets_the_lock_file()
    {
        _feed.PackGreeter("TestLib", "1.0.0");
        var zip = ZipWithRequires("nu.zip");
        var copy = _sandbox.PathOf("out/nu-locked.zip");

        Assert.Equal(0, (await Restore(zip, "-o", copy)).ExitCode);

        Assert.False(PackageArchive.Read(zip).Has(PackageFormat.NugetLockEntry));
        Assert.True(PackageArchive.Read(copy).Has(PackageFormat.NugetLockEntry));

        var folder = _sandbox.PathOf("unpacked");
        Assert.Equal(0, (await CliSandbox.InvokeAsync(["package", "unpack", zip, "-o", folder])).ExitCode);
        Assert.Equal(0, (await Restore(folder)).ExitCode);
        Assert.True(File.Exists(Path.Combine(folder, "nuget.lock.json")));
        Assert.Equal(2, (await Restore(folder, "-o", copy)).ExitCode);
    }

    [Fact]
    public async Task Restore_of_a_package_that_is_not_in_the_sources_fails_naming_it_and_changes_nothing()
    {
        Directory.CreateDirectory(_feed.Folder);
        var zip = ZipWithRequires("nu.zip", "Ghost");
        var before = File.ReadAllBytes(zip);

        var result = await Restore(zip);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("'Ghost'", result.Err, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(zip));
    }

    [Fact]
    public async Task Restore_without_declarations_says_so_and_a_floating_version_is_refused()
    {
        var none = await Restore(_sandbox.Zip("plain.zip", "name: d\nsteps:\n  - id: s\n    type: ScriptStep\n    script: return 1;\n"));
        Assert.Equal(0, none.ExitCode);
        Assert.Contains("declares no NuGet packages", none.Out);

        _feed.PackGreeter("TestLib", "1.0.0");
        var floating = await Restore(ZipWithRequires("float.zip", "TestLib", "1.*"));
        Assert.Equal(1, floating.ExitCode);
        Assert.Contains("floating", floating.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Validate_reads_the_cache_and_never_fetches_so_an_unrestored_package_does_not_validate()
    {
        _feed.PackGreeter("TestLib", "1.0.0");
        var zip = ZipWithRequires("nu.zip");

        var unrestored = await CliSandbox.InvokeAsync(["validate", zip, "--nuget-cache", Cache]);
        Assert.Equal(1, unrestored.ExitCode);
        Assert.Contains("never restored", unrestored.Err, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Cache), "validating filled no cache");

        Assert.Equal(0, (await Restore(zip)).ExitCode);
        var valid = await CliSandbox.InvokeAsync(["validate", zip, "--nuget-cache", Cache]);
        Assert.True(valid.ExitCode == 0, valid.Err);
        Assert.Contains("warning: this package loads NuGet package 'TestLib' 1.0.0 into this process", valid.Err);

        // Same lock, empty cache: still offline, so it does not validate and says why.
        Directory.Delete(Cache, recursive: true);
        var offline = await CliSandbox.InvokeAsync(["validate", zip, "--nuget-cache", Cache]);
        Assert.Equal(1, offline.ExitCode);
        Assert.Contains("not in the NuGet cache", offline.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_loads_the_locked_library_announces_it_and_fetches_by_the_pinned_hash_when_the_cache_is_empty()
    {
        _feed.PackGreeter("TestLib", "1.0.0");
        var zip = ZipWithRequires("nu.zip");
        Assert.Equal(0, (await Restore(zip)).ExitCode);

        var run = await CliSandbox.InvokeAsync(["run", zip, "--input-json", "\"Ana\"", "--data", _sandbox.Data, "--nuget-cache", Cache, "--events", "none"]);

        Assert.True(run.ExitCode == 0, run.Err);
        Assert.Contains("warning: this package loads NuGet package 'TestLib' 1.0.0 into this process", run.Err);
        Assert.Equal("Hello Ana", JsonNode.Parse(run.Out)!["result"]!.GetValue<string>());

        // The cache is gone: the run (the CLI never asks, it is trusted by whoever launches it) takes the package from the source by its hash.
        Directory.Delete(Cache, recursive: true);
        var again = await CliSandbox.InvokeAsync(
            ["run", zip, "--input-json", "\"Zed\"", "--data", _sandbox.Data, "--nuget-cache", Cache, "--nuget-source", _feed.Folder, "--events", "none"]);
        Assert.True(again.ExitCode == 0, again.Err);
        Assert.Equal("Hello Zed", JsonNode.Parse(again.Out)!["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task Run_of_an_unrestored_package_fails_with_the_reason()
    {
        var run = await CliSandbox.InvokeAsync(["run", ZipWithRequires("nu.zip"), "--data", _sandbox.Data, "--nuget-cache", Cache, "--events", "none"]);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("never restored", run.Err, StringComparison.Ordinal);
    }
}
