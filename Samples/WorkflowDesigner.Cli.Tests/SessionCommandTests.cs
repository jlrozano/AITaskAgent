using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Cli.Tests;

/// <summary><c>session new|list|show|turn|delete</c>, each invocation its own process-like Core. No LLM.</summary>
public sealed class SessionCommandTests : IDisposable
{
    private const string MemoYaml = """
        name: memo
        steps:
          - id: remember
            type: ScriptStep
            script: |
              const previous = context.get("note");
              context.set("note", input.text);
              return previous === undefined ? "primera" : "antes: " + previous;
        """;

    private const string FileStorage = """{ "Providers": {}, "Profiles": {}, "Storage": { "Context": { "Type": "file", "Directory": "contexts" } } }""";

    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private Task<CliResult> Cli(params string[] args) => CliSandbox.InvokeAsync([.. args, "--data", _sandbox.Data]);

    [Fact]
    public async Task Turns_of_a_session_print_the_answer_and_carry_the_memory_across_invocations()
    {
        var zip = _sandbox.Zip("memo.zip", MemoYaml);

        var created = await Cli("session", "new", zip);
        Assert.Equal(0, created.ExitCode);
        var id = created.Out.Trim();

        var first = await Cli("session", "turn", id, "--input-json", """{ "text": "uno" }""", "--events", "none");
        Assert.Equal(0, first.ExitCode);
        Assert.Equal("primera", first.Out.Trim());

        var second = await Cli("session", "turn", id, "--input-json", """{ "text": "dos" }""", "--events", "none");
        Assert.Equal(0, second.ExitCode);
        Assert.Equal("antes: uno", second.Out.Trim());
        Assert.Empty(_sandbox.RunExtractions());

        var list = await Cli("session", "list");
        Assert.Equal(0, list.ExitCode);
        Assert.Contains(id, list.Out);
        Assert.Contains("2 turn(s)", list.Out);
        Assert.Contains(id, (await Cli("session", "list", "--workflow", "memo")).Out);
        Assert.Contains("no sessions", (await Cli("session", "list", "--workflow", "other")).Out);

        var show = await Cli("session", "show", id, "--json");
        Assert.Equal(0, show.ExitCode);
        var session = JsonNode.Parse(show.Out)!;
        Assert.Equal("dos", session["memory"]!["note"]!.GetValue<string>());
        Assert.Equal(2, session["items"]!.AsArray().Count);
        Assert.True(PackageFormat.IsValidId(session["packageId"]!.GetValue<string>()));

        var text = await Cli("session", "show", id);
        Assert.Contains("#2 completed", text.Out);
        Assert.Contains("memory keys: note", text.Out);

        var deleted = await Cli("session", "delete", id);
        Assert.Equal(0, deleted.ExitCode);
        Assert.Equal(2, (await Cli("session", "show", id)).ExitCode);
    }

    [Fact]
    public async Task A_zip_given_to_session_new_is_copied_once_into_the_workspace_and_found_again_by_id()
    {
        var zip = _sandbox.Zip("elsewhere/memo.zip", MemoYaml);
        Directory.CreateDirectory(_sandbox.PathOf("ws"));

        var first = await Cli("session", "new", zip, "--workspace", _sandbox.PathOf("ws"));
        var again = await Cli("session", "new", zip, "--workspace", _sandbox.PathOf("ws"));

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, again.ExitCode);
        Assert.Equal(new[] { "memo.zip" }, Directory.GetFiles(_sandbox.PathOf("ws/workflows"), "*.zip").Select(Path.GetFileName).ToArray());
        Assert.Contains("copied", first.Err);
        Assert.DoesNotContain("copied", again.Err);

