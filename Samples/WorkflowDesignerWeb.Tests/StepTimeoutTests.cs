using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// The <c>timeout</c> of a step over HTTP: the catalog offers whole seconds, a package written with a numeric timeout (an older
/// designer) opens as seconds, validates with a warning and runs, and saving it writes the duration the framework converts.
/// </summary>
public sealed class StepTimeoutTests : IClassFixture<WebTestFactory>
{
    private const string LegacyYaml = "name: legacy\nsteps:\n  - id: s\n    type: ScriptStep\n    timeout: 3200\n    script: return 7;\n";

    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public StepTimeoutTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task<string> OpenLegacyAsync(string name)
    {
        var id = Pkg.WriteZip(_factory.Workspace, name, LegacyYaml);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/open", null)).StatusCode);
        return id;
    }

    [Fact]
    public async Task The_catalog_publishes_the_timeout_of_a_step_as_whole_seconds_from_one()
    {
        var node = (await (await _client.GetAsync("/api/catalog")).ReadJsonAsync())!;

        foreach (var step in node["steps"]!.AsArray())
        {
            var timeout = step!["parameters"]!["properties"]!["timeout"]!;
            Assert.Equal("integer", timeout["type"]!.GetValue<string>());
            Assert.Equal(1, timeout["minimum"]!.GetValue<int>());
        }
    }

    [Fact]
    public async Task A_package_with_a_numeric_timeout_opens_as_seconds_validates_with_a_warning_and_saving_writes_the_duration()
    {
        var id = await OpenLegacyAsync("legacy-timeout");

        var file = (await (await _client.GetAsync($"/api/packages/{id}/workflow")).ReadJsonAsync())!;
        Assert.Equal(3200, file["document"]!["steps"]![0]!["properties"]!["timeout"]!.GetValue<int>());

        var validation = (await (await _client.PostJsonAsync($"/api/packages/{id}/validate", $$"""{ "document": {{file["document"]!.ToJsonString()}} }""")).ReadJsonAsync())!;
        Assert.True(validation["ok"]!.GetValue<bool>());
        var warning = Assert.Single(validation["warnings"]!.AsArray(), w => w!["message"]!.GetValue<string>().Contains("timeout numérico"))!;
        Assert.Equal("s", warning["stepId"]!.GetValue<string>());

        var saved = (await (await _client.PutJsonAsync($"/api/packages/{id}/workflow", $$"""{ "document": {{file["document"]!.ToJsonString()}} }""")).ReadJsonAsync())!;
        Assert.Contains("timeout: 00:53:20", saved["yaml"]!.GetValue<string>());

        var after = (await (await _client.PostJsonAsync($"/api/packages/{id}/validate", $$"""{ "document": {{file["document"]!.ToJsonString()}} }""")).ReadJsonAsync())!;
        Assert.DoesNotContain(after["warnings"]!.AsArray(), w => w!["message"]!.GetValue<string>().Contains("timeout numérico"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("2.5")]
    [InlineData("\"soon\"")]
    public async Task A_timeout_that_is_not_whole_seconds_is_a_located_validation_error(string value)
    {
        var id = await Pkg.CreateOpenAsync(_client, "bad-timeout-" + Guid.NewGuid().ToString("N")[..6]);
        var document = $$"""{ "name": "t", "steps": [ { "id": "s", "type": "ScriptStep", "properties": { "script": "return 1;", "timeout": {{value}} } } ] }""";

        var node = (await (await _client.PostJsonAsync($"/api/packages/{id}/validate", $$"""{ "document": {{document}} }""")).ReadJsonAsync())!;

        Assert.False(node["ok"]!.GetValue<bool>());
        var error = Assert.Single(node["errors"]!.AsArray())!;
        Assert.Equal("s", error["stepId"]!.GetValue<string>());
        Assert.True(error["line"]!.GetValue<int>() >= 1);
        Assert.Contains("timeout", error["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_package_with_a_numeric_timeout_runs_and_a_step_timeout_in_seconds_cuts_a_slow_one()
    {
        var id = await OpenLegacyAsync("legacy-timeout-run");
        var done = await Http.WaitRunAsync(_client, await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "input": {} }"""));
        Assert.Equal("completed", done["status"]!.GetValue<string>());
        Assert.Equal(7, done["result"]!.GetValue<int>());

        const string slow = "const end = Date.now() + 8000; while (Date.now() < end) { }\\nreturn 1;";
        var document = $$"""{ "name": "t", "steps": [ { "id": "s", "type": "ScriptStep", "properties": { "script": "{{slow}}", "timeout": 1 } } ] }""";
        var cut = await Http.WaitRunAsync(_client, await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "document": {{document}}, "input": {} }"""));
        Assert.Equal("failed", cut["status"]!.GetValue<string>());
        Assert.Equal("Timeout", cut["errorType"]!.GetValue<string>());
        Assert.Equal("Step s exceeded its limit of 1 s", cut["error"]!.GetValue<string>());
    }
}
