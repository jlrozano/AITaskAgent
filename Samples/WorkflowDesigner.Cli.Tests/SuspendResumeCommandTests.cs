using System.Text.Json.Nodes;

namespace WorkflowDesigner.Cli.Tests;

/// <summary><c>run</c> that suspends (exit 6), <c>suspended</c>, <c>resume</c> and <c>--context</c>/<c>--conversation</c>. No LLM.</summary>
public sealed class SuspendResumeCommandTests : IDisposable
{
    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private const string FileStorage = """{ "Providers": {}, "Profiles": {}, "Storage": { "Context": { "Type": "file", "Directory": "contexts" } } }""";

    private string AskPackage(string config) => _sandbox.Zip("ask.zip", Yaml.Ask, config, Yaml.Schemas);

    private Task<CliResult> Cli(params string[] args) => CliSandbox.InvokeAsync([.. args, "--data", _sandbox.Data]);

    private static string RunIdOf(CliResult result) => JsonNode.Parse(result.Out)!["runId"]!.GetValue<string>();

    [Fact]
    public async Task A_suspended_run_exits_6_and_is_resumed_from_another_invocation()
    {
        var zip = AskPackage(FileStorage);

        var run = await Cli("run", zip, "--input-json", """{ "order": 7 }""", "--events", "none");
        Assert.Equal(6, run.ExitCode);
        Assert.Equal("suspended", JsonNode.Parse(run.Out)!["status"]!.GetValue<string>());
        Assert.Contains("Approve order 7?", run.Err);
        Assert.Contains("resume it with", run.Err);
        var first = RunIdOf(run);
        Assert.Empty(_sandbox.RunExtractions());

        var list = await Cli("suspended");
        Assert.Equal(0, list.ExitCode);
        Assert.Contains(first, list.Out);
        Assert.Contains("resumable", list.Out);
        Assert.Contains("ask", list.Out);

        var rejected = await Cli("resume", first, "--answer-json", """{ "approved": "maybe" }""", "--events", "none");
        Assert.Equal(6, rejected.ExitCode);
        Assert.Contains("rejected", rejected.Err);
        var second = RunIdOf(rejected);

        var done = await Cli("resume", second, "--answer-json", """{ "approved": true }""", "--events", "none");
        Assert.Equal(0, done.ExitCode);
        var info = JsonNode.Parse(done.Out)!;
        Assert.True(info["result"]!["approved"]!.GetValue<bool>());
        Assert.Equal(second, info["resumedFrom"]!.GetValue<string>());
        Assert.Empty(_sandbox.RunExtractions());

        var json = await Cli("suspended", "--json");
        Assert.Empty(JsonNode.Parse(json.Out)!.AsArray());
    }

    [Fact]
    public async Task A_relative_storage_directory_goes_to_the_data_folder_of_the_package_also_from_the_cli()
    {
        var zip = AskPackage(FileStorage);

        var run = await Cli("run", zip, "--input-json", """{ "order": 1 }""", "--events", "none");

        Assert.Equal(6, run.ExitCode);
        var packageId = JsonNode.Parse(run.Out)!["packageId"]!.GetValue<string>();
        var contexts = _sandbox.PathOf($"data/packages/{packageId}/contexts");
        Assert.True(Directory.Exists(contexts) && Directory.GetFiles(contexts).Length > 0, "the context was not stored under data/packages/<id>/contexts");
    }

    [Fact]
    public async Task Resume_uses_the_snapshot_of_the_package_not_the_zip_that_changed_afterwards()
    {
        var zip = AskPackage(FileStorage);
        var first = RunIdOf(await Cli("run", zip, "--input-json", """{ "order": 2 }""", "--events", "none"));

        // The package file now has a different, broken workflow: the suspended run carries its own copy.
        File.Delete(zip);
        _sandbox.Zip("ask.zip", Yaml.UnknownType, FileStorage);

        var done = await Cli("resume", first, "--answer-json", """{ "approved": true }""", "--events", "none");

        Assert.True(done.ExitCode == 0, done.Err);
        Assert.True(JsonNode.Parse(done.Out)!["result"]!["approved"]!.GetValue<bool>());
    }

    [Fact]
    public async Task With_memory_storage_another_process_cannot_resume_and_discard_removes_it()
    {
        var zip = AskPackage(CliSandbox.EmptyConfig);

        var run = await Cli("run", zip, "--input-json", """{ "order": 1 }""", "--events", "none");
        Assert.Equal(6, run.ExitCode);
        Assert.Contains("memory", run.Err);
        var first = RunIdOf(run);

        var resume = await Cli("resume", first, "--answer-json", """{ "approved": true }""");
        Assert.Equal(2, resume.ExitCode);
        Assert.Contains("memory", resume.Err);

        Assert.Contains("not resumable", (await Cli("suspended")).Out);
        var discard = await Cli("suspended", "--discard", first);
        Assert.Equal(0, discard.ExitCode);
        Assert.Equal(2, (await Cli("suspended", "--discard", first)).ExitCode);
        Assert.Contains("no suspended runs", (await Cli("suspended")).Out);
    }

    [Fact]
    public async Task Resume_usage_errors_exit_2()
    {
        var zip = _sandbox.Zip("x.zip", Yaml.Double);

        Assert.Equal(2, (await Cli("resume", new string('a', 32), "--answer-json", "1")).ExitCode);
        Assert.Equal(2, (await Cli("resume", new string('a', 32))).ExitCode);
        Assert.Equal(2, (await Cli("resume", new string('a', 32), "--answer-json", "not json")).ExitCode);
        Assert.Equal(2, (await Cli("resume", new string('a', 32), "--answer-json", "1", "--package", _sandbox.PathOf("none.zip"))).ExitCode);
        Assert.True(File.Exists(zip));
    }

    [Fact]
    public async Task Context_metadata_reaches_the_run_and_an_unsafe_conversation_id_is_a_usage_error()
    {
        var zip = _sandbox.Zip("meta.zip", """
            name: meta
            steps:
              - id: read
                type: ScriptStep
                script: |
                  return { customer: context.get("customer") };
            """);
        var contextFile = _sandbox.Write("context.json", """{ "metadata": { "customer": "ACME" }, "conversationId": "session-1" }""");

        var run = await Cli("run", zip, "--context", contextFile, "--events", "none");
        Assert.True(run.ExitCode == 0, run.Err);
        Assert.Equal("ACME", JsonNode.Parse(run.Out)!["result"]!["customer"]!.GetValue<string>());

        var bad = await Cli("run", zip, "--conversation", "../escape", "--events", "none");
        Assert.Equal(2, bad.ExitCode);
        Assert.Contains("conversationId", bad.Err);
    }
}
