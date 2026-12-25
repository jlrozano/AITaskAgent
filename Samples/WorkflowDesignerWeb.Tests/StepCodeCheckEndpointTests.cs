using System.Net;
using System.Text.Json.Nodes;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// <c>POST /api/packages/{id}/code/check-step</c> (architecture §14.8): the «Comprobar» of the code dialog of a <c>ScriptStep</c> or a
/// <c>CSharpStep</c> checks the step's code without saving it, with lines and columns of the text sent; and the help topics of the two steps.
/// </summary>
public sealed class StepCodeCheckEndpointTests : IClassFixture<WebTestFactory>
{
    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public StepCodeCheckEndpointTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static List<JsonNode> Diagnostics(JsonNode node) => [.. node["diagnostics"]!.AsArray().Select(d => d!)];

    private async Task<JsonNode> CheckAsync(string id, object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await _client.PostJsonAsync($"/api/packages/{id}/code/check-step", body);
        Assert.Equal(expected, response.StatusCode);
        return (await response.ReadJsonAsync())!;
    }

    [Fact]
    public async Task The_code_of_a_script_step_is_ok_or_carries_the_line_and_column_of_the_text()
    {
        var id = await Pkg.CreateOpenAsync(_client, "step-check-js");

        var ok = await CheckAsync(id, new { language = "javascript", stepType = "ScriptStep", stepId = "totales", text = "progress('x', 1, 2);\nreturn { total: input.a + 1 };" });
        var failed = await CheckAsync(id, new { language = "javascript", stepType = "ScriptStep", stepId = "totales", text = "var a = 1;\nreturn (a;\n" });
        var withoutType = await CheckAsync(id, new { language = "javascript", stepId = "totales", text = "return 1;", uses = Array.Empty<string>() });

        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Empty(Diagnostics(ok));
        Assert.Null(ok["exports"]);
        Assert.False(failed["ok"]!.GetValue<bool>());
        var error = Assert.Single(Diagnostics(failed));
        Assert.Equal("error", error["severity"]!.GetValue<string>());
        Assert.Equal("script_syntax", error["code"]!.GetValue<string>());
        Assert.Equal(2, error["line"]!.GetValue<int>());
        Assert.Equal(10, error["column"]!.GetValue<int>());
        Assert.Null(error["file"]);
        Assert.True(withoutType["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_code_of_a_csharp_step_is_compiled_over_the_saved_shared_file_and_writes_nothing()
    {
        var id = await Pkg.CreateOpenAsync(_client, "step-check-cs");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/csharp/shared", new
        {
            text = "public static class Textos\n{\n    public static string Titulo(string t) => t.ToUpperInvariant();\n}\n",
        })).StatusCode);
        var cache = Path.Combine(_factory.Workspace, "data", "csharp-cache");
        int before = Directory.Exists(cache) ? Directory.GetFiles(cache).Length : 0;

        var ok = await CheckAsync(id, new { language = "csharp", stepType = "CSharpStep", stepId = "Normalizar", text = "call.Progress(\"x\", 1, 2);\nreturn call.Ok(Textos.Titulo(call.InputAs<string>() ?? \"\"));" });
        var failed = await CheckAsync(id, new { language = "csharp", stepType = "CSharpStep", stepId = "Normalizar", text = "var a = 1;\nint b = \"s\";\nreturn call.Ok(a + b);" });

        Assert.True(ok["ok"]!.GetValue<bool>(), ok.ToJsonString());
        Assert.Empty(Diagnostics(ok));
        Assert.False(failed["ok"]!.GetValue<bool>());
        var error = Assert.Single(Diagnostics(failed), d => d["severity"]!.GetValue<string>() == "error");
        Assert.Equal("CS0029", error["code"]!.GetValue<string>());
        Assert.Equal(2, error["line"]!.GetValue<int>());
        Assert.Equal(9, error["column"]!.GetValue<int>());
        Assert.Null(error["file"]);
        Assert.Equal(before, Directory.Exists(cache) ? Directory.GetFiles(cache).Length : 0);
    }