        // By the name of the workspace package.
        var byName = await Cli("session", "new", "memo", "--workspace", _sandbox.PathOf("ws"));
        Assert.Equal(0, byName.ExitCode);
    }

    [Fact]
    public async Task A_package_that_changed_is_refreshed_with_package_on_the_next_turn_and_a_foreign_zip_is_refused()
    {
        var zip = _sandbox.Zip("memo.zip", MemoYaml);
        var id = (await Cli("session", "new", zip)).Out.Trim();
        var other = _sandbox.Zip("other.zip", MemoYaml);

        var wrong = await Cli("session", "turn", id, "--package", other, "--input-json", """{ "text": "x" }""", "--events", "none");
        Assert.Equal(2, wrong.ExitCode);
        Assert.Contains("is not the package of session", wrong.Err);

        // Same package id, new workflow: the turn runs the refreshed copy.
        var packageId = JsonNode.Parse((await Cli("session", "show", id, "--json")).Out)!["packageId"]!.GetValue<string>();
        _sandbox.Zip("memo.zip", MemoYaml.Replace("\"primera\"", "\"nueva\""), id: packageId);
        var turn = await Cli("session", "turn", id, "--package", zip, "--input-json", """{ "text": "x" }""", "--events", "none");
        Assert.True(turn.ExitCode == 0, turn.Err);
        Assert.Equal("nueva", turn.Out.Trim());
        Assert.Contains("refreshed", turn.Err);
    }

    [Fact]
    public async Task A_suspended_turn_exits_6_and_resume_completes_it_in_the_session()
    {
        var zip = _sandbox.Zip("ask.zip", Yaml.Ask, FileStorage, Yaml.Schemas);
        var id = (await Cli("session", "new", zip)).Out.Trim();

        var turn = await Cli("session", "turn", id, "--input-json", """{ "order": 5 }""", "--events", "none", "--json");
        Assert.Equal(6, turn.ExitCode);
        var suspended = JsonNode.Parse(turn.Out)!;
        Assert.Equal("suspended", suspended["status"]!.GetValue<string>());
        Assert.Contains("resume it with", turn.Err);
        var runId = suspended["runId"]!.GetValue<string>();

        var busy = await Cli("session", "turn", id, "--input-json", "{}", "--events", "none");
        Assert.Equal(2, busy.ExitCode);
        Assert.Contains("suspended", busy.Err);

        var resumed = await Cli("resume", runId, "--answer-json", """{ "approved": true }""", "--events", "none");
        Assert.Equal(0, resumed.ExitCode);

        var session = JsonNode.Parse((await Cli("session", "show", id, "--json")).Out)!;
        var item = session["items"]![0]!;
        Assert.Equal("completed", item["status"]!.GetValue<string>());
        Assert.Equal(runId, item["resumedFrom"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_session_of_a_deleted_package_is_listed_as_orphaned_and_refuses_turns()
    {
        var zip = _sandbox.Zip("memo.zip", MemoYaml);
        var id = (await Cli("session", "new", zip)).Out.Trim();
        File.Delete(_sandbox.PathOf("data/workspace/workflows/memo.zip"));

        Assert.Contains("(package gone)", (await Cli("session", "list")).Out);
        var turn = await Cli("session", "turn", id, "--input-json", "{}", "--events", "none");
        Assert.Equal(2, turn.ExitCode);
        Assert.Contains("--package", turn.Err);

        // Giving the zip brings the package back with the same id: the session is whole again.
        var back = await Cli("session", "turn", id, "--package", zip, "--input-json", """{ "text": "a" }""", "--events", "none");
        Assert.True(back.ExitCode == 0, back.Err);
    }

    [Fact]
    public async Task Usage_errors_exit_2()
    {
        var zip = _sandbox.Zip("memo.zip", MemoYaml);
        var id = (await Cli("session", "new", zip)).Out.Trim();
        Directory.CreateDirectory(_sandbox.PathOf("empty-ws"));

        Assert.Equal(2, (await Cli("session", "new", "missing", "--workspace", _sandbox.PathOf("empty-ws"))).ExitCode);
        Assert.Equal(2, (await Cli("session", "new", _sandbox.PathOf("missing.zip"))).ExitCode);
        Assert.Equal(2, (await Cli("session", "show", "..")).ExitCode);
        Assert.Equal(2, (await Cli("session", "turn", "nope", "--input-json", "{}")).ExitCode);
        Assert.Equal(2, (await Cli("session", "turn", id)).ExitCode);
        Assert.Equal(2, (await Cli("session", "list", "--title", "x")).ExitCode);
        Assert.Equal(2, (await Cli("session", "fly")).ExitCode);
    }
}
