using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Testing;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>The plugins of these tests load assemblies into the process: they run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PluginCommandCollection
{
    public const string Name = "cli plugins";
}

/// <summary>
/// Plugins in the CLI (architecture §25.11): the <c>plugin</c> group (list, info, install of an id, a <c>.nupkg</c> file or a folder, remove, rescan,
/// verify, trust, repo), <c>--plugins</c> on the commands that build an engine, trust (only <c>--trust</c> and <c>plugin trust</c> approve), the
/// load of what is installed by <c>validate</c>, <c>run</c>, <c>list-steps</c> and <c>package info</c>, the notices that say a plugin's code runs in the
/// process, and the report of a plugin that changed. Each CLI call is one «process» over the same folders. The NuGet packages are built by the tests
/// (Roslyn) and served by a local folder source or the local repository; the folder plugin is the real <c>Samples/ExamplePlugin</c>. No LLM, no network.
/// </summary>
[Collection(PluginCommandCollection.Name)]
public sealed class PluginCommandTests : IDisposable
{
    private const string UpperYaml = "name: ext\nsteps:\n  - id: up\n    type: ExampleUppercase\n    text: hello\n";
    private const string EchoYaml = "name: echo\nsteps:\n  - id: say\n    type: CliEcho\n    text: hola\n";

    private readonly CliSandbox _sandbox = new();
    private readonly NugetTestFeed _feed;

    public PluginCommandTests() => _feed = new NugetTestFeed(_sandbox.PathOf("feed"));

    public void Dispose() => _sandbox.Dispose();

    private string Cache => _sandbox.PathOf("cache");

    private string Roots => _sandbox.PathOf("ext");

    private string StoreFile => Path.Combine(_sandbox.Data, "plugins", "plugins.json");

    private string RepoFolder => Path.Combine(_sandbox.Data, "nuget-repo");

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>The real example plugin in <c>&lt;ext&gt;/&lt;folder&gt;</c>.</summary>
    private string InstallExample(string folder = "Example", string? manifest = "default") => PluginTestFixture.InstallExample(Roots, folder, manifest);

    /// <summary>Packs <c>id</c> with one tagged echo step (<c>CliEcho</c> unless told otherwise); returns its assembly name.</summary>
    private string Pack(string id = "Acme.Echo", string version = "1.0.0", string? tag = "CliEcho", string className = "CliEchoStep")
        => StepPackageTestKit.PackSteps(_feed, _sandbox.PathOf("build"), id, version, StepPackageTestKit.EchoStep(className, tag));

    private Task<CliResult> Install(string id, string version, bool trust, params string[] extra)
        => CliSandbox.InvokeAsync([
            "plugin", "install", id, "--version", version, .. trust ? new[] { "--trust" } : [], "--nuget-source", _feed.Folder,
            "--nuget-cache", Cache, "--data", _sandbox.Data, .. extra]);

    private Task<CliResult> List(params string[] extra)
        => CliSandbox.InvokeAsync(["plugin", "list", "--nuget-cache", Cache, "--data", _sandbox.Data, .. extra]);

    private Task<CliResult> Validate(string zip, params string[] extra) => CliSandbox.InvokeAsync(["validate", zip, "--nuget-cache", Cache, "--data", _sandbox.Data, .. extra]);

    private Task<CliResult> Run(string zip, params string[] extra)
        => CliSandbox.InvokeAsync(["run", zip, "--nuget-cache", Cache, "--data", _sandbox.Data, "--events", "none", .. extra]);

