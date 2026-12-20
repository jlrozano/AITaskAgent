using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Cli.Tests;

/// <summary><c>package info|unpack|pack|export-yaml|new-id</c> (strip-secrets and rekey have their own tests in <see cref="SecretsCommandTests"/>).</summary>
public sealed class PackageCommandTests : IDisposable
{
    private const string HeaderSecret = "Bearer-token-HEADER-SECRET-123";
    private const string EnvSecret = "env-value-SECRET-456";
    private const string UrlToken = "url-token-SECRET-789";
    private const string KeySecret = "sk-literal-KEY-SECRET-000";

    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private static string RichConfig() => $$"""
        {
          "Providers": {
            "GoogleBase": { "ServiceType": "gemini", "BaseUrl": "https://example.test/v1/", "ApiKey": "{{KeySecret}}" },
            "Router": { "ServiceType": "openrouter", "BaseUrl": "https://router.test/v1", "ApiKey": "${ROUTER_KEY}" },
            "Old": { "ServiceType": "openai", "BaseUrl": "https://old.test/v1", "ApiKey": "enc:v1:AAAA" }
          },
          "Profiles": { "Writers": { "Provider": "GoogleBase", "Model": "m" } },
          "DefaultProfile": "Writers",
          "Storage": { "Context": { "Type": "file", "Directory": "contexts" }, "Conversation": { "Type": "memory" } },
          "FileTools": { "Enabled": true, "RootDirectory": "", "AdditionalAllowedDirectories": [ "${HOME}/wd-files", "D:/shared" ] },
          "Mcp": [
            { "Name": "local-files", "TransportType": "Stdio", "Command": "npx", "Arguments": [ "-y", "files-server" ],
              "EnvironmentVariables": { "API_TOKEN": "{{EnvSecret}}" } },
            { "Name": "remote", "TransportType": "StreamableHttp", "Url": "https://mcp.test/api?token={{UrlToken}}",
              "Headers": { "Authorization": "{{HeaderSecret}}" } }
          ]
        }
        """;

    private string RichZip() => _sandbox.Zip(
        "rich.zip", Yaml.Double, RichConfig(), Yaml.Schemas, new Dictionary<string, string> { ["greeter"] = "Hello {{input.name}}" });

    // ── info ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Info_shows_the_manifest_the_mcp_stdio_process_and_the_filetools_folders_without_any_secret()
    {
        var result = await CliSandbox.InvokeAsync(["package", "info", RichZip()]);

        Assert.True(result.ExitCode == 0, result.Err);
        var all = result.Out + result.Err;
        Assert.Contains("rich", result.Out);
        Assert.Matches("id: +[0-9a-f]{32}", result.Out);
        Assert.Contains("2 step(s): ScriptStep", result.Out);
        Assert.Contains("Approval", result.Out);
        Assert.Contains("greeter", result.Out);
        Assert.Contains("GoogleBase [gemini, key: literal]", result.Out);
        Assert.Contains("Router [openrouter, key: variable]", result.Out);
        Assert.Contains("Old [openai, key: enc:v1]", result.Out);
        Assert.Contains("context file (contexts)", result.Out);
        Assert.Contains("${HOME}/wd-files; D:/shared", result.Out);
        Assert.Contains("local-files (Stdio) starts a local process: npx -y files-server [secrets: API_TOKEN]", result.Out);
        Assert.Contains("remote (StreamableHttp) https://mcp.test/api [secrets: Authorization]", result.Out);
        Assert.Contains("warning: this package starts the MCP server 'local-files'", result.Out);
        foreach (var secret in new[] { HeaderSecret, EnvSecret, UrlToken, KeySecret })
        {
            Assert.DoesNotContain(secret, all);
        }
    }

