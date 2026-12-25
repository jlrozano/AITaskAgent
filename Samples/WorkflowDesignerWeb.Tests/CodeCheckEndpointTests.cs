using System.Net;
using System.Text.Json.Nodes;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// <c>POST /api/packages/{id}/code/check</c> (architecture §14.7): the «Comprobar» of the hook and validator dialogs checks the editor's text
/// without saving it (C# through the package's unit, JavaScript through the script worker) and writes nothing.
/// </summary>
public sealed class CodeCheckEndpointTests : IClassFixture<WebTestFactory>
{
    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public CodeCheckEndpointTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static List<JsonNode> Diagnostics(JsonNode node) => [.. node["diagnostics"]!.AsArray().Select(d => d!)];

    private async Task<JsonNode> CheckAsync(string id, object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await _client.PostJsonAsync($"/api/packages/{id}/code/check", body);
        Assert.Equal(expected, response.StatusCode);
        return (await response.ReadJsonAsync())!;
    }

    [Fact]
    public async Task Csharp_that_compiles_is_ok_and_errors_carry_the_line_and_column_of_the_text()
    {
        var id = await Pkg.CreateOpenAsync(_client, "check-cs");
        const string good = "public static class Hooks\n{\n    [Hook]\n    public static Task P(PostProcessArgs args) => Task.CompletedTask;\n}\n";
        const string bad = "public static class Hooks\n{\n    public static void M()\n    {\n        int a = \"s\";\n    }\n}\n";

        var ok = await CheckAsync(id, new { language = "csharp", text = good });
        var failed = await CheckAsync(id, new { language = "csharp", text = bad });

        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Empty(Diagnostics(ok));
        Assert.Null(ok["exports"]);
        Assert.False(failed["ok"]!.GetValue<bool>());
        var error = Assert.Single(Diagnostics(failed), d => d["severity"]!.GetValue<string>() == "error");
        Assert.Equal("CS0029", error["code"]!.GetValue<string>());
        Assert.Equal(5, error["line"]!.GetValue<int>());
        Assert.Equal(17, error["column"]!.GetValue<int>());
        Assert.Null(error["file"]);
    }

    [Fact]
    public async Task The_unit_rules_apply_as_in_a_compilation()
    {
        var id = await Pkg.CreateOpenAsync(_client, "check-cs-rules");
        const string privateHook = "public static class Hooks\n{\n    [Hook]\n    private static Task P(PostProcessArgs args) => Task.CompletedTask;\n}\n";

        var node = await CheckAsync(id, new { language = "csharp", text = privateHook });

        Assert.False(node["ok"]!.GetValue<bool>());
        Assert.Contains(Diagnostics(node), d => d["code"]!.GetValue<string>() == "WFCS001" && d["line"]!.GetValue<int>() == 4);
    }

    [Fact]
    public async Task Checking_writes_nothing_neither_to_the_package_nor_to_the_compile_cache()
    {
        var id = await Pkg.CreateOpenAsync(_client, "check-nowrite");
        var cache = Path.Combine(_factory.Workspace, "data", "csharp-cache");
        int before = Directory.Exists(cache) ? Directory.GetFiles(cache).Length : 0;

        await CheckAsync(id, new { language = "csharp", text = "public static class Unique_" + Guid.NewGuid().ToString("N") + " { }" });
        await CheckAsync(id, new { language = "javascript", library = "fresh", text = "exports.f = function (args) { return true; };" });

        var shared = (await (await _client.GetAsync($"/api/packages/{id}/csharp/shared")).ReadJsonAsync())!;
        var scripts = (await (await _client.GetAsync($"/api/packages/{id}/scripts")).ReadJsonAsync())!;
        Assert.Null(shared["text"]?.GetValue<string>());
        Assert.Empty(scripts["libraries"]!.AsArray());
        Assert.Equal(before, Directory.Exists(cache) ? Directory.GetFiles(cache).Length : 0);
    }

