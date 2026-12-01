using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The JavaScript side of a package in the designer (architecture §18): libraries as entries of the zip, the request for host
/// functions in the manifest, static checks, and the grant of a trusted run. Real worker, no LLM.
/// </summary>
[Collection("ScriptWorker")]
public sealed class ScriptLibrariesTests
{
    private const string TextLib = "exports.shout = function (s) { return String(s).toUpperCase() + '!'; };";

    private static StepNode Script(string id, string script, string[]? uses = null, string[]? allow = null)
    {
        JsonObject properties = new() { ["script"] = script, ["timeoutMs"] = 20000 };
        if (uses != null)
        {
            properties["uses"] = new JsonArray([.. uses.Select(u => (JsonNode?)JsonValue.Create(u))]);
        }

        if (allow != null)
        {
            properties["allow"] = new JsonArray([.. allow.Select(u => (JsonNode?)JsonValue.Create(u))]);
        }

        return new StepNode { Id = id, Type = "ScriptStep", Properties = properties };
    }

    private static WorkflowDocument Document(params StepNode[] steps) => new() { Name = "js", Steps = [.. steps] };

    private static async Task<RunInfo> RunAsync(TestWorkspace ws, bool trusted, JsonNode? input = null)
    {
        string id = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = input, ExecTrusted = trusted });
        return await ws.Runs.WaitAsync(id).WaitAsync(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task Libraries_travel_in_the_zip_and_the_manifest_follows_them()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(Script("s", "return 1;"))));
        ws.Save();
        string zip = Path.Combine(ws.Root, "workflows", "main.zip");
        Assert.Null(PackageArchive.Read(zip).Manifest.Scripts);

        ws.Store.SaveScript("text", TextLib);
        ws.Packages.SaveEntries(ws.Main, ["scripts/text.js"]);

        PackageContents contents = PackageArchive.Read(zip);
        Assert.Equal(TextLib, contents.TryGetText("scripts/text.js"));
        ManifestScript entry = Assert.Single(contents.Manifest.Scripts!);
        Assert.Equal("text", entry.Name);
        Assert.Equal("scripts/text.js", entry.File);
        Assert.Equal(PackageArchive.Sha256Of(System.Text.Encoding.UTF8.GetBytes(TextLib)), entry.Sha256);

        string folder = Path.Combine(ws.Root, "extracted");
        PackageArchive.ExtractTo(contents, folder);
        Assert.Equal(TextLib, PackageArchive.FromDirectory(folder).TryGetText("scripts/text.js"));
        Assert.Equal(["text"], new WorkflowDesigner.Core.Workspace.WorkspaceStore(folder, readOnly: true, createFolders: false).ListScripts());

        ws.Store.DeleteScript("text");
        ws.Packages.SaveEntries(ws.Main, [], ["scripts/text.js"]);
        Assert.Null(PackageArchive.Read(zip).Manifest.Scripts);
        Assert.False(PackageArchive.Read(zip).Has("scripts/text.js"));
    }

    [Fact]
    public async Task A_library_name_must_be_a_valid_name()
    {
        await using TestWorkspace ws = new();

        Assert.Throws<ArgumentException>(() => ws.Store.SaveScript("../evil", "x"));
        Assert.Throws<ArgumentException>(() => ws.Store.SaveScript("a b", "x"));
        Assert.Null(ws.Store.ReadScript("../evil"));
        Assert.False(ws.Store.DeleteScript("../evil"));
    }

    [Fact]
    public async Task The_host_function_request_is_kept_in_the_manifest_and_an_empty_one_removes_it()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(Script("s", "return 1;"))));
        ws.Save();
        string zip = Path.Combine(ws.Root, "workflows", "main.zip");

        ws.Packages.SaveScriptHost(ws.Main, ["file.readText", "config.get", "config.get"]);

        Assert.Equal(["config.get", "file.readText"], PackageArchive.Read(zip).Manifest.Requires!.HostFunctions);
        Assert.Equal(["config.get", "file.readText"], PackageScripts.Requested(ws.Main.Manifest));

        ws.Packages.SaveScriptHost(ws.Main, []);

        Assert.Null(PackageArchive.Read(zip).Manifest.Requires);
    }

    [Fact]
    public async Task Describe_lists_libraries_with_hash_and_requests_with_what_the_host_would_grant()
    {
        await using TestWorkspace ws = new(configure: o => o.ScriptGrantableFunctions = ["config.get"]);
        ws.Store.SaveScript("text", TextLib + "\r\n");
        ws.Packages.SaveScriptHost(ws.Main, ["config.get", "file.readText", "nothing.here"]);

        PackageScriptInfo info = PackageScripts.Describe(ws.Options, ws.Main);

        ScriptLibrarySummary lib = Assert.Single(info.Libraries);
        Assert.Equal(1, lib.LineCount);
        Assert.DoesNotContain('\r', lib.Code);
        Assert.Equal(["config.get", "file.readText", "nothing.here"], info.HostFunctions.Select(f => f.Name).ToArray());
        Assert.Equal([true, false, false], info.HostFunctions.Select(f => f.Granted).ToArray());
        Assert.NotNull(info.HostFunctions[0].Description);
        Assert.Contains($"lib:text:{lib.Sha256}", info.Canonical());
        Assert.Contains("host:file.readText", info.Canonical());
        Assert.False(info.IsEmpty);
    }

    [Fact]
    public async Task Validation_reports_unknown_names_a_missing_request_and_syntax_errors_in_the_right_place()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveScript("good", TextLib);
        ws.Store.SaveScript("broken", "exports.x = 1;\nexports.y = (;\n");
        WorkflowDocument document = Document(
            Script("a", "return require('good').shout('x');", uses: ["good"]),
            Script("b", "return 1;", uses: ["ghost"]),
            Script("c", "return host.config.get('x');", allow: ["config.get"]),
            Script("d", "var a = 1;\nvar b = ;\nreturn a;"));

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, document);

        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.StepId == "b" && e.Message.Contains("'ghost'") && e.Code == "script_library_unknown");
        Assert.Contains(result.Errors, e => e.File == "scripts/broken.js" && e.Code == "script_syntax");
        WorkflowError syntax = Assert.Single(result.Errors, e => e.StepId == "d");
        Assert.Equal("script_syntax", syntax.Code);
        Assert.Equal(2, syntax.CodeLine);
        Assert.Contains(result.Warnings, w => w.StepId == "c" && w.Message.Contains("the package does not ask for it"));
        Assert.DoesNotContain(result.Errors, e => e.StepId is "a" or "c");
    }

    [Fact]
    public async Task A_package_that_asks_and_a_host_that_allows_leave_no_warning()
    {
        await using TestWorkspace ws = new();
        ws.Packages.SaveScriptHost(ws.Main, ["config.get"]);
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(Script("c", "return host.config.get('x');", allow: ["config.get"]))));

        ValidationResult result = await ws.Validator.ValidatePackageAsync(ws.Main);

        Assert.True(result.Ok, string.Join("\n", result.Errors.Select(e => e.Message)));
        Assert.DoesNotContain(result.Warnings, w => w.Message.Contains("not granted"));
    }

    [Fact]
    public async Task A_library_runs_without_trust_because_it_is_sandboxed_javascript()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveScript("text", TextLib);
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(Script("go", "return require('text').shout(input);", uses: ["text"]))));

        RunInfo info = await RunAsync(ws, trusted: false, JsonValue.Create("hola"));

        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal("HOLA!", info.Result!.GetValue<string>());
    }

    [Fact]
    public async Task Host_functions_are_granted_only_to_a_trusted_run_of_a_package_that_asks_and_a_host_that_allows()
    {
        await using TestWorkspace ws = new();
        ws.Environment.Save(new JsonObject { ["Script"] = new JsonObject { ["Config"] = new JsonObject { ["region"] = "eu" } } });
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(Script("go", "return host.config.get('region');", allow: ["config.get"]))));

        // Not asked for in the manifest: refused even when trusted.
        RunInfo notAsked = await RunAsync(ws, trusted: true);
        Assert.Equal(RunStatuses.Failed, notAsked.Status);
        Assert.Contains("not granted", notAsked.Error);

        ws.Packages.SaveScriptHost(ws.Main, ["config.get"]);

        // Asked for but the run is not trusted: refused.
        RunInfo untrusted = await RunAsync(ws, trusted: false);
        Assert.Equal(RunStatuses.Failed, untrusted.Status);
        Assert.Contains("not granted", untrusted.Error);

        RunInfo granted = await RunAsync(ws, trusted: true);
        Assert.Equal(RunStatuses.Completed, granted.Status);
        Assert.Equal("eu", granted.Result!.GetValue<string>());
    }

    [Fact]
    public async Task The_host_decides_which_requests_it_grants()
    {
        await using TestWorkspace ws = new(configure: o => o.ScriptGrantableFunctions = []);
        ws.Packages.SaveScriptHost(ws.Main, ["config.get"]);
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(Script("go", "return host.config.get('region');", allow: ["config.get"]))));

        RunInfo info = await RunAsync(ws, trusted: true);

        Assert.Equal(RunStatuses.Failed, info.Status);
        Assert.Contains("not granted", info.Error);
    }

    [Fact]
    public async Task File_read_text_reads_only_under_the_roots_of_the_host_not_of_the_package()
    {
        string data = Path.Combine(Path.GetTempPath(), "wfd-js-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "note.txt"), "from the host root");
        try
        {
            await using TestWorkspace ws = new(configure: o => o.ScriptFileRoots = [data]);
            ws.Packages.SaveScriptHost(ws.Main, ["file.readText"]);
            ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(Script(
                "go", "var r = { ok: host.file.readText('note.txt') }; try { host.file.readText('../escape.txt'); r.escape = 'read'; } catch (e) { r.escape = 'refused'; } return r;",
                allow: ["file.readText"]))));

            RunInfo info = await RunAsync(ws, trusted: true);

            Assert.Equal(RunStatuses.Completed, info.Status);
            Assert.Equal("from the host root", info.Result!["ok"]!.GetValue<string>());
            Assert.Equal("refused", info.Result["escape"]!.GetValue<string>());
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public async Task A_script_can_queue_a_step_and_the_run_executes_it()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(Script(
            "planner", "nextStep({ type: 'ScriptStep', id: 'child', script: 'return { from: input.who, extra: true };' }); return { who: 'planner' };"))));

        RunInfo info = await RunAsync(ws, trusted: false);

        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal("planner", info.Result!["from"]!.GetValue<string>());
        Assert.True(info.Result["extra"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_script_config_section_is_reserved_and_not_read_as_a_provider()
    {
        await using TestWorkspace ws = new();

        Assert.Contains("Script", WorkflowDesigner.Core.Workspace.EnvironmentSections.Names);
    }
}
