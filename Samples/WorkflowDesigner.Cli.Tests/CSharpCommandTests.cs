using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>
/// The package's C# in the CLI (architecture §15.5): <c>package info</c> lists the code with its hash (never the code), <c>validate</c>
/// compiles it and announces what a run would execute, <c>run</c> announces it and executes it without asking, and a compile error comes
/// back located. The CLI compiles through the same Core as the Web and keeps the emitted assembly in the data folder.
/// </summary>
public sealed class CSharpCommandTests : IDisposable
{
    private const string Shared = """
        public static class Strings
        {
            public static string Shout(string text) => text.ToUpperInvariant() + "!";
        }
        """;

    private const string Yaml = """
        name: cs
        steps:
          - id: outer
            type: GroupStep
            steps:
              - id: shout
                type: CSharpStep
                code: |
                  return call.Ok(Strings.Shout(call.InputAs<string>() ?? ""));
        """;

    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private Task<CliResult> Cli(params string[] args) => CliSandbox.InvokeAsync([.. args, "--data", _sandbox.Data]);

    private string ZipWithShared(string name, string yaml, string? shared = Shared)
    {
        var contents = CliSandbox.Package(Path.GetFileNameWithoutExtension(name), yaml);
        if (shared != null)
        {
            contents.SetText(PackageFormat.SharedCSharpEntry, shared);
        }

        var path = _sandbox.PathOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, PackageArchive.Write(contents));
        return path;
    }

    [Fact]
    public async Task Package_info_lists_the_code_with_its_hash_and_never_prints_it()
    {
        var zip = ZipWithShared("cs.zip", Yaml);

        var text = await CliSandbox.InvokeAsync(["package", "info", zip]);

        Assert.True(text.ExitCode == 0, text.Err);
        Assert.Matches(@"csharp:\s+step 'shout' runs 1 line\(s\) of C# in process \(sha256 [0-9a-f]{12}\)", text.Out);
        Assert.Matches(@"csharp:\s+shared declarations csharp/shared\.cs, 4 line\(s\)", text.Out);
        Assert.Contains("warning: this package runs C# code in this process", text.Out);
        Assert.DoesNotContain("Strings.Shout", text.Out);
        Assert.Contains("csharp/shared.cs", text.Out);

        var json = JsonNode.Parse((await CliSandbox.InvokeAsync(["package", "info", zip, "--json"])).Out)!;
        Assert.Equal("shout", json["csharp"]!["steps"]![0]!["stepId"]!.GetValue<string>());
        Assert.Equal(64, json["csharp"]!["steps"]![0]!["sha256"]!.GetValue<string>().Length);
        Assert.Equal(4, json["csharp"]!["shared"]!["lineCount"]!.GetValue<int>());

        var plain = await CliSandbox.InvokeAsync(["package", "info", _sandbox.Zip("plain.zip", Yaml_Double)]);
        Assert.Contains("csharp:      (none)", plain.Out);
    }

    private const string Yaml_Double = "name: d\nsteps:\n  - id: s\n    type: ScriptStep\n    script: return 1;\n";

    [Fact]
    public async Task Validate_compiles_and_announces_the_code_on_stderr()
    {
        var result = await CliSandbox.InvokeAsync(["validate", ZipWithShared("cs.zip", Yaml)]);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains("warning: this package runs C# code in this process (step 'shout': 1 line(s)", result.Err);
        Assert.Contains("warning: this package runs C# code in this process (shared declarations csharp/shared.cs: 4 line(s)", result.Err);
        Assert.DoesNotContain("Strings.Shout", result.Err);
    }

    [Fact]
    public async Task Validate_reports_a_compile_error_on_the_yaml_line_and_one_in_the_shared_file_on_its_own_file()
    {
        var yaml = Yaml.Replace("return call.Ok(Strings.Shout(call.InputAs<string>() ?? \"\"));", "var a = 1;\n                  return call.Ok(missing);");
        var broken = await CliSandbox.InvokeAsync(["validate", ZipWithShared("broken.zip", yaml)]);

        Assert.Equal(ExitCodes.ValidationFailed, broken.ExitCode);
        Assert.Contains("CS0103", broken.Err);
        Assert.Contains("[step 'shout']", broken.Err);
        Assert.Matches(@"broken\.zip!workflow\.yaml:\d+:\d+: error: Step 'shout': CS0103", broken.Err);

        var shared = await CliSandbox.InvokeAsync(["validate", ZipWithShared("shared.zip", Yaml, "public static class A\n{\n    public static int X() => nope;\n}\n")]);

        Assert.Equal(ExitCodes.ValidationFailed, shared.ExitCode);
        Assert.Contains("csharp/shared.cs:3:", shared.Err);
    }

    [Fact]
    public async Task Run_announces_the_code_and_executes_it_without_asking_and_reuses_the_cached_assembly()
    {
        // A comment of its own makes the code new to this process, so the compiler has to emit (and cache) it here.
        var zip = ZipWithShared("runs.zip", Yaml.Replace("return call.Ok(", $"// {Guid.NewGuid():N}{System.Environment.NewLine}                  return call.Ok("));

        var result = await Cli("run", zip, "--input-json", "\"hi\"", "--events", "none");

        Assert.True(result.ExitCode == ExitCodes.Success, result.Err + result.Out);
        Assert.Contains("warning: this package runs C# code in this process (step 'shout'", result.Err);
        var final = JsonNode.Parse(result.Out)!;
        Assert.Equal("completed", final["status"]!.GetValue<string>());
        Assert.Equal("HI!", final["result"]!.GetValue<string>());

        // The emitted assembly stays in the data folder (a new CLI process finds it there instead of compiling again).
        var cached = Directory.GetFiles(_sandbox.PathOf("data/csharp-cache"), "*.dll");
        Assert.Single(cached);
        var again = await Cli("run", zip, "--input-json", "\"again\"", "--events", "none");
        Assert.Equal("AGAIN!", JsonNode.Parse(again.Out)!["result"]!.GetValue<string>());
        Assert.Single(Directory.GetFiles(_sandbox.PathOf("data/csharp-cache"), "*.dll"));
    }

    [Fact]
    public async Task A_run_whose_code_does_not_compile_fails_with_the_located_error()
    {
        var result = await Cli("run", ZipWithShared("bad.zip", Yaml.Replace("Strings.Shout(call.InputAs<string>() ?? \"\")", "nothing")), "--events", "none");

        Assert.NotEqual(ExitCodes.Success, result.ExitCode);
        Assert.Contains("CS0103", result.Err + result.Out);
    }
}