    [Theory]
    [InlineData("""{ "language": "python", "stepId": "s", "text": "x" }""", "unsupported_language")]
    [InlineData("""{ "language": "javascript", "stepId": "s" }""", null)]
    [InlineData("""{ "language": "javascript", "text": "return 1;" }""", null)]
    [InlineData("""{ "language": "javascript", "stepId": " ", "text": "return 1;" }""", null)]
    [InlineData("""{ "language": "javascript", "stepType": "CSharpStep", "stepId": "s", "text": "return 1;" }""", "unsupported_step_type")]
    [InlineData("""{ "language": "csharp", "stepType": "LlmStep", "stepId": "s", "text": "return call.Ok();" }""", "unsupported_step_type")]
    public async Task A_bad_request_is_400(string body, string? code)
    {
        var id = await Pkg.CreateOpenAsync(_client, "step-check-bad-" + Guid.NewGuid().ToString("N")[..8]);

        var node = await CheckAsync(id, JsonNode.Parse(body)!, HttpStatusCode.BadRequest);

        Assert.NotNull(node["error"]);
        Assert.Equal(code, node["code"]?.GetValue<string>());
    }

    [Fact]
    public async Task A_text_over_256_KiB_characters_is_413_a_closed_package_404_and_a_cross_site_check_403()
    {
        var id = await Pkg.CreateOpenAsync(_client, "step-check-big");

        var big = await _client.PostJsonAsync($"/api/packages/{id}/code/check-step", new { language = "javascript", stepId = "s", text = new string('a', 256 * 1024 + 1) });
        var closed = await _client.PostJsonAsync($"/api/packages/{new string('a', 32)}/code/check-step", new { language = "javascript", stepId = "s", text = "" });
        using HttpRequestMessage cross = new(HttpMethod.Post, $"/api/packages/{id}/code/check-step") { Content = Http.JsonBody(new { language = "javascript", stepId = "s", text = "return 1;" }) };
        cross.Headers.Add("Sec-Fetch-Site", "cross-site");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, closed.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(cross)).StatusCode);
    }

    [Fact]
    public async Task A_check_past_the_timeout_answers_200_timed_out()
    {
        using WebTestFactory slow = new() { Extra = new() { ["WorkflowDesigner:CodeCheckTimeoutMilliseconds"] = "1" } };
        var client = slow.CreateClient();
        var id = await Pkg.CreateOpenAsync(client, "step-check-slow");

        // Both check slots are taken, so the request times out waiting for one (GateHold).
        HttpResponseMessage response;
        await using (await GateHold.AllAsync(WorkflowDesignerWeb.Api.CodeEndpoints.CheckGate, 2))
        {
            response = await client.PostJsonAsync($"/api/packages/{id}/code/check-step", new
            {
                language = "csharp", stepId = "s", text = "return call.Ok(\"" + Guid.NewGuid().ToString("N") + "\");",
            });
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await response.ReadJsonAsync())!["timedOut"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_help_topics_of_the_code_steps_are_listed_served_and_named_by_the_catalog()
    {
        var topics = (await (await _client.GetAsync("/api/help")).ReadJsonAsync())!["topics"]!.AsArray().Select(t => t!.GetValue<string>()).ToList();
        var script = await _client.GetAsync("/api/help/step.ScriptStep");
        var csharp = await _client.GetAsync("/api/help/step.CSharpStep");
        var none = await _client.GetAsync("/api/help/step.LlmStep");
        var catalog = (await (await _client.GetAsync("/api/catalog")).ReadJsonAsync())!;

        Assert.Contains("step.ScriptStep", topics);
        Assert.Contains("step.CSharpStep", topics);
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        var scriptNode = (await script.ReadJsonAsync())!;
        Assert.Equal("step.ScriptStep", scriptNode["topic"]!.GetValue<string>());
        Assert.StartsWith("# ScriptStep", scriptNode["markdown"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.StartsWith("# CSharpStep", (await csharp.ReadJsonAsync())!["markdown"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        var help = catalog["steps"]!.AsArray().Where(s => s!["help"] != null).ToDictionary(s => s!["tag"]!.GetValue<string>(), s => s!["help"]!.GetValue<string>());
        Assert.Equal(2, help.Count);
        Assert.Equal("step.ScriptStep", help["ScriptStep"]);
        Assert.Equal("step.CSharpStep", help["CSharpStep"]);
    }
}
