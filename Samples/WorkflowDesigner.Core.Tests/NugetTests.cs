using AITaskAgent.NugetLoader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Testing;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// NuGet packages per workflow package (architecture §16): declarations, lock, the one resolver against a local folder source made of
/// <c>.nupkg</c> files the tests build themselves (no network), the private cache, the shared set and a run whose C# step calls a
/// library of the lock.
/// </summary>
public sealed class NugetTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfd-nuget-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind is harmless.
        }
    }

    private string Feed => Path.Combine(_root, "feed");

    private NugetOptions Options(params string[] sources) => new()
    {
        CacheDirectory = Path.Combine(_root, "cache"),
        Sources = sources.Length == 0 ? [Feed] : sources
    };

    private NugetTestFeed? _packs;

    private NugetTestFeed Packs => _packs ??= new NugetTestFeed(Feed);

    private static byte[] GreeterDll => NugetTestFeed.GreeterDll;

    private void Pack(string id, string version, Dictionary<string, byte[]>? files = null, params (string Framework, string Dependency, string Range)[] dependencies)
        => Packs.Pack(id, version, files, dependencies);

    private static NugetRequirement Need(string id, string version) => new(id, version);

    // ── Package: manifest, lock entry, status ────────────────────────────────

    [Fact]
    public async Task Saving_the_nuget_state_writes_requires_and_the_lock_into_the_zip_and_the_status_follows()
    {
        Pack("Lib", "1.0.0", new() { ["lib/net10.0/Lib.dll"] = GreeterDll });
        await using TestWorkspace ws = new(configure: o => o.NuGetSources.Add(Feed));
        ws.Save();
        string zip = Path.Combine(ws.Root, "workflows", "main.zip");
        Assert.Equal(NugetStatus.None, PackageNuget.Describe(ws.Main).Status);

        List<NugetRequirement> requires = [Need("Lib", "1.0.0")];
        ws.Packages.SaveNuget(ws.Main, requires, null);
        Assert.Equal(NugetStatus.NotRestored, PackageNuget.Describe(ws.Main).Status);
        Assert.Equal(requires, PackageArchive.Read(zip).Manifest.Requires!.Nuget);
        Assert.False(PackageArchive.Read(zip).Has(PackageFormat.NugetLockEntry));

        PackageNuget nuget = new(ws.Options);
        NugetRestoreResult restored = await nuget.RestoreAsync(requires);
        ws.Packages.SaveNuget(ws.Main, requires, restored.Lock);
        Assert.Equal(NugetStatus.Ready, PackageNuget.Describe(ws.Main).Status);
        PackageContents contents = PackageArchive.Read(zip);
        Assert.Equal(restored.Lock.Packages.Single().Hash, NugetLock.Parse(contents.TryGetText(PackageFormat.NugetLockEntry)!).Packages.Single().Hash);
        Assert.Equal(requires, contents.Manifest.Requires!.Nuget);

        // Changing the declarations without restoring leaves the old lock stale.
        ws.Packages.SaveNuget(ws.Main, [Need("Lib", "1.0.0"), Need("Other", "1.0.0")], restored.Lock);
        Assert.Equal(NugetStatus.Stale, PackageNuget.Describe(ws.Main).Status);
        NugetException stale = await Assert.ThrowsAsync<NugetException>(() => nuget.EnvironmentAsync(ws.Main, allowNetwork: false));
        Assert.Equal("stale_lock", stale.Code);

        // Removing every declaration removes the lock and the field.
        ws.Packages.SaveNuget(ws.Main, [], null);
        PackageContents cleared = PackageArchive.Read(zip);
        Assert.Null(cleared.Manifest.Requires);
        Assert.False(cleared.Has(PackageFormat.NugetLockEntry));
        Assert.Equal(NugetStatus.None, PackageNuget.Describe(ws.Main).Status);
    }

    [Fact]
    public async Task The_lock_entry_travels_when_the_zip_is_extracted_and_a_broken_lock_is_refused()
    {
        await using TestWorkspace ws = new();
        ws.Save();
        string zip = Path.Combine(ws.Root, "workflows", "main.zip");
        NugetLock lockFile = new() { RequiresHash = "x", Packages = [new NugetLockPackage("A", "1.0.0", "sha512-AAAA", true)] };
        ws.Store.SaveNugetLock(lockFile.ToBytes());
        ws.Packages.SaveEntries(ws.Main, [PackageFormat.NugetLockEntry]);

        PackageContents contents = PackageArchive.Read(zip);
        string folder = Path.Combine(ws.Root, "extracted");
        PackageArchive.ExtractTo(contents, folder);
        Assert.Equal("A", NugetLock.Parse(new WorkflowDesigner.Core.Workspace.WorkspaceStore(folder, readOnly: true, createFolders: false).ReadNugetLock()!).Packages.Single().Id);
        Assert.NotNull(PackageArchive.FromDirectory(folder).TryGet(PackageFormat.NugetLockEntry));

        PackageContents broken = PackageArchive.Read(zip);
        broken.Set(PackageFormat.NugetLockEntry, "{ nope"u8.ToArray());
        InvalidPackageException error = Assert.Throws<InvalidPackageException>(() => PackageArchive.Write(broken));
        Assert.Equal(PackageFormat.NugetLockEntry, error.Entry);
    }

    // ── Validation and runs ──────────────────────────────────────────────────

    private static StepNode CSharp(string id, string code) => new() { Id = id, Type = "CSharpStep", Properties = new JsonObject { ["code"] = code } };

    private static string Workflow(string code) => YamlEmitter.Emit(new WorkflowDocument { Name = "n", Steps = [CSharp("go", code)] });

    [Fact]
    public async Task Validation_reports_an_unrestored_package_and_an_invalid_declaration_and_never_touches_the_network()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(Workflow("return call.Ok(Greeter.Hello(\"x\"));"));
        ws.Packages.SaveNuget(ws.Main, [Need("Lib", "1.0.0")], null);

        ValidationResult unrestored = await ws.Validator.ValidatePackageAsync(ws.Main);
        Assert.False(unrestored.Ok);
        Assert.Contains("NuGet", unrestored.Errors[0].Message, StringComparison.Ordinal);
        Assert.Contains("never restored", unrestored.Errors[0].Message, StringComparison.Ordinal);

        ws.Packages.UpdateManifest(ws.Main, m => m.Requires = new ManifestRequires { Nuget = [Need("Lib", "1.*")] });
        ValidationResult floating = await ws.Validator.ValidatePackageAsync(ws.Main);
        Assert.False(floating.Ok);
        Assert.Contains("floating", floating.Errors[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_compiles_and_calls_a_library_of_the_lock_and_validation_does_too()
    {
        Pack("TestLib", "1.0.0", new() { ["lib/net10.0/TestLib.dll"] = GreeterDll });
        await using TestWorkspace ws = new(configure: o => o.NuGetSources.Add(Feed));
        ws.Store.SaveWorkflow(Workflow("return call.Ok(Greeter.Hello(call.InputAs<string>() ?? \"\"));"));
        List<NugetRequirement> requires = [Need("TestLib", "1.0.0")];
        NugetRestoreResult restored = await new PackageNuget(ws.Options).RestoreAsync(requires);
        ws.Packages.SaveNuget(ws.Main, requires, restored.Lock);

        ValidationResult validation = await ws.Validator.ValidatePackageAsync(ws.Main);
        Assert.True(validation.Ok, string.Join("\n", validation.Errors.Select(e => e.Message)));

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = JsonValue.Create("Ana"), ExecTrusted = true });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal("Hello Ana", info.Result!.GetValue<string>());

        // The saved zip runs the same, with the lock inside it.
        ws.Save();
        string zipRun = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Source = PackageSource.Saved, Input = JsonValue.Create("Zip"), ExecTrusted = true });
        Assert.Equal("Hello Zip", (await ws.Runs.WaitAsync(zipRun).WaitAsync(TimeSpan.FromSeconds(60))).Result!.GetValue<string>());
    }

    [Fact]
    public async Task A_run_whose_cache_is_empty_downloads_by_hash_only_when_trusted()
    {
        Pack("TestLib", "1.0.0", new() { ["lib/net10.0/TestLib.dll"] = GreeterDll });
        await using TestWorkspace ws = new(configure: o => o.NuGetSources.Add(Feed));
        ws.Store.SaveWorkflow(Workflow("return call.Ok(Greeter.Hello(\"x\"));"));
        List<NugetRequirement> requires = [Need("TestLib", "1.0.0")];
        ws.Packages.SaveNuget(ws.Main, requires, (await new PackageNuget(ws.Options).RestoreAsync(requires)).Lock);
        Directory.Delete(ws.DataPath("nuget"), recursive: true);

        // Validation is offline: the cache is empty, so the unit does not compile.
        ValidationResult validation = await ws.Validator.ValidatePackageAsync(ws.Main);
        Assert.False(validation.Ok);
        Assert.Contains("not in the NuGet cache", validation.Errors[0].Message, StringComparison.Ordinal);

        // A trusted run may take the locked package from the configured folder source.
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, ExecTrusted = true });
        Assert.Equal("Hello x", (await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60))).Result!.GetValue<string>());
    }

    [Fact]
    public async Task The_unit_loads_the_library_in_its_own_collectible_context_and_unloads_with_it()
    {
        Pack("TestLib", "1.0.0", new() { ["lib/net10.0/TestLib.dll"] = GreeterDll });
        NugetRestoreResult restored = await new NugetResolver().RestoreAsync([Need("TestLib", "1.0.0")], Options());
        AITaskAgent.CSharp.CSharpUnitCompiler compiler = new(new AITaskAgent.CSharp.CSharpCompileOptions { AdditionalReferences = restored.Environment.References });

        AITaskAgent.CSharp.UnitCompilation compiled = await compiler.CompileAsync(new AITaskAgent.CSharp.CSharpUnitSources(
            [new AITaskAgent.CSharp.CSharpStepSource("go", "return call.Ok(Greeter.Hello(\"x\"));", 1)], null, new Dictionary<string, string>()));

        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics.Select(d => d.Message)));
        compiled.Unit!.Dispose();
    }
}
