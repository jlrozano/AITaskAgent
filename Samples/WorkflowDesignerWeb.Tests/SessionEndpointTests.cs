using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// The endpoints of architecture §11 and §12 over a temporary workspace: sessions of a package, turns completed by the
/// server, memory between turns, suspension through <c>/runs</c>, errors and name containment. ScriptStep only, no LLM.
/// </summary>
public sealed class SessionEndpointTests : IClassFixture<WebTestFactory>
{
    private const string MemoYaml = """
        name: memo
        steps:
          - id: remember
            type: ScriptStep
            script: |
              const previous = context.get("note");
              context.set("note", input.text);
              return { previous: previous === undefined ? null : previous, text: input.text };
        """;

    private const string AskYaml = """
        name: ask-session
        steps:
          - id: ask
            type: SuspendStep
            message: "Approve {{input.order}}?"
            outputSchema: SessionApproval
          - id: finish
            type: ScriptStep
            script: |
              return { approved: input.approved };
        """;

    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;
    private readonly Dictionary<string, string> _ids;

    public SessionEndpointTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _ids = new()
        {
            ["memo"] = Ensure("memo", MemoYaml),
            ["ask-session"] = Ensure("ask-session", AskYaml, schemas: new()
            {
                ["SessionApproval"] = """{ "type": "object", "properties": { "approved": { "type": "boolean" } }, "required": ["approved"] }"""
            })
        };
    }

    // One zip per package for the whole class (the class is instantiated once per test).
    private string Ensure(string name, string yaml, Dictionary<string, string>? schemas = null)
    {
        var path = Pkg.ZipPath(_factory.Workspace, name);
        return File.Exists(path) ? PackageArchive.Read(path).Manifest.Id : Pkg.WriteZip(_factory.Workspace, name, yaml, schemas: schemas);
    }

    private string DataSessions => Path.Combine(_factory.Workspace, "data", "sessions");

    private async Task<JsonNode> CreateAsync(string workflow, string? title = null)
    {
        var id = _ids[workflow];
        var body = title == null ? $$"""{ "package": "{{id}}" }""" : $$"""{ "package": "{{id}}", "title": "{{title}}" }""";
        var response = await _client.PostJsonAsync("/api/sessions", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.ReadJsonAsync())!;
    }

    private async Task<(int N, string RunId)> TurnAsync(string id, string inputJson)
    {
        var response = await _client.PostJsonAsync($"/api/sessions/{id}/turns", $$"""{ "input": {{inputJson}} }""");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var node = (await response.ReadJsonAsync())!;
        return (node["n"]!.GetValue<int>(), node["runId"]!.GetValue<string>());
    }

    /// <summary>Polls the session until turn <paramref name="n"/> is no longer running (nobody follows its events).</summary>
    private async Task<JsonNode> WaitTurnAsync(string id, int n, int seconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            var session = (await (await _client.GetAsync($"/api/sessions/{id}")).ReadJsonAsync())!;
            var turn = session["items"]!.AsArray().First(t => t!["n"]!.GetValue<int>() == n)!;
            if (turn["status"]!.GetValue<string>() != "running")
            {
                return session;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Turn {n} of {id} did not finish.");
    }

    [Fact]
    public async Task Turns_are_completed_by_the_server_and_carry_the_memory()
    {
        var created = await CreateAsync("memo");
        var id = created["id"]!.GetValue<string>();
        Assert.Equal("sess-" + id, created["conversationId"]!.GetValue<string>());
        Assert.Equal("memo", created["workflow"]!.GetValue<string>());
        Assert.Equal(_ids["memo"], created["packageId"]!.GetValue<string>());
        Assert.Empty(created["items"]!.AsArray());

        var (n1, run1) = await TurnAsync(id, """{ "text": "uno" }""");
        var events = await Sse.ReadAllAsync(_client, run1);
        Assert.Equal("run.started", events[0].Type);
        Assert.Equal("run.completed", events[^1].Type);
        await WaitTurnAsync(id, n1);

        var (n2, _) = await TurnAsync(id, """{ "text": "dos" }""");
        var session = await WaitTurnAsync(id, n2);

        var turns = session["items"]!.AsArray();
        Assert.Equal(2, turns.Count);
        Assert.Equal("completed", turns[1]!["status"]!.GetValue<string>());
        Assert.Equal("uno", turns[1]!["output"]!["previous"]!.GetValue<string>());
        Assert.Equal("dos", session["memory"]!["note"]!.GetValue<string>());
        Assert.Equal("uno", session["title"]!.GetValue<string>());
        Assert.NotNull(turns[1]!["durationMs"]);

        var list = (await (await _client.GetAsync($"/api/sessions?package={_ids["memo"]}")).ReadJsonAsync())!.AsArray();
        var summary = list.First(s => s!["id"]!.GetValue<string>() == id)!;
        Assert.Equal(2, summary["turns"]!.GetValue<int>());
        Assert.Null(summary["items"]);
        Assert.Equal(id, list[0]!["id"]!.GetValue<string>()); // most recent first
    }

    [Fact]
    public async Task Saving_the_configuration_of_an_open_package_updates_the_zip_so_the_turns_see_it_without_saving_the_package()
    {
        var packageId = _ids["memo"];
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{packageId}/open", null)).StatusCode);
        var zip = Pkg.ZipPath(_factory.Workspace, "memo");
        var config = """
            { "DefaultProfile": "default",
              "Providers": { "p": { "ServiceType": "openai", "BaseUrl": "http://localhost:1", "ApiKey": "${TURN_KEY_ONE}" } },
              "Profiles": { "default": { "Provider": "p", "Model": "m" } } }
            """;

        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{packageId}/config", config));

        // The saved zip (what the turns run) already has the new keys; the package was never saved explicitly.
        Assert.Contains("${TURN_KEY_ONE}", PackageArchive.Read(zip).TryGetText("config.json"));
        Assert.Contains("${TURN_KEY_ONE}", PackageArchive.Read(Path.Combine(_factory.Workspace, "workflows", "memo.zip")).TryGetText("config.json"));
        var created = await CreateAsync("memo");
        var id = created["id"]!.GetValue<string>();
        var (n, _) = await TurnAsync(id, """{ "text": "uno" }""");
        var session = await WaitTurnAsync(id, n);
        Assert.Equal("completed", session["items"]![0]!["status"]!.GetValue<string>());
        Assert.False((await (await _client.GetAsync($"/api/packages/{packageId}")).ReadJsonAsync())!["session"]!["dirty"]!.GetValue<bool>());

        // An unchanged configuration does not rewrite the zip.
        var before = File.ReadAllBytes(zip);
        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{packageId}/config", config));
        Assert.Equal(before, File.ReadAllBytes(zip));
    }

    [Fact]
    public async Task A_suspended_turn_shows_its_suspension_and_follows_resume_and_discard_of_its_run()
    {
        var id = (await CreateAsync("ask-session", "Aprobaciones"))["id"]!.GetValue<string>();
        var (n, runId) = await TurnAsync(id, """{ "order": "A-1" }""");
        var session = await WaitTurnAsync(id, n);
        var turn = session["items"]![0]!;
        Assert.Equal("suspended", turn["status"]!.GetValue<string>());
        Assert.Equal("ask", turn["suspension"]!["stepId"]!.GetValue<string>());
        Assert.Equal("Approve A-1?", turn["suspension"]!["message"]!.GetValue<string>());
        Assert.Equal("Aprobaciones", session["title"]!.GetValue<string>());

        var refused = await _client.PostJsonAsync($"/api/sessions/{id}/turns", """{ "input": {} }""");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("suspended", (await refused.ReadJsonAsync())!["error"]!.GetValue<string>());

        var resume = await _client.PostJsonAsync($"/api/runs/{runId}/resume", """{ "response": { "approved": true } }""");
        Assert.Equal(HttpStatusCode.Accepted, resume.StatusCode);
        var newRun = (await resume.ReadJsonAsync())!["runId"]!.GetValue<string>();
        session = await WaitTurnAsync(id, n);
        turn = session["items"]![0]!;
        Assert.Equal("completed", turn["status"]!.GetValue<string>());
        Assert.Equal(newRun, turn["runId"]!.GetValue<string>());
        Assert.Equal(runId, turn["resumedFrom"]!.GetValue<string>());
        Assert.True(turn["output"]!["approved"]!.GetValue<bool>());
        Assert.Null(turn["suspension"]);

        var (n2, run2) = await TurnAsync(id, """{ "order": "B-2" }""");
        await WaitTurnAsync(id, n2);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/runs/suspended/{run2}")).StatusCode);
        session = (await (await _client.GetAsync($"/api/sessions/{id}")).ReadJsonAsync())!;
        Assert.Equal("cancelled", session["items"]![1]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Deleting_a_session_removes_its_file()
    {
        var id = (await CreateAsync("memo"))["id"]!.GetValue<string>();
        var (n, _) = await TurnAsync(id, """{ "text": "x" }""");
        await WaitTurnAsync(id, n);
        Assert.True(File.Exists(Path.Combine(DataSessions, id + ".json")));

        Assert.Equal(HttpStatusCode.BadRequest, (await _client.DeleteAsync($"/api/sessions/{id}?conversation=maybe")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/sessions/{id}?conversation=true")).StatusCode);
        Assert.False(File.Exists(Path.Combine(DataSessions, id + ".json")));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/sessions/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/sessions/{id}")).StatusCode);
    }

    [Fact]
    public async Task Bad_requests_get_the_api_errors()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/sessions", "{}")).StatusCode);
        var byName = await _client.PostJsonAsync("/api/sessions", """{ "workflow": "memo" }""");
        Assert.Equal(HttpStatusCode.BadRequest, byName.StatusCode);
        Assert.Contains("package", (await byName.ReadJsonAsync())!["error"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync("/api/sessions", """{ "package": "CON" }""")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync("/api/sessions", $$"""{ "package": "{{new string('e', 32)}}" }""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/sessions", "{ not json")).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType,
            (await _client.PostAsync("/api/sessions", new StringContent($$"""{ "package": "{{_ids["memo"]}}" }""", System.Text.Encoding.UTF8, "text/plain"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/sessions?package=a..b")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/sessions?workflow=memo")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/sessions/missing")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync("/api/sessions/missing/turns", """{ "input": 1 }""")).StatusCode);

        var id = (await CreateAsync("memo"))["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync($"/api/sessions/{id}/turns", Http.JsonBody(""))).StatusCode);
        var error = await (await _client.GetAsync("/api/sessions/missing")).ReadJsonAsync();
        Assert.False(string.IsNullOrEmpty(error!["error"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Renaming_or_deleting_the_package_keeps_the_sessions_linked_by_id_or_orphans_them()
    {
        var name = "chatty";
        var package = Pkg.WriteZip(_factory.Workspace, name, MemoYaml);
        var session = await _client.PostJsonAsync("/api/sessions", $$"""{ "package": "{{package}}" }""");
        var id = (await session.ReadJsonAsync())!["id"]!.GetValue<string>();
        var (n, _) = await TurnAsync(id, """{ "text": "hola" }""");
        await WaitTurnAsync(id, n);

        var rename = await _client.PostJsonAsync($"/api/packages/{package}/rename", """{ "name": "chatty-renamed" }""");
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        Assert.Equal(package, (await rename.ReadJsonAsync())!["id"]!.GetValue<string>());
        Assert.True(File.Exists(Pkg.ZipPath(_factory.Workspace, "chatty-renamed")));

        var linked = (await (await _client.GetAsync($"/api/sessions/{id}")).ReadJsonAsync())!;
        Assert.Equal("chatty-renamed", linked["workflow"]!.GetValue<string>());
        Assert.Null(linked["orphaned"]);
        var (n2, _) = await TurnAsync(id, """{ "text": "otra vez" }""");
        var again = await WaitTurnAsync(id, n2);
        Assert.Equal("hola", again["items"]![1]!["output"]!["previous"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/packages/{package}")).StatusCode);
        var orphan = (await (await _client.GetAsync($"/api/sessions/{id}")).ReadJsonAsync())!;
        Assert.True(orphan["orphaned"]!.GetValue<bool>());
        var refused = await _client.PostJsonAsync($"/api/sessions/{id}/turns", """{ "input": {} }""");
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("%2e%2e")]
    [InlineData("..%2f..%2fsentinel")]
    [InlineData("..%5csentinel")]
    [InlineData("a%2fb")]
    [InlineData("CON")]
    [InlineData("NUL.txt")]
    [InlineData("name.")]
    [InlineData("a..b")]
    [InlineData("sp%20ace")]
    [InlineData("colon%3Astream")]
    public async Task Session_ids_never_leave_the_sessions_folder(string id)
    {
        Directory.CreateDirectory(_factory.BaseDirectory);
        var sentinel = Path.Combine(_factory.BaseDirectory, "sentinel.json");
        File.WriteAllText(sentinel, "{}");

        foreach (var response in new[]
        {
            await _client.GetAsync($"/api/sessions/{id}"),
            await _client.DeleteAsync($"/api/sessions/{id}"),
            await _client.PostJsonAsync($"/api/sessions/{id}/turns", """{ "input": 1 }""")
        })
        {
            Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
                $"Unexpected {(int)response.StatusCode} for {response.RequestMessage!.Method} {response.RequestMessage.RequestUri}");
        }

        Assert.Equal("{}", File.ReadAllText(sentinel));
    }
}
