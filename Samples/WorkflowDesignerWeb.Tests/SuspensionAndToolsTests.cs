using System.Net;
using System.Text.Json.Nodes;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// The endpoints of architecture §10 on packages: the config with Storage/FileTools/Mcp, <c>/packages/{id}/tools</c>, runs
/// with <c>context</c>, suspension (<c>/runs/suspended</c>, resume, discard) and a restart of the backend. No LLM.
/// </summary>
public sealed class SuspensionAndToolsTests : IClassFixture<WebTestFactory>
{
    private const string AskYaml = """
        name: ask
        steps:
          - id: prepare
            type: ScriptStep
            script: |
              return { order: input.order };
          - id: ask
            type: SuspendStep
            message: "Approve order {{input.order}}?"
            outputSchema: Approval
          - id: finish
            type: ScriptStep
            script: |
              return { approved: input.approved };
        """;

    private const string FileStorage = """
        { "Providers": {}, "Profiles": {}, "Storage": { "Context": { "Type": "file", "Directory": "contexts" } } }
        """;

    private const string ApprovalSchema = """{ "type": "object", "properties": { "approved": { "type": "boolean" } }, "required": ["approved"] }""";

    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;
    private readonly string _ask;
    private readonly string _askFile;

    public SuspensionAndToolsTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        // `ask`: contexts in memory (no Storage in its config); `ask-file`: contexts on disk, under the package's data folder.
        _ask = Pkg.Ensure(factory.Workspace, "ask", AskYaml, schemas: new() { ["Approval"] = ApprovalSchema });
        _askFile = Pkg.Ensure(factory.Workspace, "ask-file", AskYaml, FileStorage, new() { ["Approval"] = ApprovalSchema });
    }

    private async Task<string> SuspendAsync(string? package = null)
    {
        var runId = await Http.StartRunAsync(_client, $$"""{ "package": "{{package ?? _ask}}", "source": "saved", "input": { "order": 7 } }""");
        var info = await Http.WaitRunAsync(_client, runId);
        Assert.Equal("suspended", info["status"]!.GetValue<string>());
        return runId;
    }

    [Fact]
    public async Task Tools_lists_the_file_tools_with_their_source_and_schema()
    {
        var id = await Pkg.OpenAsync(_client, "hello-script");
        var response = await _client.GetAsync($"/api/packages/{id}/tools");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var tools = (await response.ReadJsonAsync())!.AsArray();
        var viewFile = tools.Single(t => t!["name"]!.GetValue<string>() == "view_file")!;
        Assert.Equal("FileTools", viewFile["source"]!.GetValue<string>());
        Assert.Equal("object", viewFile["parameters"]!["type"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(viewFile["description"]!.GetValue<string>()));
    }

    [Fact]
    public async Task The_catalog_marks_llm_tools_with_the_tools_editor()
    {
        var catalog = await (await _client.GetAsync("/api/catalog")).ReadJsonAsync();
        var llm = catalog!["steps"]!.AsArray().Single(s => s!["tag"]!.GetValue<string>() == "LlmStep")!;
        Assert.Equal("tools", llm["parameters"]!["properties"]!["tools"]!["x-editor"]!.GetValue<string>());
    }

    [Fact]
    public async Task Config_sections_round_trip_with_mcp_secrets_masked_and_encrypted()
    {
        var id = await Pkg.CreateOpenAsync(_client, "sections");
        var config = (await (await _client.GetAsync($"/api/packages/{id}/config")).ReadJsonAsync())!.AsObject();
        config["Storage"] = JsonNode.Parse("""{ "Context": { "Type": "memory" }, "Conversation": { "Type": "file", "Directory": "conversations" } }""");
        config["FileTools"] = JsonNode.Parse("""{ "Enabled": true, "RootDirectory": "", "AdditionalAllowedDirectories": [ "${HOME}/docs" ] }""");
        config["Mcp"] = JsonNode.Parse("""
            [ { "Name": "remote", "TransportType": "StreamableHttp", "Url": "http://127.0.0.1:1/mcp",
                "Headers": { "Authorization": "Bearer web-secret-123" }, "TimeoutSeconds": 5 } ]
            """);

        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config", config.ToJsonString()));

        var text = await (await _client.GetAsync($"/api/packages/{id}/config")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("web-secret-123", text);
        Assert.DoesNotContain("enc:v1:", text);
        var shown = JsonNode.Parse(text)!;
        Assert.Equal("********", shown["Mcp"]![0]!["Headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal("${HOME}/docs", shown["FileTools"]!["AdditionalAllowedDirectories"]![0]!.GetValue<string>());

        // What GET returned goes back unchanged: the stored secret is kept (checked in the zip once saved).
        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config", text));
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/save", null)).StatusCode);
        var stored = WorkflowDesigner.Core.Packages.PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "sections")).TryGetText("config.json")!;
        Assert.Contains("enc:v1:", stored);
        Assert.DoesNotContain("web-secret-123", stored);
    }

    [Theory]
    [InlineData("""{ "Mcp": [ { "Name": "x", "TransportType": "Telepathy" } ] }""", "TransportType")]
    [InlineData("""{ "Storage": { "Context": { "Type": "file" } } }""", "Directory")]
    public async Task Invalid_sections_are_422_with_the_errors(string body, string expected)
    {
        var id = await Pkg.CreateOpenAsync(_client, "invalid-" + Guid.NewGuid().ToString("N")[..8]);
        var response = await _client.PutJsonAsync($"/api/packages/{id}/config", body);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var errors = (await response.ReadJsonAsync())!["errors"]!.AsArray().Select(e => e!.GetValue<string>());
        Assert.Contains(errors, e => e.Contains(expected));
    }

    [Fact]
    public async Task A_suspended_run_ends_its_stream_with_run_suspended_and_resumes_as_a_new_run()
    {
        var first = await SuspendAsync();

        var events = await Sse.ReadAllAsync(_client, first);
        var last = events[^1];
        Assert.Equal("run.suspended", last.Type);
        Assert.Equal("ask", last.Data["data"]!["stepId"]!.GetValue<string>());
        Assert.Equal("Approve order 7?", last.Data["data"]!["message"]!.GetValue<string>());

        var suspended = (await (await _client.GetAsync("/api/runs/suspended")).ReadJsonAsync())!.AsArray();
        var entry = suspended.Single(s => s!["runId"]!.GetValue<string>() == first)!;
        Assert.Equal("ask", entry["workflow"]!.GetValue<string>());
        Assert.Equal("ask", entry["stepId"]!.GetValue<string>());
        Assert.True(entry["resumable"]!.GetValue<bool>());

        var resume = await _client.PostJsonAsync($"/api/runs/{first}/resume", """{ "response": { "approved": true } }""");
        Assert.Equal(HttpStatusCode.Accepted, resume.StatusCode);
        var second = (await resume.ReadJsonAsync())!["runId"]!.GetValue<string>();
        Assert.NotEqual(first, second);

        var resumedEvents = await Sse.ReadAllAsync(_client, second);
        var resumed = resumedEvents.Single(e => e.Type == "run.resumed");
        Assert.Equal(first, resumed.Data["data"]!["resumedFrom"]!.GetValue<string>());
        Assert.Equal("run.completed", resumedEvents[^1].Type);
        Assert.DoesNotContain(resumedEvents, e => e.Type == "step.started" && e.Data["stepId"]!.GetValue<string>() == "prepare");

        var info = await Http.WaitRunAsync(_client, second);
        Assert.True(info["result"]!["approved"]!.GetValue<bool>());
        Assert.Equal(first, info["resumedFrom"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync($"/api/runs/{first}/resume", """{ "response": true }""")).StatusCode);
    }

    [Fact]
    public async Task A_rejected_response_suspends_again_with_the_reason()
    {
        var first = await SuspendAsync();

        var resume = await _client.PostJsonAsync($"/api/runs/{first}/resume", """{ "response": { "approved": "maybe" } }""");
        var second = (await resume.ReadJsonAsync())!["runId"]!.GetValue<string>();
        var info = await Http.WaitRunAsync(_client, second);

        Assert.Equal("suspended", info["status"]!.GetValue<string>());
        Assert.Contains("approved", info["suspension"]!["rejectionReason"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/runs/suspended/{second}")).StatusCode);
    }

    [Fact]
    public async Task Discarding_a_suspended_run_is_204_then_404_and_a_running_run_is_409()
    {
        var first = await SuspendAsync();

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/runs/suspended/{first}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/runs/suspended/{first}")).StatusCode);
        var suspended = (await (await _client.GetAsync("/api/runs/suspended")).ReadJsonAsync())!.AsArray();
        Assert.DoesNotContain(suspended, s => s!["runId"]!.GetValue<string>() == first);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync($"/api/runs/{first}/resume", """{ "response": true }""")).StatusCode);

        var endless = await Http.StartRunAsync(_client, Samples.EndlessDocumentRun(await Pkg.OpenAsync(_client, "hello-script")));
        var conflict = await _client.DeleteAsync($"/api/runs/suspended/{endless}");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.NotNull((await conflict.ReadJsonAsync())!["error"]);
        await _client.PostAsync($"/api/runs/{endless}/cancel", null);
        await Http.WaitRunAsync(_client, endless);
    }

    [Fact]
    public async Task Cancelling_a_suspended_run_discards_it()
    {
        var first = await SuspendAsync();

        var cancel = await _client.PostAsync($"/api/runs/{first}/cancel", null);

        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        Assert.Equal("cancelled", (await cancel.ReadJsonAsync())!["status"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync($"/api/runs/{first}/resume", """{ "response": true }""")).StatusCode);
    }

    [Fact]
    public async Task Resume_errors_are_400_without_body_and_404_for_unknown_runs()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync($"/api/runs/{new string('a', 32)}/resume", """{ "response": 1 }""")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync("/api/runs/suspended/not-a-run")).StatusCode);

        var first = await SuspendAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync($"/api/runs/{first}/resume", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/runs/suspended/{first}")).StatusCode);
    }

    [Fact]
    public async Task A_run_context_with_an_unsafe_conversation_id_is_400()
    {
        var response = await _client.PostJsonAsync("/api/runs",
            $$"""{ "package": "{{await Pkg.OpenAsync(_client, "hello-script")}}", "input": { "name": "Ana" }, "context": { "conversationId": "../../escape" } }""");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task After_a_restart_a_run_suspended_with_memory_storage_is_listed_but_resuming_it_is_409()
    {
        var first = await SuspendAsync();

        using var restarted = new WebTestFactory { Extra = { ["WorkflowDesigner:Workspace"] = _factory.Workspace } };
        using var client = restarted.CreateClient();

        var suspended = (await (await client.GetAsync("/api/runs/suspended")).ReadJsonAsync())!.AsArray();
        Assert.False(suspended.Single(s => s!["runId"]!.GetValue<string>() == first)!["resumable"]!.GetValue<bool>());
        Assert.Equal("suspended", (await (await client.GetAsync($"/api/runs/{first}")).ReadJsonAsync())!["status"]!.GetValue<string>());

        var resume = await client.PostJsonAsync($"/api/runs/{first}/resume", """{ "response": { "approved": true } }""");
        Assert.Equal(HttpStatusCode.Conflict, resume.StatusCode);
        Assert.Contains("memory", (await resume.ReadJsonAsync())!["error"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/runs/suspended/{first}")).StatusCode);
    }

    [Fact]
    public async Task After_a_restart_a_run_suspended_with_file_storage_resumes_from_the_data_folder()
    {
        var first = await SuspendAsync(_askFile);
        Assert.True(Directory.Exists(Path.Combine(_factory.Workspace, "data", "packages", _askFile, "contexts")));

        using var restarted = new WebTestFactory { Extra = { ["WorkflowDesigner:Workspace"] = _factory.Workspace } };
        using var client = restarted.CreateClient();

        var suspended = (await (await client.GetAsync("/api/runs/suspended")).ReadJsonAsync())!.AsArray();
        var entry = suspended.Single(s => s!["runId"]!.GetValue<string>() == first)!;
        Assert.True(entry["resumable"]!.GetValue<bool>());
        Assert.Equal("ask-file", entry["workflow"]!.GetValue<string>());

        var resume = await client.PostJsonAsync($"/api/runs/{first}/resume", """{ "response": { "approved": true } }""");
        Assert.Equal(HttpStatusCode.Accepted, resume.StatusCode);
        var info = await Http.WaitRunAsync(client, (await resume.ReadJsonAsync())!["runId"]!.GetValue<string>());
        Assert.Equal("completed", info["status"]!.GetValue<string>());
        Assert.True(info["result"]!["approved"]!.GetValue<bool>());
    }
}
