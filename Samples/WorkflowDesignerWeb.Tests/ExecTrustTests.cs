using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// Trust in packages whose workflow runs external commands (<c>ExecStep</c>): running needs confirmation (403 before), the dialog
/// lists each command without environment values or stdin, the hash follows what runs (a changed command asks again, a changed
/// environment value does not), edits made in the designer keep a trusted package trusted, and a run carrying an unsaved
/// document is judged by that document. The only program run is the harmless <c>ExecHelper</c> (Tests.ExecHelper).
/// </summary>
public sealed class ExecTrustTests : IClassFixture<WebTestFactory>
{
    private const string EnvSecret = "exec-env-secret-value";
    private const string StdinSecret = "exec-stdin-secret-value";

    private static readonly string Helper = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ExecHelper.exe" : "ExecHelper");

    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public ExecTrustTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

    /// <summary>A workflow with the command nested in a group, so the scan has to go down.</summary>
    private static string ExecYaml(string args = "[args, \"{{ input.who }}\", fixed]", string envValue = EnvSecret, string envName = "API_TOKEN")
        => """
            name: x
            steps:
              - id: outer
                type: GroupStep
                steps:
                  - id: go
                    type: ExecStep
                    executable: <HELPER>
                    args: <ARGS>
                    workingDirectory: "{{ context.dir }}"
                    env:
                      <ENVNAME>: <ENVVALUE>
                    stdin: <STDIN>
            """
            .Replace("<HELPER>", Quote(Helper)).Replace("<ARGS>", args).Replace("<ENVNAME>", envName)
            .Replace("<ENVVALUE>", Quote(envValue)).Replace("<STDIN>", Quote(StdinSecret));

    private const string PlainYaml = "name: x\nsteps:\n  - id: s\n    type: ScriptStep\n    script: return 1;\n";

