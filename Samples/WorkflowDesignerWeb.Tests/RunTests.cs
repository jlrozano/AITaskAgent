using System.Net;
using System.Text.Json.Nodes;

namespace WorkflowDesignerWeb.Tests;

/// <summary>Runs through HTTP: a complete ScriptStep workflow with its events, errors, limit and cancel. No LLM.</summary>
public sealed class RunTests : IClassFixture<WebTestFactory>
{
    private readonly HttpClient _client;

    public RunTests(WebTestFactory factory) => _client = factory.CreateClient();

    private Task<string> HelloAsync() => Pkg.OpenAsync(_client, "hello-script");

    [Fact]
    public async Task Complete_run_of_the_example_workflow_streams_events_and_returns_the_result()
    {
        var package = await HelloAsync();
        var runId = await Http.StartRunAsync(_client, Samples.HelloRunBody(package));

        var events = await Sse.ReadAllAsync(_client, runId);

        Assert.All(events, e => Assert.Equal("run", e.Event));
        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(e => e.Seq));
        Assert.Equal(events.Select(e => e.Seq), events.Select(e => e.Id!.Value));
        Assert.Equal("run.started", events[0].Type);
        Assert.Equal("run.completed", events[^1].Type);
        Assert.All(events, e => Assert.Equal(runId, e.Data["runId"]!.GetValue<string>()));

        var started = events.Where(e => e.Type == "step.started").Select(e => e.Data["stepId"]!.GetValue<string>()).ToList();
        var completed = events.Where(e => e.Type == "step.completed").Select(e => e.Data["stepId"]!.GetValue<string>()).ToList();
        Assert.Equal(["greet", "shout"], started);
        Assert.Equal(["greet", "shout"], completed);
        Assert.True(events.Single(e => e.Type == "step.completed" && e.Data["stepId"]!.GetValue<string>() == "greet")
            .Data["data"]!["success"]!.GetValue<bool>());
        var log = events.Single(e => e.Type == "log" && e.Data["data"]?["source"]?.GetValue<string>() == "script");
        Assert.Contains("greeting Ana", log.Data["message"]!.GetValue<string>());