    private string Zip(string name, string yaml, IReadOnlyList<PluginRequirement>? requires = null)
    {
        PackageContents contents = CliSandbox.Package(Path.GetFileNameWithoutExtension(name), yaml);
        if (requires != null)
        {
            PackageManifest manifest = contents.Manifest.Clone();
            manifest.Requires = new ManifestRequires { Plugins = [.. requires] };
            contents.SetManifest(manifest);
        }

        string path = _sandbox.PathOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, PackageArchive.Write(contents));
        return path;
    }

    /// <summary>A <c>.nupkg</c> built outside the feed (the feed folder is only where the builder writes), returned as a path of its own.</summary>
    private string NupkgFile(string id, string version, string fileName)
    {
        string assembly = "Steps" + Guid.NewGuid().ToString("N");
        string dll = Path.Combine(_sandbox.PathOf("build"), assembly + ".dll");
        PluginTestFixture.CompileTo(dll, assembly, "namespace " + assembly + "; public sealed class Marker { }");
        NugetTestFeed own = new(_sandbox.PathOf("loose-feed-" + Guid.NewGuid().ToString("N")[..6]));
        own.Pack(id, version, new() { [$"lib/net10.0/{assembly}.dll"] = File.ReadAllBytes(dll) });
        string target = _sandbox.PathOf(fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(Path.Combine(own.Folder, $"{id}.{version}.nupkg"), target, overwrite: true);
        return target;
    }

    /// <summary>A <c>.nupkg</c> that carries one echo step, as a loose file.</summary>
    private string EchoNupkg(string id, string version, string fileName, string tag, string className, out string assembly)
    {
        NugetTestFeed own = new(_sandbox.PathOf("loose-feed-" + Guid.NewGuid().ToString("N")[..6]));
        assembly = StepPackageTestKit.PackSteps(own, _sandbox.PathOf("build"), id, version, StepPackageTestKit.EchoStep(className, tag));
        string target = _sandbox.PathOf(fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(Path.Combine(own.Folder, $"{id}.{version}.nupkg"), target, overwrite: true);
        return target;
    }

    private static string[] Snapshot(string folder) => !Directory.Exists(folder) ? [] : [.. Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(p => File.Exists(p) ? $"{p}|{File.GetLastWriteTimeUtc(p):O}|{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)))}" : p)];

    // ── Folder plugins: list, info, verify ───────────────────────────────────

    [Fact]
    public async Task List_shows_a_folder_waiting_for_trust_with_its_steps_and_how_to_approve_it()
    {
        InstallExample();

        CliResult text = await CliSandbox.InvokeAsync(["plugin", "list", "--plugins", Roots, "--data", _sandbox.Data]);
        JsonNode json = JsonNode.Parse((await CliSandbox.InvokeAsync(["plugin", "list", "--plugins", Roots, "--data", _sandbox.Data, "--json"])).Out)!;

        Assert.True(text.ExitCode == 0, text.Err + text.Out);
        Assert.Contains("Example 1.0.0", text.Out);
        Assert.Contains("[folder, explicit]", text.Out);
        Assert.Contains("PENDING-TRUST", text.Out);
        Assert.Contains("steps: ExampleUppercase", text.Out);
        Assert.Contains(Path.GetFullPath(Roots), text.Out);
        Assert.Contains("plugin trust", text.Out);
        Assert.Equal("Example", json["plugins"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("pending-trust", json["plugins"]![0]!["state"]!.GetValue<string>());
        Assert.StartsWith("sha512-", json["pending"]![0]!["sha512"]!.GetValue<string>());
        Assert.False(File.Exists(StoreFile));
    }

    [Fact]
    public async Task List_reports_a_folder_that_cannot_be_read_and_exits_with_one()
    {
        InstallExample();
        InstallExample("Broken", "{ nope");

        CliResult text = await CliSandbox.InvokeAsync(["plugin", "list", "--plugins", Roots, "--data", _sandbox.Data]);

        Assert.Equal(ExitCodes.ValidationFailed, text.ExitCode);
        Assert.Contains("Example 1.0.0", text.Out);
        Assert.Contains("PROBLEM", text.Out);
        Assert.Contains("Broken", text.Out);
    }

    [Fact]
    public async Task Verify_accepts_a_good_folder_or_nupkg_and_rejects_a_broken_one()
    {
        string good = InstallExample();
        string bad = InstallExample("Bad", PluginTestFixture.ExampleManifest(contract: 99));
        string nupkg = NupkgFile("Acme.Verify", "1.0.0", "verify/acme.verify.1.0.0.nupkg");
        string notZip = _sandbox.Write("verify/not-a-package.nupkg", "plain text");

        CliResult ok = await CliSandbox.InvokeAsync(["plugin", "verify", good]);
        CliResult failed = await CliSandbox.InvokeAsync(["plugin", "verify", bad]);
        CliResult okPackage = await CliSandbox.InvokeAsync(["plugin", "verify", nupkg]);
        CliResult badPackage = await CliSandbox.InvokeAsync(["plugin", "verify", notZip]);

        Assert.Equal(ExitCodes.Success, ok.ExitCode);
        Assert.Contains("valid (Example 1.0.0)", ok.Out);
        Assert.Equal(ExitCodes.ValidationFailed, failed.ExitCode);
        Assert.Contains("contract-too-new", failed.Err);
        Assert.Equal(ExitCodes.Success, okPackage.ExitCode);
        Assert.Contains("valid (Acme.Verify 1.0.0)", okPackage.Out);
        Assert.Equal(ExitCodes.ValidationFailed, badPackage.ExitCode);
        Assert.Contains("invalid_nupkg", badPackage.Err);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "verify", _sandbox.PathOf("nowhere")])).ExitCode);
    }

    [Fact]
    public async Task Info_describes_a_folder_a_nupkg_and_an_installed_plugin()
    {
        string folder = InstallExample();
        string nupkg = NupkgFile("Acme.Info", "2.1.0", "info/acme.info.nupkg");

        CliResult text = await CliSandbox.InvokeAsync(["plugin", "info", folder]);
        JsonNode json = JsonNode.Parse((await CliSandbox.InvokeAsync(["plugin", "info", folder, "--json"])).Out)!;
        CliResult package = await CliSandbox.InvokeAsync(["plugin", "info", nupkg]);
        JsonNode packageJson = JsonNode.Parse((await CliSandbox.InvokeAsync(["plugin", "info", nupkg, "--json"])).Out)!;

        Assert.Equal(ExitCodes.Success, text.ExitCode);
        Assert.Contains("Example 1.0.0  (contract 1", text.Out);
        Assert.Contains("steps:      ExampleUppercase", text.Out);
        Assert.Contains("extension:  ExamplePlugin.ExampleExtension  (runs only after approval)", text.Out);
        Assert.Equal("ExampleUppercase", json["contributions"]!["steps"]![0]!["tag"]!.GetValue<string>());
        Assert.Equal("ExamplePlugin.ExampleExtension", json["contributions"]!["extension"]!["type"]!.GetValue<string>());
        Assert.Contains("Acme.Info 2.1.0  (nuget)", package.Out);
        Assert.Equal("Acme.Info", packageJson["id"]!.GetValue<string>());
        Assert.StartsWith("sha512-", packageJson["sha512"]!.GetValue<string>());

        Assert.Equal(0, (await CliSandbox.InvokeAsync(["plugin", "trust", folder, "--data", _sandbox.Data])).ExitCode);
        CliResult installed = await CliSandbox.InvokeAsync(["plugin", "info", "Example", "--data", _sandbox.Data]);
        Assert.Equal(ExitCodes.Success, installed.ExitCode);
        Assert.Contains("extension:  ExamplePlugin.ExampleExtension  (Info: 2 declared, 2 registered, 0 different)", installed.Out);
        Assert.Contains("Example 1.0.0  (folder, explicit)  loaded", installed.Out.Replace("\r", string.Empty));
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "info", "NoSuchPlugin", "--data", _sandbox.Data])).ExitCode);
    }

    [Fact]
    public async Task Rescan_lists_the_folders_the_roots_hold_that_were_never_approved()
    {
        InstallExample();

        CliResult text = await CliSandbox.InvokeAsync(["plugin", "rescan", "--plugins", Roots, "--data", _sandbox.Data]);
        JsonNode json = JsonNode.Parse((await CliSandbox.InvokeAsync(["plugin", "rescan", "--plugins", Roots, "--data", _sandbox.Data, "--json"])).Out)!;

        Assert.Equal(ExitCodes.Success, text.ExitCode);
        Assert.Contains("Example 1.0.0", text.Out);
        Assert.Contains("PENDING-TRUST", text.Out);
        Assert.Contains("approve:", text.Out);
        Assert.Equal("Example", json["found"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(0, (await CliSandbox.InvokeAsync(["plugin", "trust", "Example", "--plugins", Roots, "--data", _sandbox.Data])).ExitCode);
        CliResult after = await CliSandbox.InvokeAsync(["plugin", "rescan", "--plugins", Roots, "--data", _sandbox.Data]);
        Assert.Contains("no new folder plugin found.", after.Out);
    }

    [Fact]
    public async Task The_legacy_extensions_folder_of_the_workspace_is_found_and_waits_for_trust()
    {
        string workspace = _sandbox.PathOf("ws");
        Directory.CreateDirectory(workspace);
        string legacy = PluginTestFixture.InstallExample(Path.Combine(workspace, "extensions"), "Old", manifest: null);
        File.WriteAllText(Path.Combine(legacy, "extension.json"), """{ "name": "OldExample", "version": "1.0.0", "assembly": "ExamplePlugin.dll", "contract": 1 }""");

        CliResult list = await CliSandbox.InvokeAsync(["plugin", "list", "--workspace", workspace, "--data", _sandbox.Data]);
        CliResult approved = await CliSandbox.InvokeAsync(["plugin", "trust", "OldExample", "--workspace", workspace, "--data", _sandbox.Data]);

        Assert.Equal(ExitCodes.Success, list.ExitCode);
        Assert.Contains("OldExample 1.0.0", list.Out);
        Assert.Contains("[folder, workspace]", list.Out);
        Assert.Contains("PENDING-TRUST", list.Out);
        Assert.True(approved.ExitCode == 0, approved.Err + approved.Out);
        Assert.Contains("warning: OldExample 1.0.0 (legacy-manifest)", approved.Err);
    }

    // ── Folder plugins: install --folder and trust ───────────────────────────

    [Fact]
    public async Task Install_folder_without_trust_shows_what_would_load_and_records_nothing()
    {
        string folder = InstallExample();

        CliResult result = await CliSandbox.InvokeAsync(["plugin", "install", "--folder", folder, "--data", _sandbox.Data]);

        Assert.Equal(ExitCodes.ApprovalRequired, result.ExitCode);
        Assert.Contains("Example 1.0.0", result.Out);
        Assert.Contains("sha512-", result.Out);
        Assert.Contains("ExamplePlugin.dll", result.Out);
        Assert.Contains("Nothing was loaded and nothing was recorded", result.Out);
        Assert.Contains("--trust", result.Err);
        Assert.False(File.Exists(StoreFile));
        Assert.Equal(ExitCodes.ValidationFailed, (await Validate(Zip("ext.zip", UpperYaml), "--plugins", Roots)).ExitCode);
    }

    [Fact]
    public async Task Install_folder_with_trust_records_it_and_the_next_commands_load_it_from_the_recorded_hash()
    {
        string folder = InstallExample();
        string zip = Zip("ext.zip", UpperYaml);

        CliResult installed = await CliSandbox.InvokeAsync(["plugin", "install", "--folder", folder, "--trust", "--data", _sandbox.Data]);

        Assert.True(installed.ExitCode == 0, installed.Err + installed.Out);
        Assert.Contains("installed Example 1.0.0 (folder)", installed.Out);
        Assert.Contains("step 'ExampleUppercase'", installed.Out);
        Assert.True(File.Exists(StoreFile));
        JsonNode entry = JsonNode.Parse(File.ReadAllText(StoreFile))!["plugins"]![0]!;
        Assert.Equal(("Example", "folder"), (entry["id"]!.GetValue<string>(), entry["origin"]!.GetValue<string>()));

        // A later process: no --plugins needed, the folder is recorded.
        CliResult validated = await Validate(zip);
        Assert.True(validated.ExitCode == 0, validated.Err + validated.Out);
        Assert.Contains("warning: this package runs code of plugin 'Example' 1.0.0 (folder) in this process", validated.Err);
        CliResult ran = await Run(zip);
        Assert.True(ran.ExitCode == ExitCodes.Success, ran.Err + ran.Out);
        Assert.Equal("HELLO", JsonNode.Parse(ran.Out)!["result"]!.GetValue<string>());
        Assert.Contains("sha512", ran.Err);
        JsonNode list = JsonNode.Parse((await List("--json")).Out)!;
        Assert.Equal("loaded", list["plugins"]![0]!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Trust_approves_a_folder_by_path_or_by_id_and_says_what_it_approved()
    {
        string folder = InstallExample();
        PluginTestFixture.Build(Roots, "Other", "Other" + Guid.NewGuid().ToString("N"), PluginTestFixture.PluginSource("Oth" + Guid.NewGuid().ToString("N")[..6], "OtherTag"));

        CliResult byId = await CliSandbox.InvokeAsync(["plugin", "trust", "Other", "--plugins", Roots, "--data", _sandbox.Data]);

        Assert.True(byId.ExitCode == 0, byId.Err + byId.Out);
        Assert.Contains("approved Other 1.0.0", byId.Out);
        Assert.Contains("sha512 sha512-", byId.Out);
        JsonNode recorded = JsonNode.Parse(File.ReadAllText(StoreFile))!["plugins"]!.AsArray().Single()!;
        Assert.Equal("Other", recorded["id"]!.GetValue<string>());
        // The other folder was not approved by it.
        Assert.Equal("pending-trust", JsonNode.Parse((await CliSandbox.InvokeAsync(["plugin", "list", "--plugins", Roots, "--data", _sandbox.Data, "--json"])).Out)!["plugins"]!.AsArray()
            .Single(p => p!["id"]!.GetValue<string>() == "Example")!["state"]!.GetValue<string>());

        CliResult byPath = await CliSandbox.InvokeAsync(["plugin", "trust", folder, "--data", _sandbox.Data]);
        Assert.Equal(ExitCodes.Success, byPath.ExitCode);
        Assert.Contains("approved Example 1.0.0", byPath.Out);
        Assert.Contains("already approved and loaded", (await CliSandbox.InvokeAsync(["plugin", "trust", "Example", "--plugins", Roots, "--data", _sandbox.Data])).Out);
        CliResult unknown = await CliSandbox.InvokeAsync(["plugin", "trust", "Nobody", "--plugins", Roots, "--data", _sandbox.Data]);
        Assert.Equal(ExitCodes.Usage, unknown.ExitCode);
        Assert.Contains("hold no folder plugin with that id", unknown.Err);
    }

    [Fact]
    public async Task A_folder_that_changed_after_it_was_approved_is_not_loaded_and_is_reported()
    {
        string folder = InstallExample();
        Assert.Equal(0, (await CliSandbox.InvokeAsync(["plugin", "trust", folder, "--data", _sandbox.Data])).ExitCode);
        string zip = Zip("ext.zip", UpperYaml);
        File.AppendAllText(Path.Combine(folder, "notes.txt"), "another build");

        CliResult validate = await Validate(zip);
        CliResult list = await List();

        Assert.Equal(ExitCodes.ValidationFailed, validate.ExitCode);
        Assert.Contains("plugin not loaded (not-approved)", validate.Err);
        Assert.Contains("plugin trust", validate.Err);
        Assert.Equal(ExitCodes.ValidationFailed, list.ExitCode);
        Assert.Contains("PROBLEM (not-approved)", list.Out);
        Assert.Contains("waiting for approval", list.Out);
        Assert.Equal(0, (await CliSandbox.InvokeAsync(["plugin", "trust", folder, "--data", _sandbox.Data])).ExitCode);
        Assert.Equal(ExitCodes.Success, (await Validate(zip)).ExitCode);
    }

    // ── --plugins on the commands that build an engine ───────────────────────

    [Fact]
    public async Task The_plugins_option_replaces_extensions_and_a_folder_not_approved_adds_no_steps()
    {
        InstallExample();
        InstallExample("Broken", "{ nope");

        CliResult old = await CliSandbox.InvokeAsync(["list-steps", "--extensions", Roots]);
        CliResult pending = await CliSandbox.InvokeAsync(["list-steps", "--plugins", Roots, "--data", _sandbox.Data]);
        Assert.Equal(ExitCodes.Usage, old.ExitCode);
        Assert.Contains("Unknown option '--extensions'", old.Err);
        Assert.Equal(ExitCodes.Success, pending.ExitCode);
        Assert.DoesNotContain("ExampleUppercase", pending.Out);

        Assert.Equal(0, (await CliSandbox.InvokeAsync(["plugin", "trust", "Example", "--plugins", Roots, "--data", _sandbox.Data])).ExitCode);
        CliResult text = await CliSandbox.InvokeAsync(["list-steps", "--plugins", Roots, "--data", _sandbox.Data]);
        CliResult json = await CliSandbox.InvokeAsync(["list-steps", "--json", "--plugins", Roots, "--data", _sandbox.Data]);
        CliResult without = await CliSandbox.InvokeAsync(["list-steps", "--data", _sandbox.PathOf("empty-data")]);

        Assert.Equal(ExitCodes.Success, text.ExitCode);
        Assert.Matches(@"ExampleUppercase\s+\[other\]\s+.*\(plugin Example\)", text.Out);
        JsonNode step = JsonNode.Parse(json.Out)!.AsArray().Single(s => s!["tag"]!.GetValue<string>() == "ExampleUppercase")!;
        Assert.Equal(("Example", "folder"), (step["plugin"]!["id"]!.GetValue<string>(), step["plugin"]!["origin"]!.GetValue<string>()));
        Assert.DoesNotContain("ExampleUppercase", without.Out);
    }

    [Fact]
    public async Task Validate_needs_the_plugin_and_says_which_one_the_package_requires()
    {
        InstallExample();
        string plain = Zip("plain.zip", UpperYaml);
        string declared = Zip("declared.zip", UpperYaml, [new PluginRequirement("Example", Min: "1.2.0")]);
        Assert.Equal(0, (await CliSandbox.InvokeAsync(["plugin", "trust", "Example", "--plugins", Roots, "--data", _sandbox.Data])).ExitCode);

        CliResult without = await CliSandbox.InvokeAsync(["validate", plain, "--data", _sandbox.PathOf("empty-data")]);
        CliResult named = await CliSandbox.InvokeAsync(["validate", declared, "--data", _sandbox.PathOf("empty-data")]);
        CliResult with = await Validate(plain);
        CliResult tooOld = await Validate(declared);

        Assert.Equal(ExitCodes.ValidationFailed, without.ExitCode);
        Assert.Contains("unknown type 'ExampleUppercase'", without.Err);
        Assert.Equal(ExitCodes.ValidationFailed, named.ExitCode);
        Assert.True(named.Err.Contains("needs plugin 'Example' >= 1.2.0, which is not installed"), named.Err);
        Assert.True(with.ExitCode == ExitCodes.Success, with.Err);
        Assert.Contains("warning: this package runs code of plugin 'Example' 1.0.0", with.Err);
        Assert.Equal(ExitCodes.ValidationFailed, tooOld.ExitCode);
        Assert.Contains("needs plugin 'Example' >= 1.2.0", tooOld.Err);
    }

    [Fact]
    public async Task Run_without_the_plugin_does_not_start_and_names_the_missing_plugin()
    {
        string zip = Zip("needs.zip", UpperYaml, [new PluginRequirement("Example")]);

        CliResult result = await Run(zip);

        Assert.Equal(ExitCodes.ValidationFailed, result.ExitCode);
        Assert.True(result.Err.Contains("needs plugin 'Example', which is not installed"), result.Err);
        Assert.Equal(string.Empty, result.Out);
    }

    [Fact]
    public async Task Package_info_lists_the_plugin_used_and_the_state_of_each_requirement()
    {
        InstallExample();
        Assert.Equal(0, (await CliSandbox.InvokeAsync(["plugin", "trust", "Example", "--plugins", Roots, "--data", _sandbox.Data])).ExitCode);
        string zip = Zip("info.zip", UpperYaml, [new PluginRequirement("Example", Min: "1.0.0"), new PluginRequirement("Ghost", Min: "3.0.0")]);

        CliResult text = await CliSandbox.InvokeAsync(["package", "info", zip, "--data", _sandbox.Data]);
        CliResult json = await CliSandbox.InvokeAsync(["package", "info", zip, "--json", "--data", _sandbox.Data]);
        CliResult without = await CliSandbox.InvokeAsync(["package", "info", zip, "--data", _sandbox.PathOf("empty-data")]);

        Assert.Equal(ExitCodes.Success, text.ExitCode);
        Assert.Matches(@"plugins:\s+step\(s\) 'up' run code of plugin 'Example' 1\.0\.0 \(sha512 sha512-", text.Out);
        Assert.Matches(@"requires:\s+plugin 'Example' >= 1\.0\.0: present \(installed 1\.0\.0\)", text.Out);
        Assert.Matches(@"requires:\s+plugin 'Ghost' >= 3\.0\.0: missing", text.Out);
        Assert.Contains("use --plugins <dir>", text.Out);
        JsonNode plugins = JsonNode.Parse(json.Out)!["plugins"]!;
        Assert.Equal("Example", plugins["used"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(["present", "missing"], plugins["requires"]!.AsArray().Select(r => r!["status"]!.GetValue<string>()));
        Assert.Contains("requires:    plugin 'Example' >= 1.0.0: missing", without.Out);
        string builtin = _sandbox.PathOf("builtin.zip");
        File.WriteAllBytes(builtin, PackageArchive.Write(CliSandbox.Package("builtin", "name: b\nsteps:\n  - id: g\n    type: GroupStep\n")));
        Assert.Matches(@"plugins:\s+\(none\)", (await CliSandbox.InvokeAsync(["package", "info", builtin])).Out);
    }

    // ── NuGet plugins: install, list, remove ─────────────────────────────────

    [Fact]
    public async Task Install_without_trust_shows_what_would_load_and_loads_and_records_nothing()
    {
        string assembly = Pack();

        CliResult result = await Install("Acme.Echo", "1.0.0", trust: false);

        Assert.Equal(ExitCodes.ApprovalRequired, result.ExitCode);
        Assert.Contains("Acme.Echo 1.0.0", result.Out);
        Assert.Contains("sha512-", result.Out);
        Assert.Contains(assembly + ".dll", result.Out);
        Assert.Contains("Nothing was loaded and nothing was recorded", result.Out);
        Assert.Contains("--trust", result.Err);
        Assert.False(StepPackageTestKit.IsLoaded(assembly));
        JsonNode list = JsonNode.Parse((await List("--json")).Out)!;
        Assert.Empty(list["plugins"]!.AsArray());
        Assert.True(!File.Exists(StoreFile) || JsonNode.Parse(File.ReadAllText(StoreFile))!["plugins"]!.AsArray().Count == 0);
        Assert.Equal(ExitCodes.ValidationFailed, (await Validate(_sandbox.Zip("echo.zip", EchoYaml))).ExitCode);
    }

    [Fact]
    public async Task Install_without_trust_in_json_carries_the_request_of_the_core()
    {
        Pack();

        CliResult result = await Install("Acme.Echo", "1.0.0", trust: false, "--json");

        Assert.Equal(ExitCodes.ApprovalRequired, result.ExitCode);
        JsonNode json = JsonNode.Parse(result.Out)!;
        Assert.False(json["installed"]!.GetValue<bool>());
        Assert.True(json["approvalRequired"]!.GetValue<bool>());
        Assert.StartsWith("sha512-", json["pending"]!["sha512"]!.GetValue<string>());
        Assert.StartsWith("sha256-", json["pending"]!["closure"]!.GetValue<string>());
        Assert.Equal(("install", "nuget"), (json["pending"]!["kind"]!.GetValue<string>(), json["pending"]!["origin"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Install_with_trust_installs_and_reports_the_registered_steps()
    {
        Pack();

        CliResult result = await Install("Acme.Echo", "1.0.0", trust: true);
        JsonNode json = JsonNode.Parse((await Install("Acme.Echo", "1.0.0", trust: true, "--json")).Out)!;

        Assert.True(result.ExitCode == 0, result.Err + result.Out);
        Assert.Contains("installed Acme.Echo 1.0.0 (nuget)", result.Out);
        Assert.Contains("step 'CliEcho'", result.Out);
        Assert.True(File.Exists(StoreFile));
        Assert.True(json["installed"]!.GetValue<bool>());
        Assert.False(json["approvalRequired"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_step_without_StepTag_is_registered_under_its_full_class_name()
    {
        string assembly = Pack("Acme.Plain", tag: null, className: "PlainCliStep");

        CliResult result = await Install("Acme.Plain", "1.0.0", trust: true);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains($"step '{assembly}.PlainCliStep'", result.Out);
    }

    [Fact]
    public async Task A_tag_the_engine_already_has_refuses_the_whole_plugin()
    {
        StepPackageTestKit.PackSteps(_feed, _sandbox.PathOf("build"), "Acme.Clash", "1.0.0",
            StepPackageTestKit.EchoStep("FakeScript", "ScriptStep") + StepPackageTestKit.EchoStep("OkCliStep", "CliOk"));

        CliResult result = await Install("Acme.Clash", "1.0.0", trust: true);

        Assert.Equal(ExitCodes.ValidationFailed, result.ExitCode);
        Assert.Contains("install failed (collision)", result.Err);
        Assert.Contains("ScriptStep", result.Err);
        Assert.Empty(JsonNode.Parse((await List("--json")).Out)!["plugins"]!.AsArray());
    }

    [Fact]
    public async Task Install_that_cannot_resolve_exits_with_one_and_says_why()
    {
        Pack();

        CliResult missing = await Install("Acme.Echo", "9.9.9", trust: true);
        CliResult elsewhere = await CliSandbox.InvokeAsync(
            ["plugin", "install", "Acme.Echo", "--version", "1.0.0", "--trust", "--nuget-cache", Cache, "--data", _sandbox.Data]);

        Assert.Equal(ExitCodes.ValidationFailed, missing.ExitCode);
        Assert.Contains("install failed (", missing.Err);
        // No --nuget-source, an empty local repository and an empty cache: nothing to read.
        Assert.Equal(ExitCodes.ValidationFailed, elsewhere.ExitCode);
        Assert.Contains("install failed (", elsewhere.Err);
    }

    [Fact]
    public async Task Install_rejects_bad_input_as_usage()
    {
        CliResult noVersion = await CliSandbox.InvokeAsync(["plugin", "install", "Acme.Echo", "--data", _sandbox.Data]);
        Assert.Equal(ExitCodes.Usage, noVersion.ExitCode);
        Assert.Contains("--version", noVersion.Err);
        CliResult floating = await Install("Acme.Echo", "1.*", trust: true);
        Assert.Equal(ExitCodes.Usage, floating.ExitCode);
        Assert.Contains("floating", floating.Err);
        Assert.Equal(ExitCodes.Usage, (await Install("not a valid id!", "1.0.0", trust: true)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Install("Acme.Echo", "latest", trust: true)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "install", "--version", "1.0.0"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "install", "a", "b", "--version", "1.0.0"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "install", "--file", "x.nupkg", "--folder", "y"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "install", "Acme.Echo", "--file", "x.nupkg"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "install", "--file", "x.nupkg", "--version", "1.0.0"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "install", "--folder", _sandbox.PathOf("nowhere")])).ExitCode);
        CliResult misplaced = await CliSandbox.InvokeAsync(["plugin", "remove", "Acme.Echo", "--trust"]);
        Assert.Equal(ExitCodes.Usage, misplaced.ExitCode);
        Assert.Contains("does not apply", misplaced.Err);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "frobnicate"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "list", "extra"])).ExitCode);
        Assert.Equal(ExitCodes.Success, (await CliSandbox.InvokeAsync(["plugin", "--help"])).ExitCode);
        // The old groups are gone.
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["steps", "list"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["extension", "list"])).ExitCode);
    }

    [Fact]
    public async Task List_shows_installed_plugins_the_repository_the_sources_and_offline_in_text_and_json()
    {
        Pack();
        Assert.Equal(0, (await Install("Acme.Echo", "1.0.0", trust: true)).ExitCode);

        CliResult empty = await CliSandbox.InvokeAsync(["plugin", "list", "--data", _sandbox.PathOf("elsewhere")]);
        CliResult text = await List();
        CliResult jsonResult = await List("--json");

        Assert.Equal(ExitCodes.Success, empty.ExitCode);
        Assert.Contains("no plugin installed", empty.Out);
        Assert.Contains("offline", empty.Out);
        Assert.Equal(ExitCodes.Success, text.ExitCode);
        Assert.Contains("Acme.Echo 1.0.0", text.Out);
        Assert.Contains("steps: CliEcho", text.Out);
        Assert.Contains(Path.Combine(_sandbox.Data, "plugins"), text.Out);
        Assert.Contains(RepoFolder, text.Out);
        JsonNode json = JsonNode.Parse(jsonResult.Out)!;
        Assert.Equal("Acme.Echo", json["plugins"]![0]!["id"]!.GetValue<string>());
        Assert.StartsWith("sha512-", json["plugins"]![0]!["sha512"]!.GetValue<string>());
        Assert.Equal(RepoFolder, json["repositoryDirectory"]!.GetValue<string>());
        Assert.True(json["offline"]!.GetValue<bool>());
        Assert.Empty(json["problems"]!.AsArray());
    }

    [Fact]
    public async Task Remove_makes_the_next_command_stop_loading_the_plugin()
    {
        Pack();
        Assert.Equal(0, (await Install("Acme.Echo", "1.0.0", trust: true)).ExitCode);
        string zip = _sandbox.Zip("echo.zip", EchoYaml);
        Assert.Equal(ExitCodes.Success, (await Validate(zip)).ExitCode);

        CliResult removed = await CliSandbox.InvokeAsync(["plugin", "remove", "Acme.Echo", "--data", _sandbox.Data]);
        CliResult again = await CliSandbox.InvokeAsync(["plugin", "remove", "Acme.Echo", "--data", _sandbox.Data, "--json"]);

        Assert.Equal(ExitCodes.Success, removed.ExitCode);
        Assert.Contains("removed Acme.Echo", removed.Out);
        Assert.Contains("next command", removed.Out);
        Assert.Equal(ExitCodes.ValidationFailed, again.ExitCode);
        Assert.False(JsonNode.Parse(again.Out)!["removed"]!.GetValue<bool>());
        Assert.Contains("is not installed", again.Err);
        Assert.Empty(JsonNode.Parse((await List("--json")).Out)!["plugins"]!.AsArray());
        Assert.Equal(ExitCodes.ValidationFailed, (await Validate(zip)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "remove", "bad id!", "--data", _sandbox.Data])).ExitCode);
    }

    [Fact]
    public async Task Validate_and_run_use_the_installed_plugin_in_a_later_process_and_fail_clearly_without_it()
    {
        Pack();
        string zip = _sandbox.Zip("echo.zip", EchoYaml);

        CliResult before = await Validate(zip);
        Assert.Equal(ExitCodes.ValidationFailed, before.ExitCode);
        Assert.Contains("CliEcho", before.Err);
        CliResult runBefore = await Run(zip);
        Assert.Equal(ExitCodes.ValidationFailed, runBefore.ExitCode);
        Assert.Contains("CliEcho", runBefore.Err);

        Assert.Equal(0, (await Install("Acme.Echo", "1.0.0", trust: true)).ExitCode);

        CliResult validated = await Validate(zip);
        Assert.True(validated.ExitCode == 0, validated.Err + validated.Out);
        Assert.Contains("valid", validated.Out);
        CliResult ran = await Run(zip);
        Assert.True(ran.ExitCode == 0, ran.Err + ran.Out);
        Assert.Contains("hola", ran.Out);
    }

    [Fact]
    public async Task List_steps_shows_the_plugin_steps_only_over_the_data_folder_that_has_them()
    {
        Pack();
        Assert.Equal(0, (await Install("Acme.Echo", "1.0.0", trust: true)).ExitCode);

        CliResult steps = await CliSandbox.InvokeAsync(["list-steps", "--json", "--nuget-cache", Cache, "--data", _sandbox.Data]);
        CliResult plain = await CliSandbox.InvokeAsync(["list-steps", "--nuget-cache", Cache, "--data", _sandbox.PathOf("empty-data")]);

        Assert.Equal(ExitCodes.Success, steps.ExitCode);
        Assert.Contains(JsonNode.Parse(steps.Out)!.AsArray(), s => s!["tag"]!.GetValue<string>() == "CliEcho" && s["plugin"]!["id"]!.GetValue<string>() == "Acme.Echo");
        Assert.DoesNotContain("CliEcho", plain.Out);
    }

    [Fact]
    public async Task Commands_that_only_read_leave_the_install_and_repository_folders_as_they_were()
    {
        Pack();
        Assert.Equal(0, (await Install("Acme.Echo", "1.0.0", trust: true)).ExitCode);
        string folder = InstallExample();
        string packageFile = NupkgFile("Acme.Read", "1.0.0", "read/acme.read.nupkg");
        CliResult repoAdd = await CliSandbox.InvokeAsync(["plugin", "repo", "add", packageFile, "--data", _sandbox.Data]);
        Assert.True(repoAdd.ExitCode == 0, repoAdd.Err + repoAdd.Out);
        string install = Path.Combine(_sandbox.Data, "plugins");
        DateTime written = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (string file in Directory.EnumerateFiles(install, "*", SearchOption.AllDirectories).Concat(Directory.EnumerateFiles(RepoFolder)))
        {
            File.SetLastWriteTimeUtc(file, written);
        }

        string[] beforeInstall = Snapshot(install);
        string[] beforeRepo = Snapshot(RepoFolder);
        string zip = _sandbox.Zip("echo.zip", EchoYaml);

        foreach (CliResult read in new[]
        {
            await List(),
            await List("--json"),
            await CliSandbox.InvokeAsync(["plugin", "list", "--plugins", Roots, "--nuget-cache", Cache, "--data", _sandbox.Data]),
            await CliSandbox.InvokeAsync(["plugin", "rescan", "--plugins", Roots, "--nuget-cache", Cache, "--data", _sandbox.Data]),
            await CliSandbox.InvokeAsync(["plugin", "info", "Acme.Echo", "--nuget-cache", Cache, "--data", _sandbox.Data]),
            await CliSandbox.InvokeAsync(["plugin", "info", folder]),
            await CliSandbox.InvokeAsync(["plugin", "verify", packageFile]),
            await CliSandbox.InvokeAsync(["plugin", "repo", "list", "--data", _sandbox.Data]),
            await CliSandbox.InvokeAsync(["list-steps", "--nuget-cache", Cache, "--data", _sandbox.Data]),
            await Validate(zip),
            await Run(zip)
        })
        {
            Assert.True(read.ExitCode == ExitCodes.Success, read.Err + read.Out);
        }

        Assert.Equal(beforeInstall, Snapshot(install));
        Assert.Equal(beforeRepo, Snapshot(RepoFolder));
    }

    // ── A plugin that changed ────────────────────────────────────────────────

    private void Tamper()
    {
        JsonNode file = JsonNode.Parse(File.ReadAllText(StoreFile))!;
        file["plugins"]![0]!["approvedSha512"] = "sha512-" + Convert.ToBase64String(new byte[64]);
        File.WriteAllText(StoreFile, file.ToJsonString());
    }

    [Fact]
    public async Task A_plugin_whose_approved_hash_changed_is_not_loaded_and_is_reported_everywhere()
    {
        Pack();
        Assert.Equal(0, (await Install("Acme.Echo", "1.0.0", trust: true)).ExitCode);
        string zip = _sandbox.Zip("echo.zip", EchoYaml);
        Tamper();

        CliResult validate = await Validate(zip);
        CliResult run = await Run(zip);
        CliResult strict = await CliSandbox.InvokeAsync(["list-steps", "--strict", "--nuget-cache", Cache, "--data", _sandbox.Data]);
        CliResult lax = await CliSandbox.InvokeAsync(["list-steps", "--nuget-cache", Cache, "--data", _sandbox.Data]);
        CliResult list = await List();

        Assert.Equal(ExitCodes.ValidationFailed, validate.ExitCode);
        Assert.Contains("plugin not loaded (not-approved)", validate.Err);
        Assert.Contains("plugin install Acme.Echo --version 1.0.0 --trust", validate.Err);
        Assert.Equal(ExitCodes.ValidationFailed, run.ExitCode);
        Assert.Contains("plugin not loaded (not-approved)", run.Err);
        Assert.Equal(ExitCodes.ValidationFailed, strict.ExitCode);
        Assert.Equal(ExitCodes.Success, lax.ExitCode);
        Assert.Contains("plugin not loaded", lax.Err);
        Assert.Equal(ExitCodes.ValidationFailed, list.ExitCode);
        Assert.Contains("PROBLEM (not-approved)", list.Out);
        Assert.Contains("waiting for approval", list.Out);

        CliResult approved = await Install("Acme.Echo", "1.0.0", trust: true);
        Assert.True(approved.ExitCode == 0, approved.Err + approved.Out);
        Assert.Equal(ExitCodes.Success, (await Validate(zip)).ExitCode);
    }

    [Fact]
    public async Task Trusting_one_install_does_not_approve_another_plugin_that_changed()
    {
        Pack();
        Pack("Acme.Other", tag: "CliOther", className: "CliOtherStep");
        Assert.Equal(0, (await Install("Acme.Echo", "1.0.0", trust: true)).ExitCode);
        Tamper();

        CliResult other = await Install("Acme.Other", "1.0.0", trust: true);
        JsonNode list = JsonNode.Parse((await List("--json")).Out)!;

        Assert.Equal(ExitCodes.Success, other.ExitCode);
        Assert.Contains("not-approved", other.Err);
        Assert.Contains(list["problems"]!.AsArray(), p => p!["id"]!.GetValue<string>() == "Acme.Echo" && p["code"]!.GetValue<string>() == "not-approved");
        Assert.Equal(2, list["plugins"]!.AsArray().Count);
    }

    [Fact]
    public async Task A_cache_that_no_longer_matches_its_lock_is_a_problem_and_not_loaded()
    {
        Pack();
        Assert.Equal(0, (await Install("Acme.Echo", "1.0.0", trust: true)).ExitCode);
        string nupkg = Path.Combine(Cache, "packages", "Acme.Echo", "1.0.0", "Acme.Echo.1.0.0.nupkg");
        Assert.True(File.Exists(nupkg), nupkg);
        File.AppendAllText(nupkg, "tampered");

        CliResult validate = await Validate(_sandbox.Zip("echo.zip", EchoYaml));

        Assert.Equal(ExitCodes.ValidationFailed, validate.ExitCode);
        Assert.Contains("plugin not loaded (hash-mismatch", validate.Err);
    }

    // ── A .nupkg file: install --file, repo add | list | remove ──────────────

    [Fact]
    public async Task Install_file_without_trust_copies_it_to_the_repository_and_shows_the_request_and_with_trust_installs_it()
    {
        string file = EchoNupkg("Acme.File", "1.2.0", "downloads/some other name.nupkg", "FileEcho", "FileEchoStep", out string assembly);

        CliResult shown = await CliSandbox.InvokeAsync(["plugin", "install", "--file", file, "--data", _sandbox.Data, "--nuget-cache", Cache]);

        Assert.Equal(ExitCodes.ApprovalRequired, shown.ExitCode);
        Assert.Contains("added Acme.File 1.2.0 to the local repository", shown.Out);
        Assert.Contains("Acme.File 1.2.0", shown.Out);
        Assert.Contains("Nothing was loaded and nothing was recorded", shown.Out);
        Assert.Contains("--trust", shown.Err);
        // Id and version are the nuspec's: the file in the repository has the repository's name for them.
        Assert.True(File.Exists(Path.Combine(RepoFolder, "acme.file.1.2.0.nupkg")));
        Assert.False(StepPackageTestKit.IsLoaded(assembly));
        Assert.True(!File.Exists(StoreFile) || JsonNode.Parse(File.ReadAllText(StoreFile))!["plugins"]!.AsArray().Count == 0);

        CliResult installed = await CliSandbox.InvokeAsync(["plugin", "install", "--file", file, "--trust", "--data", _sandbox.Data, "--nuget-cache", Cache]);

        Assert.True(installed.ExitCode == 0, installed.Err + installed.Out);
        Assert.Contains("is already in the local repository", installed.Out);
        Assert.Contains("installed Acme.File 1.2.0 (nuget)", installed.Out);
        Assert.Contains("step 'FileEcho'", installed.Out);
        Assert.Equal(ExitCodes.Success, (await CliSandbox.InvokeAsync(["list-steps", "--nuget-cache", Cache, "--data", _sandbox.Data])).ExitCode);
        Assert.Contains("FileEcho", (await CliSandbox.InvokeAsync(["list-steps", "--nuget-cache", Cache, "--data", _sandbox.Data])).Out);
    }

    [Fact]
    public async Task Install_file_in_json_and_the_id_only_install_from_the_repository()
    {
        string file = EchoNupkg("Acme.Repo", "1.0.0", "downloads/repo.nupkg", "RepoEcho", "RepoEchoStep", out _);
        Assert.Equal(0, (await CliSandbox.InvokeAsync(["plugin", "repo", "add", file, "--data", _sandbox.Data])).ExitCode);

        // No --version: the repository's one is the version; without it nothing says which.
        CliResult byId = await CliSandbox.InvokeAsync(["plugin", "install", "Acme.Repo", "--trust", "--json", "--data", _sandbox.Data, "--nuget-cache", Cache]);

        Assert.True(byId.ExitCode == 0, byId.Err + byId.Out);
        JsonNode json = JsonNode.Parse(byId.Out)!;
        Assert.True(json["installed"]!.GetValue<bool>());
        Assert.Equal("1.0.0", json["report"]!["version"]!.GetValue<string>());
    }

    [Fact]
    public async Task Install_file_rejects_what_is_not_a_package_and_a_changed_package_with_the_same_version_as_usage()
    {
        string notZip = _sandbox.Write("downloads/not.nupkg", "plain text");
        string first = EchoNupkg("Acme.Twice", "1.0.0", "downloads/twice-a.nupkg", "TwiceEcho", "TwiceEchoStep", out _);
        string second = EchoNupkg("Acme.Twice", "1.0.0", "downloads/twice-b.nupkg", "TwiceEcho", "TwiceEchoStep", out _);
        Assert.Equal(ExitCodes.ApprovalRequired, (await CliSandbox.InvokeAsync(["plugin", "install", "--file", first, "--data", _sandbox.Data])).ExitCode);

        CliResult invalid = await CliSandbox.InvokeAsync(["plugin", "install", "--file", notZip, "--trust", "--data", _sandbox.Data]);
        CliResult conflict = await CliSandbox.InvokeAsync(["plugin", "install", "--file", second, "--trust", "--data", _sandbox.Data]);
        CliResult missing = await CliSandbox.InvokeAsync(["plugin", "install", "--file", _sandbox.PathOf("downloads/none.nupkg"), "--data", _sandbox.Data]);

        Assert.Equal(ExitCodes.Usage, invalid.ExitCode);
        Assert.Contains("invalid_nupkg", invalid.Err);
        Assert.Equal(ExitCodes.Usage, conflict.ExitCode);
        Assert.Contains("package_conflict", conflict.Err);
        Assert.Equal(ExitCodes.Usage, missing.ExitCode);
        Assert.Single(Directory.EnumerateFiles(RepoFolder, "*.nupkg"));
        Assert.True(!File.Exists(StoreFile) || JsonNode.Parse(File.ReadAllText(StoreFile))!["plugins"]!.AsArray().Count == 0);
    }

    [Fact]
    public async Task Install_file_with_the_id_and_version_of_an_installed_plugin_but_other_bytes_is_refused_and_the_installed_copy_stays()
    {
        Pack("Acme.Same", "1.0.0", tag: "SameEcho", className: "SameEchoStep");
        Assert.Equal(0, (await Install("Acme.Same", "1.0.0", trust: true)).ExitCode);
        string installed = (string)JsonNode.Parse(File.ReadAllText(StoreFile))!["plugins"]![0]!["sha512"]!;
        string own = EchoNupkg("Acme.Same", "1.0.0", "downloads/same.nupkg", "SameEcho", "SameEchoStep", out string assembly);

        // Before: the file was added and the install reused the installed lock and cached copy, reporting success for bytes it never loaded.
        CliResult refused = await CliSandbox.InvokeAsync(["plugin", "install", "--file", own, "--trust", "--nuget-source", _feed.Folder, "--nuget-cache", Cache, "--data", _sandbox.Data]);

        Assert.Equal(ExitCodes.Usage, refused.ExitCode);
        Assert.Contains("package_conflict", refused.Err);
        Assert.Contains("another version", refused.Err);
        Assert.False(StepPackageTestKit.IsLoaded(assembly));
        Assert.False(Directory.Exists(RepoFolder) && Directory.EnumerateFiles(RepoFolder, "*.nupkg").Any());
        Assert.Equal(installed, (string)JsonNode.Parse(File.ReadAllText(StoreFile))!["plugins"]![0]!["sha512"]!);
    }

    [Fact]
    public async Task The_trust_of_install_file_approves_only_the_files_own_bytes()
    {
        InstallTrust trust = InstallTrust.ForFile("Acme.Bytes", "sha512-file", allow: true);
        trust.Armed = true;
        static AITaskAgent.NugetLoader.TrustRequest Request(string sha)
            => new("acme.bytes", "1.0.0", sha, [], [], AITaskAgent.NugetLoader.TrustRequestKind.Install) { Origin = AITaskAgent.NugetLoader.PluginOrigin.Nuget };

        Assert.True(await trust.ApproveAsync(Request("sha512-file"), CancellationToken.None));
        Assert.False(await trust.ApproveAsync(Request("sha512-cached-copy"), CancellationToken.None));
    }

    [Fact]
    public async Task Repo_add_list_and_remove_manage_the_files_and_install_nothing()
    {
        string a = NupkgFile("Acme.A", "1.0.0", "downloads/a.nupkg");
        string b = NupkgFile("Acme.B", "2.0.0", "downloads/b.nupkg");

        CliResult added = await CliSandbox.InvokeAsync(["plugin", "repo", "add", a, "--data", _sandbox.Data]);
        CliResult again = await CliSandbox.InvokeAsync(["plugin", "repo", "add", a, "--data", _sandbox.Data, "--json"]);
        CliResult list = await CliSandbox.InvokeAsync(["plugin", "repo", "list", "--data", _sandbox.Data]);

        Assert.Equal(ExitCodes.Success, added.ExitCode);
        Assert.Contains("added: Acme.A 1.0.0", added.Out);
        Assert.Contains("Nothing was installed or loaded", added.Out);
        Assert.True(JsonNode.Parse(again.Out)!["alreadyPresent"]!.GetValue<bool>());
        Assert.Contains("Acme.A 1.0.0", list.Out);
        Assert.Contains(RepoFolder, list.Out);
        Assert.Empty(JsonNode.Parse((await List("--json")).Out)!["plugins"]!.AsArray());
        Assert.False(File.Exists(StoreFile));

        // A folder: each file on its own; one that is not a package makes the exit 1 and does not stop the rest.
        string folder = Path.GetDirectoryName(b)!;
        _sandbox.Write("downloads/broken.nupkg", "plain text");
        CliResult imported = await CliSandbox.InvokeAsync(["plugin", "repo", "add", folder, "--data", _sandbox.Data]);
        Assert.Equal(ExitCodes.ValidationFailed, imported.ExitCode);
        Assert.Contains("added: Acme.B 2.0.0", imported.Out);
        Assert.Contains("broken.nupkg (invalid_nupkg)", imported.Out);
        Assert.Contains("REFUSED", imported.Out);
        JsonNode repo = JsonNode.Parse((await CliSandbox.InvokeAsync(["plugin", "repo", "list", "--json", "--data", _sandbox.Data])).Out)!;
        Assert.Equal(["Acme.A", "Acme.B"], repo["packages"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).Order());

        CliResult removed = await CliSandbox.InvokeAsync(["plugin", "repo", "remove", "Acme.A", "--version", "1.0.0", "--data", _sandbox.Data]);
        CliResult gone = await CliSandbox.InvokeAsync(["plugin", "repo", "remove", "Acme.A", "--version", "1.0.0", "--data", _sandbox.Data]);
        Assert.Equal(ExitCodes.Success, removed.ExitCode);
        Assert.Equal(ExitCodes.ValidationFailed, gone.ExitCode);
        Assert.Contains("is not in the local repository", gone.Err);
        Assert.Equal(["acme.b.2.0.0.nupkg"], Directory.EnumerateFiles(RepoFolder, "*.nupkg").Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task Repo_commands_reject_bad_usage()
    {
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "repo"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "repo", "frobnicate"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "repo", "add", "--data", _sandbox.Data])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "repo", "add", _sandbox.PathOf("none.nupkg"), "--data", _sandbox.Data])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "repo", "list", "extra", "--data", _sandbox.Data])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "repo", "remove", "Acme.A", "--data", _sandbox.Data])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "repo", "remove", "bad id!", "--version", "1.0.0", "--data", _sandbox.Data])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["plugin", "repo", "list", "--trust", "--data", _sandbox.Data])).ExitCode);
        Assert.False(Directory.Exists(RepoFolder));
    }

    [Fact]
    public async Task Without_workspace_or_data_the_repository_and_the_plugins_live_in_the_default_data_folder()
    {
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkflowDesigner", "data");

        Assert.Equal(expected, CliHost.DefaultDataDirectory());
        await using CliHost host = CliHost.Open(workspace: null, data: _sandbox.Data, pluginTrust: AITaskAgent.NugetLoader.NeverTrust.Instance);
        // Same layout under the default folder: <data>/nuget-repo and <data>/plugins (this host points at the sandbox so nothing of the user's is touched).
        Assert.Equal(RepoFolder, host.Plugins!.Repository.Folder);
        Assert.Equal(Path.Combine(_sandbox.Data, "plugins"), Path.GetFullPath(host.Plugins.LoaderOptions.InstallDirectory));
        Assert.Equal(Path.Combine(expected, "nuget-repo"), Path.Combine(CliHost.DefaultDataDirectory(), "nuget-repo"));
    }
}
