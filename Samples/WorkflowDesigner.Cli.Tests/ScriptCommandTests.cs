using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>
/// The JavaScript of a package in the CLI (architecture §18.5): <c>package info</c> lists libraries and what the package asks of the host,
/// <c>validate</c> and <c>run</c> announce them on stderr, <c>run</c> grants what the package asks and the host allows (it always trusts
/// the package it is given), and <c>--script-root</c> is the only way a script reads a file.
/// </summary>
[Collection("ScriptWorker")]
public sealed class ScriptCommandTests : IDisposable
{
    private const string TextLib = "exports.shout = function (s) { return String(s).toUpperCase() + '!'; };";

    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private static string Yaml(string script, string extra = "")
        => "name: js\nsteps:\n  - id: go\n    type: ScriptStep\n" + extra + "    timeoutMs: 20000\n    script: |\n"
           + string.Join('\n', script.Split('\n').Select(l => "      " + l)) + "\n";

    private string Zip(string name, string yaml, string[]? asks = null, bool library = true, string? config = null)
    {
        var contents = CliSandbox.Package(Path.GetFileNameWithoutExtension(name), yaml);
        if (config != null)
        {
            contents.SetText(PackageFormat.ConfigEntry, config);
        }

        if (library)
        {
            contents.SetText("scripts/text.js", TextLib);
        }

        if (asks != null)
        {
            var manifest = contents.Manifest.Clone();
            manifest.Requires = new ManifestRequires { HostFunctions = [.. asks] };
            contents.SetManifest(manifest);
        }

        var path = _sandbox.PathOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, PackageArchive.Write(contents));
        return path;
    }

    private Task<CliResult> Cli(params string[] args) => CliSandbox.InvokeAsync([.. args, "--data", _sandbox.Data]);

    [Fact]
    public async Task Package_info_lists_libraries_and_the_request_and_never_prints_the_code()
    {
        var zip = Zip("js.zip", Yaml("return 1;"), asks: ["file.readText", "net.fetch"]);

        var text = await CliSandbox.InvokeAsync(["package", "info", zip]);

        Assert.True(text.ExitCode == 0, text.Err);
        Assert.Matches(@"scripts:\s+library 'text', 1 line\(s\), sandboxed \(sha256 [0-9a-f]{12}\)", text.Out);
        Assert.Matches(@"scripts:\s+asks for host function 'file\.readText' \(this host grants it to a trusted run\)", text.Out);
        Assert.Matches(@"scripts:\s+asks for host function 'net\.fetch' \(this host does not grant it\)", text.Out);
        Assert.DoesNotContain("toUpperCase", text.Out);

        var json = JsonNode.Parse((await CliSandbox.InvokeAsync(["package", "info", zip, "--json"])).Out)!;
        Assert.Equal("text", json["scripts"]!["libraries"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(64, json["scripts"]!["libraries"]![0]!["sha256"]!.GetValue<string>().Length);
        Assert.True(json["scripts"]!["hostFunctions"]![0]!["granted"]!.GetValue<bool>());
        Assert.False(json["scripts"]!["hostFunctions"]![1]!["granted"]!.GetValue<bool>());

        var plain = await CliSandbox.InvokeAsync(["package", "info", Zip("plain.zip", Yaml("return 1;"), library: false)]);
        Assert.Contains("scripts:     (none)", plain.Out);
    }

    [Fact]
    public async Task Validate_announces_libraries_and_requests_on_stderr_and_checks_names_and_syntax()
    {
        var ok = await CliSandbox.InvokeAsync(["validate", Zip("ok.zip", Yaml("return require('text').shout('x');", "    uses: [text]\n    allow: [config.get]\n"), asks: ["config.get"])]);

        Assert.True(ok.ExitCode == 0, ok.Err);
        Assert.Contains("warning: this package carries JavaScript library 'text'", ok.Err);
        Assert.Contains("warning: this package's scripts may call host function 'config.get' (granted by this host)", ok.Err);

        var bad = await CliSandbox.InvokeAsync(["validate", Zip("bad.zip", Yaml("var a = ;", "    uses: [ghost]\n"), library: false)]);

        Assert.NotEqual(0, bad.ExitCode);
        Assert.Contains("'ghost'", bad.Err);
    }

    [Fact]
    public async Task Run_uses_a_library_without_anything_asked_of_the_host()
    {
        var run = await Cli(
            "run", Zip("lib.zip", Yaml("return require('text').shout(input);", "    uses: [text]\n")), "--input-json", "\"hola\"", "--events", "none");

        Assert.True(run.ExitCode == 0, run.Err);
        Assert.Contains("warning: this package carries JavaScript library 'text'", run.Err);
        var state = JsonNode.Parse(run.Out)!;
        Assert.Equal("completed", state["status"]!.GetValue<string>());
        Assert.Equal("HOLA!", state["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task Run_grants_what_the_package_asks_for_and_the_host_allows()
    {
        var zip = Zip(
            "cfg.zip", Yaml("return host.config.get('region');", "    allow: [config.get]\n"), asks: ["config.get"], library: false,
            config: """{ "Providers": {}, "Profiles": {}, "Script": { "Config": { "region": "eu" } } }""");

        var run = await Cli("run", zip, "--events", "none");

        Assert.True(run.ExitCode == 0, run.Err);
        Assert.Contains("may call host function 'config.get' (granted by this host)", run.Err);
        Assert.Equal("eu", JsonNode.Parse(run.Out)!["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task Run_fails_when_a_step_allows_what_the_package_did_not_ask_for()
    {
        var zip = Zip("noask.zip", Yaml("return host.config.get('region');", "    allow: [config.get]\n"), library: false);

        var run = await Cli("run", zip, "--events", "none");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("not granted", run.Out + run.Err);
    }

    [Fact]
    public async Task File_read_text_needs_a_script_root_from_the_command_line()
    {
        var folder = Path.Combine(_sandbox.Data, "..", "js-root-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "note.txt"), "from the root");
        try
        {
            var zip = Zip("file.zip", Yaml("return host.file.readText('note.txt');", "    allow: [file.readText]\n"), asks: ["file.readText"], library: false);

            var without = await Cli("run", zip, "--events", "none");
            Assert.NotEqual(0, without.ExitCode);
            Assert.Contains("outside the folders", without.Out + without.Err);

            var with = await Cli("run", zip, "--events", "none", "--script-root", folder);
            Assert.True(with.ExitCode == 0, with.Err);
            Assert.Equal("from the root", JsonNode.Parse(with.Out)!["result"]!.GetValue<string>());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