    [Fact]
    public async Task Javascript_lists_the_exports_and_reports_syntax_load_errors_and_a_missing_function()
    {
        var id = await Pkg.CreateOpenAsync(_client, "check-js");

        var ok = await CheckAsync(id, new { language = "javascript", library = "hooks", function = "f", text = "exports.f = function (args) { };\nexports.g = function () { };\n" });
        var missing = await CheckAsync(id, new { language = "javascript", library = "hooks", function = "zz", text = "exports.f = function (args) { };\n" });
        var syntax = await CheckAsync(id, new { language = "javascript", library = "hooks", text = "exports.f = function (args) {\n  return (1;\n};\n" });
        var throws = await CheckAsync(id, new { language = "javascript", library = "hooks", text = "exports.f = function () { };\n\nthrow new Error('boom');\n" });

        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Equal(["f", "g"], ok["exports"]!.AsArray().Select(e => e!.GetValue<string>()));
        Assert.False(missing["ok"]!.GetValue<bool>());
        Assert.Equal("js_function", Assert.Single(Diagnostics(missing))["code"]!.GetValue<string>());
        Assert.False(syntax["ok"]!.GetValue<bool>());
        var error = Assert.Single(Diagnostics(syntax));
        Assert.Equal("script_syntax", error["code"]!.GetValue<string>());
        Assert.Equal(2, error["line"]!.GetValue<int>());
        Assert.False(throws["ok"]!.GetValue<bool>());
        var load = Assert.Single(Diagnostics(throws));
        Assert.Equal("js_load", load["code"]!.GetValue<string>());
        Assert.Equal(3, load["line"]!.GetValue<int>());
    }

    [Fact]
    public async Task The_text_replaces_the_saved_library_and_another_broken_library_does_not_hide_the_exports()
    {
        var id = await Pkg.CreateOpenAsync(_client, "check-js-other");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/scripts/hooks", new { text = "exports.old = function () { };" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/scripts/broken", new { text = "exports.x = function ( {" })).StatusCode);

        var node = await CheckAsync(id, new { language = "javascript", library = "hooks", function = "fresh", text = "exports.fresh = function (args) { };" });

        Assert.True(node["ok"]!.GetValue<bool>());
        Assert.Equal(["fresh"], node["exports"]!.AsArray().Select(e => e!.GetValue<string>()));
        var other = Assert.Single(Diagnostics(node));
        Assert.Equal("warning", other["severity"]!.GetValue<string>());
        Assert.Equal("scripts/broken.js", other["file"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{ "language": "python", "text": "x" }""", "unsupported_language")]
    [InlineData("""{ "language": "csharp" }""", null)]
    [InlineData("""{ "language": "javascript", "text": "x" }""", "invalid_script_name")]
    [InlineData("""{ "language": "javascript", "library": "../x", "text": "x" }""", "invalid_script_name")]
    public async Task A_bad_request_is_400(string body, string? code)
    {
        var id = await Pkg.CreateOpenAsync(_client, "check-bad-" + Guid.NewGuid().ToString("N")[..8]);

        var node = await CheckAsync(id, JsonNode.Parse(body)!, HttpStatusCode.BadRequest);

        Assert.NotNull(node["error"]);
        Assert.Equal(code, node["code"]?.GetValue<string>());
    }

    [Fact]
    public async Task A_text_over_256_KiB_characters_is_413_and_a_closed_package_404()
    {
        var id = await Pkg.CreateOpenAsync(_client, "check-big");

        var big = await _client.PostJsonAsync($"/api/packages/{id}/code/check", new { language = "csharp", text = new string('a', 256 * 1024 + 1) });
        var closed = await _client.PostJsonAsync($"/api/packages/{new string('a', 32)}/code/check", new { language = "csharp", text = "" });

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, closed.StatusCode);
    }

    [Fact]
    public async Task A_cross_site_check_is_rejected()
    {
        var id = await Pkg.CreateOpenAsync(_client, "check-cross");
        using HttpRequestMessage request = new(HttpMethod.Post, $"/api/packages/{id}/code/check") { Content = Http.JsonBody(new { language = "csharp", text = "" }) };
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task A_check_past_the_timeout_answers_200_timed_out()
    {
        using WebTestFactory slow = new() { Extra = new() { ["WorkflowDesigner:CodeCheckTimeoutMilliseconds"] = "1" } };
        var client = slow.CreateClient();
        var id = await Pkg.CreateOpenAsync(client, "check-slow");

        // Both check slots are taken, so the request times out waiting for one (GateHold).
        HttpResponseMessage response;
        await using (await GateHold.AllAsync(WorkflowDesignerWeb.Api.CodeEndpoints.CheckGate, 2))
        {
            response = await client.PostJsonAsync($"/api/packages/{id}/code/check", new { language = "csharp", text = "public static class S_" + Guid.NewGuid().ToString("N") + " { }" });
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await response.ReadJsonAsync())!["timedOut"]!.GetValue<bool>());
    }
}