    [Fact]
    public async Task Info_json_has_the_same_facts_and_no_secrets()
    {
        var result = await CliSandbox.InvokeAsync(["package", "info", RichZip(), "--json"]);

        Assert.True(result.ExitCode == 0, result.Err);
        var info = JsonNode.Parse(result.Out)!;
        Assert.Equal("workflow", info["kind"]!.GetValue<string>());
        Assert.Equal(2, info["workflow"]!["steps"]!.GetValue<int>());
        var mcp = info["mcp"]!.AsArray();
        Assert.Equal("Stdio", mcp[0]!["transport"]!.GetValue<string>());
        Assert.Equal("npx", mcp[0]!["command"]!.GetValue<string>());
        Assert.Equal("https://mcp.test/api", mcp[1]!["url"]!.GetValue<string>());
        Assert.Equal(2, info["fileTools"]!["additionalAllowedDirectories"]!.AsArray().Count);
        Assert.Contains(info["entries"]!.AsArray(), e => e!["name"]!.GetValue<string>() == "schemas/Approval.json");
        foreach (var secret in new[] { HeaderSecret, EnvSecret, UrlToken, KeySecret })
        {
            Assert.DoesNotContain(secret, result.Out + result.Err);
        }
    }

    [Fact]
    public async Task Info_reads_an_unpacked_folder_too_and_rejects_what_is_not_a_package()
    {
        var folder = _sandbox.PathOf("dump");
        await CliSandbox.InvokeAsync(["package", "unpack", RichZip(), "-o", folder]);

        Assert.Equal(0, (await CliSandbox.InvokeAsync(["package", "info", folder])).ExitCode);

        var notAPackage = _sandbox.Write("plain/readme.txt", "x");
        var folderResult = await CliSandbox.InvokeAsync(["package", "info", Path.GetDirectoryName(notAPackage)!]);
        Assert.Equal(ExitCodes.Usage, folderResult.ExitCode);
        Assert.Contains("package rejected", folderResult.Err);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["package", "info", _sandbox.PathOf("missing.zip")])).ExitCode);
    }

    // ── unpack / pack ───────────────────────────────────────────────────────

    [Fact]
    public async Task Unpack_then_pack_rebuilds_the_same_zip_byte_for_byte()
    {
        var zip = RichZip();
        var folder = _sandbox.PathOf("dump");

        var unpack = await CliSandbox.InvokeAsync(["package", "unpack", zip, "-o", folder]);
        Assert.True(unpack.ExitCode == 0, unpack.Err);
        Assert.True(File.Exists(Path.Combine(folder, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(folder, "workflow.yaml")));
        Assert.True(File.Exists(Path.Combine(folder, "config.json")));
        Assert.True(File.Exists(Path.Combine(folder, "schemas", "Approval.json")));
        Assert.True(File.Exists(Path.Combine(folder, "prompts", "greeter.md")));

        var rebuilt = _sandbox.PathOf("rebuilt.zip");
        var pack = await CliSandbox.InvokeAsync(["package", "pack", folder, "--out", rebuilt]);
        Assert.True(pack.ExitCode == 0, pack.Err);
        Assert.Equal(File.ReadAllBytes(zip), File.ReadAllBytes(rebuilt));

        // Twice: the same bytes again (RN-06).
        var again = _sandbox.PathOf("again.zip");
        await CliSandbox.InvokeAsync(["package", "pack", folder, "-o", again]);
        Assert.Equal(File.ReadAllBytes(rebuilt), File.ReadAllBytes(again));
    }

    [Fact]
    public async Task A_packed_folder_after_an_edit_is_a_valid_package_that_runs()
    {
        var folder = _sandbox.PathOf("dump");
        await CliSandbox.InvokeAsync(["package", "unpack", _sandbox.Zip("double.zip", Yaml.Double), "-o", folder]);
        var yamlPath = Path.Combine(folder, "workflow.yaml");
        File.WriteAllText(yamlPath, File.ReadAllText(yamlPath).Replace("input.n * 2", "input.n * 10"));
        var edited = _sandbox.PathOf("edited.zip");

        Assert.Equal(0, (await CliSandbox.InvokeAsync(["package", "pack", folder, "-o", edited])).ExitCode);
        var run = await CliSandbox.InvokeAsync(["run", edited, "--input-json", """{ "n": 2 }""", "--events", "none", "--data", _sandbox.Data]);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("n=20", JsonNode.Parse(run.Out)!["result"]!["label"]!.GetValue<string>());
    }

    [Fact]
    public async Task Unpack_refuses_a_non_empty_folder_and_a_rejected_zip_writes_nothing()
    {
        var zip = _sandbox.Zip("double.zip", Yaml.Double);
        _sandbox.Write("busy/keep.txt", "mine");
        var busy = await CliSandbox.InvokeAsync(["package", "unpack", zip, "-o", _sandbox.PathOf("busy")]);
        Assert.Equal(ExitCodes.Usage, busy.ExitCode);
        Assert.Equal(new[] { "keep.txt" }, Directory.GetFileSystemEntries(_sandbox.PathOf("busy")).Select(Path.GetFileName).ToArray());

        var evil = _sandbox.Zip("evil.zip", Yaml.Double);
        using (var archive = System.IO.Compression.ZipFile.Open(evil, System.IO.Compression.ZipArchiveMode.Update))
        {
            using var writer = new StreamWriter(archive.CreateEntry("prompts/CON.md").Open());
            writer.Write("x");
        }

        var rejected = await CliSandbox.InvokeAsync(["package", "unpack", evil, "-o", _sandbox.PathOf("out")]);
        Assert.Equal(ExitCodes.Usage, rejected.ExitCode);
        Assert.Contains("package rejected", rejected.Err);
        Assert.False(Directory.Exists(_sandbox.PathOf("out")));
    }

    [Fact]
    public async Task Pack_of_a_folder_without_manifest_exits_2_and_keeps_the_existing_zip()
    {
        var target = _sandbox.Zip("keep.zip", Yaml.Double);
        var before = File.ReadAllBytes(target);
        _sandbox.Write("nomanifest/workflow.yaml", Yaml.Double);

        var result = await CliSandbox.InvokeAsync(["package", "pack", _sandbox.PathOf("nomanifest"), "-o", target]);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Equal(before, File.ReadAllBytes(target));
    }

    // ── export-yaml / new-id ────────────────────────────────────────────────

    [Fact]
    public async Task Export_yaml_prints_the_workflow_or_writes_it_to_a_file()
    {
        var zip = _sandbox.Zip("double.zip", Yaml.Double);

        var stdout = await CliSandbox.InvokeAsync(["package", "export-yaml", zip]);
        Assert.Equal(0, stdout.ExitCode);
        Assert.Equal(Yaml.Double.ReplaceLineEndings().TrimEnd(), stdout.Out.ReplaceLineEndings().TrimEnd());

        var file = _sandbox.PathOf("out.yaml");
        var toFile = await CliSandbox.InvokeAsync(["package", "export-yaml", zip, "-o", file]);
        Assert.Equal(0, toFile.ExitCode);
        Assert.Equal(Yaml.Double, File.ReadAllText(file));
    }

    [Fact]
    public async Task New_id_changes_only_the_id_in_place_or_into_another_file()
    {
        var zip = _sandbox.Zip("double.zip", Yaml.Double, id: new string('a', 32));
        var copy = _sandbox.PathOf("copy.zip");

        var toCopy = await CliSandbox.InvokeAsync(["package", "new-id", zip, "-o", copy]);
        Assert.Equal(0, toCopy.ExitCode);
        Assert.Equal(new string('a', 32), PackageArchive.Read(zip).Manifest.Id);
        var copied = PackageArchive.Read(copy);
        Assert.Equal(toCopy.Out.Trim(), copied.Manifest.Id);
        Assert.NotEqual(new string('a', 32), copied.Manifest.Id);
        Assert.Equal(Yaml.Double, copied.TryGetText("workflow.yaml"));

        var inPlace = await CliSandbox.InvokeAsync(["package", "new-id", zip]);
        Assert.Equal(0, inPlace.ExitCode);
        Assert.Equal(inPlace.Out.Trim(), PackageArchive.Read(zip).Manifest.Id);
    }

    // ── Misuse ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Misuse_exits_2()
    {
        var zip = _sandbox.Zip("x.zip", Yaml.Double);

        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["package"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["package", "fly", zip])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["package", "info"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["package", "unpack", zip])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["package", "pack", _sandbox.Root])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["package", "info", zip, "-o", "x"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["package", "info", zip, "-x"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["package", "unpack", zip, "-o"])).ExitCode);
    }
}