        var info = await Http.WaitRunAsync(_client, runId);
        Assert.Equal("completed", info["status"]!.GetValue<string>());
        Assert.Equal("hello-script", info["workflow"]!.GetValue<string>());
        Assert.Equal(package, info["packageId"]!.GetValue<string>());
        Assert.NotNull(info["finishedAt"]);
        Assert.Equal("HELLO, ANA!", info["result"]!["message"]!.GetValue<string>());
        Assert.Equal(11, info["result"]!["length"]!.GetValue<int>());
        Assert.Null(info["error"]);
    }

    [Fact]
    public async Task Run_of_the_saved_zip_works_without_the_package_being_open()
    {
        var package = await Pkg.IdAsync(_client, "hello-script");
        var runId = await Http.StartRunAsync(_client, Samples.HelloRunBody(package, "saved"));

        var info = await Http.WaitRunAsync(_client, runId);

        Assert.Equal("completed", info["status"]!.GetValue<string>());
        Assert.Equal("HELLO, ANA!", info["result"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_working_run_sees_unsaved_edits_and_a_saved_run_runs_the_zip()
    {
        var package = await Pkg.CreateOpenAsync(_client, "edited");
        const string document = """{ "name": "edited", "steps": [ { "id": "s", "type": "ScriptStep", "properties": { "script": "return 'edited';" } } ] }""";
        Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync($"/api/packages/{package}/workflow", $$"""{ "document": {{document}} }""")).StatusCode);

        var working = await Http.WaitRunAsync(_client, await Http.StartRunAsync(_client, $$"""{ "package": "{{package}}", "input": {} }"""));
        Assert.Equal("edited", working["result"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{package}/save", null)).StatusCode);
        var saved = await Http.WaitRunAsync(_client, await Http.StartRunAsync(_client, $$"""{ "package": "{{package}}", "source": "saved", "input": {} }"""));
        Assert.Equal("edited", saved["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task Run_of_an_unsaved_document_works_and_carries_the_package_name()
    {
        var package = await HelloAsync();
        var runId = await Http.StartRunAsync(_client, Samples.InlineRun(package, "inline", "return input.n * 2;", """{ "n": 21 }"""));

        var info = await Http.WaitRunAsync(_client, runId);
        Assert.Equal("completed", info["status"]!.GetValue<string>());
        Assert.Equal(42, info["result"]!.GetValue<int>());
        Assert.Equal("hello-script", info["workflow"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_script_that_throws_ends_failed_with_run_failed_and_the_error()
    {
        var runId = await Http.StartRunAsync(_client, Samples.InlineRun(await HelloAsync(), "boom", "throw new Error('kaboom');"));

        var info = await Http.WaitRunAsync(_client, runId);
        Assert.Equal("failed", info["status"]!.GetValue<string>());
        Assert.Contains("kaboom", info["error"]!.GetValue<string>());

        var events = await Sse.ReadAllAsync(_client, runId);
        Assert.Equal("run.failed", events[^1].Type);
        Assert.Contains(events, e => e.Type == "step.completed" && e.Data["data"]!["success"]!.GetValue<bool>() == false);
    }

    [Fact]
    public async Task Starting_a_workflow_that_does_not_compile_is_422_with_located_errors()
    {
        var package = await HelloAsync();
        var response = await _client.PostJsonAsync("/api/runs",
            $$"""{ "package": "{{package}}", "document": { "name": "x", "steps": [ { "id": "a", "type": "NoSuchStep", "properties": {} } ] }, "input": {} }""");
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        var node = (await response.ReadJsonAsync())!;
        Assert.NotNull(node["error"]);
        Assert.NotEmpty(node["errors"]!.AsArray());
        Assert.NotNull(node["errors"]![0]!["message"]);
    }

    [Fact]
    public async Task Starting_an_unknown_package_is_404_and_a_working_run_of_a_closed_one_too()
    {
        var ghost = new string('d', 32);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{ghost}}", "source": "saved", "input": {} }""")).StatusCode);

        var working = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{ghost}}", "input": {} }""");
        Assert.Equal(HttpStatusCode.NotFound, working.StatusCode);
        Assert.Equal("package_not_open", (await working.ReadJsonAsync())!["code"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostJsonAsync("/api/runs", """{ "package": "../x", "input": {} }""")).StatusCode);
    }

    [Fact]
    public async Task Starting_without_a_package_or_by_workflow_name_is_400()
    {
        var none = await _client.PostJsonAsync("/api/runs", """{ "input": {} }""");
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Contains("package", (await none.ReadJsonAsync())!["error"]!.GetValue<string>());

        var byName = await _client.PostJsonAsync("/api/runs", """{ "workflow": "hello-script", "input": {} }""");
        Assert.Equal(HttpStatusCode.BadRequest, byName.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/runs", """{ "package": "x", "source": "elsewhere", "input": {} }""")).StatusCode);
    }

    [Fact]
    public async Task Unknown_run_is_404_for_state_events_and_cancel()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/runs/nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/runs/nope/events")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/api/runs/nope/cancel", null)).StatusCode);
    }

    [Fact]
    public async Task Second_concurrent_run_is_409_and_cancel_ends_the_first_as_cancelled()
    {
        var package = await HelloAsync();
        var first = await Http.StartRunAsync(_client, Samples.EndlessDocumentRun(package));
        try
        {
            var second = await _client.PostJsonAsync("/api/runs", Samples.EndlessDocumentRun(package));
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
            Assert.NotNull((await second.ReadJsonAsync())!["error"]);
            Assert.Equal("running", (await (await _client.GetAsync($"/api/runs/{first}")).ReadJsonAsync())!["status"]!.GetValue<string>());
        }
        finally
        {
            var cancel = await _client.PostAsync($"/api/runs/{first}/cancel", null);
            Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        }

        var info = await Http.WaitRunAsync(_client, first);
        Assert.Equal("cancelled", info["status"]!.GetValue<string>());
        var events = await Sse.ReadAllAsync(_client, first);
        Assert.Equal("run.cancelled", events[^1].Type);

        // Cancelling a finished run is accepted (idempotent) and the slot is free again.
        Assert.Equal(HttpStatusCode.Accepted, (await _client.PostAsync($"/api/runs/{first}/cancel", null)).StatusCode);
        var next = await Http.StartRunAsync(_client, Samples.HelloRunBody(package));
        Assert.Equal("completed", (await Http.WaitRunAsync(_client, next))["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Run_state_does_not_expose_secrets_from_the_environment()
    {
        var runId = await Http.StartRunAsync(_client, Samples.HelloRunBody(await HelloAsync()));
        var text = await (await _client.GetAsync($"/api/runs/{runId}")).Content.ReadAsStringAsync();
        var events = string.Join("\n", (await Sse.ReadAllAsync(_client, runId)).Select(e => e.Data.ToJsonString()));
        Assert.DoesNotContain("OPENAI_API_KEY", text + events);
    }
}