    private async Task<string> ImportAsync(string name, string yaml)
    {
        var zip = PackageArchive.Write(Pkg.Contents(name, yaml));
        var response = await _client.PostAsync($"/api/packages/import?name={name}", Pkg.ZipBody(zip));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.ReadJsonAsync())!["id"]!.GetValue<string>();
    }

    private async Task<JsonNode> TrustOfAsync(string id) => (await (await _client.GetAsync($"/api/packages/{id}/trust")).ReadJsonAsync())!;

    private async Task<HttpResponseMessage> RunAsync(string id, string source = "saved", string body = """"{ "who": "ana" }"""")
        => await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "{{source}}", "input": {{body}} }""");

    private static JsonObject HelperStep(string id, params string[] args) => new()
    {
        ["id"] = id,
        ["type"] = "ExecStep",
        ["properties"] = new JsonObject { ["executable"] = Helper, ["args"] = new JsonArray([.. args.Select(a => (JsonNode)JsonValue.Create(a)!)]) }
    };

    private static string DocumentWith(JsonObject step)
        => new JsonObject { ["name"] = "t", ["steps"] = new JsonArray(step) }.ToJsonString();

    [Fact]
    public async Task An_imported_package_with_a_command_is_blocked_and_shows_what_it_would_run_without_secrets()
    {
        var id = await ImportAsync("exec-imported", ExecYaml());
        var openText = await (await _client.PostAsync($"/api/packages/{id}/open", null)).Content.ReadAsStringAsync();
        var trust = JsonNode.Parse(openText)!["trust"]!;

        Assert.False(trust["trusted"]!.GetValue<bool>());
        Assert.True(trust["required"]!.GetValue<bool>());
        var command = Assert.Single(trust["exec"]!.AsArray())!;
        Assert.Equal("go", command["stepId"]!.GetValue<string>());
        Assert.Equal(Helper, command["executable"]!.GetValue<string>());
        Assert.Equal([("args", false), ("{{ input.who }}", true), ("fixed", false)],
            command["args"]!.AsArray().Select(a => (a!["text"]!.GetValue<string>(), a["dynamic"]!.GetValue<bool>())));
        Assert.True(command["workingDirectoryDynamic"]!.GetValue<bool>());
        Assert.Equal("API_TOKEN", Assert.Single(command["envNames"]!.AsArray())!.GetValue<string>());
        Assert.False(command["inheritsAllEnvironment"]!.GetValue<bool>());
        Assert.DoesNotContain(EnvSecret, openText);
        Assert.DoesNotContain(StdinSecret, openText);

        // Running (either copy, session turns included) is a 403 carrying the same commands; validating is not.
        foreach (var source in new[] { "working", "saved" })
        {
            var run = await RunAsync(id, source);
            Assert.Equal(HttpStatusCode.Forbidden, run.StatusCode);
            var text = await run.Content.ReadAsStringAsync();
            var body = JsonNode.Parse(text)!;
            Assert.Equal("untrusted_package", body["code"]!.GetValue<string>());
            Assert.Equal(trust["hash"]!.GetValue<string>(), body["trust"]!["hash"]!.GetValue<string>());
            Assert.Single(body["trust"]!["exec"]!.AsArray());
            Assert.DoesNotContain(EnvSecret, text);
        }

        var validate = await _client.PostJsonAsync($"/api/packages/{id}/validate", $$"""{ "document": {{DocumentWith(HelperStep("v", "args", "x"))}} }""");
        Assert.Equal(HttpStatusCode.OK, validate.StatusCode);

        var session = await _client.PostJsonAsync("/api/sessions", $$"""{ "package": "{{id}}" }""");
        var turn = await _client.PostJsonAsync($"/api/sessions/{(await session.ReadJsonAsync())!["id"]!.GetValue<string>()}/turns", """{ "input": {} }""");
        Assert.Equal(HttpStatusCode.Forbidden, turn.StatusCode);

        // A client cannot trust itself through the request body.
        var forged = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "saved", "execTrusted": true, "input": {} }""");
        Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);

        // Confirming what was shown unblocks the run, which really runs the command (the working directory is a template: give it).
        var confirmed = await _client.PostJsonAsync($"/api/packages/{id}/trust", $$"""{ "hash": "{{trust["hash"]!.GetValue<string>()}}" }""");
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.True((await confirmed.ReadJsonAsync())!["trusted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_trusted_package_runs_its_command_and_the_result_is_stdout()
    {
        var yaml = """
            name: x
            steps:
              - id: go
                type: ExecStep
                executable: <HELPER>
                args: [args, "{{ input.who }}"]
            """.Replace("<HELPER>", Quote(Helper));
        var id = await ImportAsync("exec-runs", yaml);
        Assert.Equal(HttpStatusCode.Forbidden, (await RunAsync(id)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/trust", null)).StatusCode);

        var run = await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "source": "saved", "input": { "who": "ana" } }""");
        var finished = await Http.WaitRunAsync(_client, run);
        Assert.Equal("completed", finished["status"]!.GetValue<string>());
        Assert.Equal("<ana>\n", finished["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_hash_follows_what_runs_not_the_environment_values_or_stdin()
    {
        var baseline = (await TrustOfAsync(await ImportAsync("exec-hash-a", ExecYaml())))["hash"]!.GetValue<string>();

        // Same command, other environment value and other stdin: same hash (nothing the user reviewed changed).
        var sameButSecrets = ExecYaml(envValue: "another-value").Replace(StdinSecret, "other-stdin");
        Assert.Equal(baseline, (await TrustOfAsync(await ImportAsync("exec-hash-b", sameButSecrets)))["hash"]!.GetValue<string>());

        // A changed argument, a new environment variable name, a different dynamic template: another hash each.
        var changedArg = (await TrustOfAsync(await ImportAsync("exec-hash-c", ExecYaml(args: "[args, \"{{ input.who }}\", other]"))))["hash"]!.GetValue<string>();
        var changedEnv = (await TrustOfAsync(await ImportAsync("exec-hash-d", ExecYaml(envName: "OTHER_NAME"))))["hash"]!.GetValue<string>();
        var changedTemplate = (await TrustOfAsync(await ImportAsync("exec-hash-e", ExecYaml(args: "[args, \"{{ input.whom }}\", fixed]"))))["hash"]!.GetValue<string>();
        Assert.Equal(4, new[] { baseline, changedArg, changedEnv, changedTemplate }.Distinct().Count());

        // Inheriting the whole environment is part of it too.
        var inheritAll = ExecYaml().Replace("stdin:", "inheritEnvironment: all\n        stdin:");
        var all = await TrustOfAsync(await ImportAsync("exec-hash-f", inheritAll));
        Assert.NotEqual(baseline, all["hash"]!.GetValue<string>());
        Assert.True(all["exec"]![0]!["inheritsAllEnvironment"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_command_changed_outside_the_designer_asks_for_trust_again()
    {
        var id = await ImportAsync("exec-tampered", ExecYaml());
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/trust", null)).StatusCode);
        Assert.True((await TrustOfAsync(id))["trusted"]!.GetValue<bool>());

        var zip = Pkg.ZipPath(_factory.Workspace, "exec-tampered");
        var contents = PackageArchive.Read(zip);
        contents.SetText("workflow.yaml", ExecYaml(args: "[args, \"{{ input.who }}\", sneaky]"));
        PackageArchive.WriteFile(zip, contents);

        Assert.False((await TrustOfAsync(id))["trusted"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Forbidden, (await RunAsync(id)).StatusCode);
    }

    [Fact]
    public async Task Edits_in_the_designer_keep_a_trusted_package_trusted_but_do_not_launder_an_imported_one()
    {
        // Created here (trusted): putting a command in its workflow through the editor is the user's own act.
        var mine = await Pkg.CreateOpenAsync(_client, "exec-mine");
        Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync($"/api/packages/{mine}/workflow",
            $$"""{ "document": {{DocumentWith(HelperStep("go", "args", "mine"))}} }""")).StatusCode);
        var trust = await TrustOfAsync(mine);
        Assert.True(trust["required"]!.GetValue<bool>());
        Assert.True(trust["trusted"]!.GetValue<bool>());
        var run = await Http.StartRunAsync(_client, $$"""{ "package": "{{mine}}", "input": {} }""");
        Assert.Equal("<mine>\n", (await Http.WaitRunAsync(_client, run))["result"]!.GetValue<string>());

        // Imported: editing the workflow does not confirm what the author put in it.
        var foreign = await ImportAsync("exec-foreign", ExecYaml());
        await _client.PostAsync($"/api/packages/{foreign}/open", null);
        Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync($"/api/packages/{foreign}/workflow",
            $$"""{ "document": {{DocumentWith(HelperStep("go", "args", "edited"))}} }""")).StatusCode);
        Assert.False((await TrustOfAsync(foreign))["trusted"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Forbidden, (await RunAsync(foreign, "working")).StatusCode);
    }

    [Fact]
    public async Task A_run_that_carries_an_unsaved_document_is_judged_by_that_document()
    {
        var mine = await Pkg.CreateOpenAsync(_client, "exec-unsaved");
        Assert.False((await TrustOfAsync(mine))["required"]!.GetValue<bool>());

        // The editor's document has a command the working copy does not: 403 with that command, not a free pass.
        var document = DocumentWith(HelperStep("go", "args", "from-editor"));
        var run = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{mine}}", "document": {{document}}, "input": {} }""");
        Assert.Equal(HttpStatusCode.Forbidden, run.StatusCode);
        var shown = (await run.ReadJsonAsync())!["trust"]!;
        Assert.Equal("go", shown["exec"]![0]!["stepId"]!.GetValue<string>());
        var hash = shown["hash"]!.GetValue<string>();

        // Confirming the working copy's own state is stale; confirming the document that was shown works and runs it.
        var stale = await _client.PostJsonAsync($"/api/packages/{mine}/trust", $$"""{ "hash": "{{hash}}" }""");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var confirmed = await _client.PostJsonAsync($"/api/packages/{mine}/trust", $$"""{ "hash": "{{hash}}", "document": {{document}} }""");
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.True((await confirmed.ReadJsonAsync())!["trusted"]!.GetValue<bool>());

        var started = await Http.StartRunAsync(_client, $$"""{ "package": "{{mine}}", "document": {{document}}, "input": {} }""");
        Assert.Equal("<from-editor>\n", (await Http.WaitRunAsync(_client, started))["result"]!.GetValue<string>());

        // A different command in the next document asks again.
        var other = await _client.PostJsonAsync("/api/runs",
            $$"""{ "package": "{{mine}}", "document": {{DocumentWith(HelperStep("go", "args", "changed"))}}, "input": {} }""");
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
    }

    [Fact]
    public async Task A_package_without_commands_is_unaffected()
    {
        var id = await ImportAsync("exec-none", PlainYaml);
        var trust = await TrustOfAsync(id);
        Assert.True(trust["trusted"]!.GetValue<bool>());
        Assert.False(trust["required"]!.GetValue<bool>());
        Assert.Null(trust["exec"]);
    }
}
