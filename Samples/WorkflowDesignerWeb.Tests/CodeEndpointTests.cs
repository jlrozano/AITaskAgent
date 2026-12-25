using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesignerWeb.Api;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// The host of <see cref="CodeEndpointTests"/>: completion gets a minute instead of the host's 5 s. These tests check what the
/// completion returns, and the first completion of a run loads Roslyn, which under the load of the full suite can take longer than
/// 5 s and answer <c>timedOut</c> with no items. The cut itself is <see cref="CodeEndpointTests.A_completion_past_the_timeout_answers_200_with_no_items"/>.
/// </summary>
public sealed class CodeCompletionHost : IDisposable
{
    public WebTestFactory Factory { get; } = new() { Extra = new() { ["WorkflowDesigner:CodeCompletionTimeoutMilliseconds"] = "60000" } };

    public void Dispose() => Factory.Dispose();
}

/// <summary><c>POST /api/code/complete</c> (C# completion through the package's unit) and <c>GET /api/code/snippets</c> (validator skeletons).</summary>
public sealed class CodeEndpointTests : IClassFixture<CodeCompletionHost>
{
    private const string Shared = """
        public static class Strings
        {
            public static string Title(string text) => text;
        }
        """;

    private readonly HttpClient _client;

    public CodeEndpointTests(CodeCompletionHost host)
    {
        _client = host.Factory.CreateClient();
    }

    private static object Body(string text, string? packageId = null, string? stepId = "s1", string language = "csharp")
    {
        int caret = text.IndexOf('|', StringComparison.Ordinal);
        return new { language, text = text.Remove(caret, 1), caret, packageId, stepId };
    }

    private static List<string> Labels(JsonNode node) => [.. node["items"]!.AsArray().Select(i => i!["label"]!.GetValue<string>())];

    [Fact]
    public async Task With_an_open_package_a_step_body_sees_the_shared_file_and_the_schemas()
    {
        var id = await Pkg.CreateOpenAsync(_client, "code-complete");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/csharp/shared", new { text = Shared })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/schemas/Person",
            """{ "type": "object", "properties": { "name": { "type": "string" } } }""")).StatusCode);

        var classes = await _client.PostJsonAsync("/api/code/complete", Body("var t = Str|", id));
        var members = (await (await _client.PostJsonAsync("/api/code/complete", Body("return call.|", id))).ReadJsonAsync())!;
        var schema = (await (await _client.PostJsonAsync("/api/code/complete", Body("var p = call.InputAs<Person>()!;\nvar n = p.|", id))).ReadJsonAsync())!;

        Assert.Equal(HttpStatusCode.OK, classes.StatusCode);
        var node = (await classes.ReadJsonAsync())!;
        Assert.Equal("var t = ".Length, node["from"]!.GetValue<int>());
        Assert.Equal("var t = Str".Length, node["to"]!.GetValue<int>());
        var strings = node["items"]!.AsArray().Single(i => i!["label"]!.GetValue<string>() == "Strings")!;
        Assert.Equal("class", strings["kind"]!.GetValue<string>());
        Assert.Null(strings["boost"]);
        Assert.Null(node["timedOut"]);

        Assert.Contains("Ok", Labels(members));
        Assert.Contains("InputAs", Labels(members));
        var input = members["items"]!.AsArray().Single(i => i!["label"]!.GetValue<string>() == "Input")!;
        Assert.Equal("property", input["kind"]!.GetValue<string>());
        Assert.Equal(1, input["boost"]!.GetValue<int>());
        Assert.NotNull(input["detail"]);
        Assert.Contains(Labels(schema), l => l is "Name" or "name");
    }

    [Fact]
    public async Task Without_a_package_only_the_host_references_are_seen()
    {
        var node = (await (await _client.PostJsonAsync("/api/code/complete", Body("var t = Str|", packageId: null))).ReadJsonAsync())!;
        var shared = (await (await _client.PostJsonAsync("/api/code/complete", Body("public static class A { public static void M(ValidateArgs args) { args.| } }", stepId: null))).ReadJsonAsync())!;

        Assert.Contains("String", Labels(node));
        Assert.DoesNotContain("Strings", Labels(node));
        Assert.Contains("Result", Labels(shared));
        Assert.Contains("As", Labels(shared));
    }

    [Theory]
    [InlineData("""{ "language": "javascript", "text": "x", "caret": 1 }""", "unsupported_language")]
    [InlineData("""{ "language": "csharp", "text": "abc", "caret": 4 }""", null)]
    [InlineData("""{ "language": "csharp", "text": "abc", "caret": -1 }""", null)]
    [InlineData("""{ "language": "csharp", "caret": 0 }""", null)]
    public async Task A_bad_request_is_400(string body, string? code)
    {
        var response = await _client.PostJsonAsync("/api/code/complete", body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var node = (await response.ReadJsonAsync())!;
        Assert.NotNull(node["error"]);
        Assert.Equal(code, node["code"]?.GetValue<string>());
    }

    [Fact]
    public async Task A_text_over_256_KiB_characters_is_413()
    {
        var response = await _client.PostJsonAsync("/api/code/complete", new { language = "csharp", text = new string('a', 256 * 1024 + 1), caret = 0 });

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task An_unknown_or_closed_package_is_the_usual_404()
    {
        var unknown = await _client.PostJsonAsync("/api/code/complete", Body("call.|", new string('a', 32)));
        var invalid = await _client.PostJsonAsync("/api/code/complete", Body("call.|", "nope"));

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("package_not_open", (await unknown.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
    }

    [Fact]
    public async Task A_completion_past_the_timeout_answers_200_with_no_items()
    {
        using WebTestFactory slow = new() { Extra = new() { ["WorkflowDesigner:CodeCompletionTimeoutMilliseconds"] = "1" } };
        var client = slow.CreateClient();

        // Both completion slots are taken, so the request waits for one past its 1 ms. Without this the outcome depended on the
        // machine: a warm completion can end before a 1 ms timer fires (Windows timers tick every ~15 ms).
        HttpResponseMessage response;
        await using (await GateHold.AllAsync(CodeEndpoints.Gate, 2))
        {
            response = await client.PostJsonAsync("/api/code/complete", Body("var x = 1;\ncall.|", packageId: null));
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var node = (await response.ReadJsonAsync())!;
        Assert.True(node["timedOut"]!.GetValue<bool>());
        Assert.Empty(node["items"]!.AsArray());
        Assert.Equal("var x = 1;\ncall.".Length, node["from"]!.GetValue<int>());
        Assert.Equal(node["from"]!.GetValue<int>(), node["to"]!.GetValue<int>());
    }

    [Fact]
    public async Task Snippets_are_the_validator_skeletons_with_their_header()
    {
        var node = (await (await _client.GetAsync("/api/code/snippets")).ReadJsonAsync())!;

        // The C# ones; the JavaScript ones (2026-10-23) are checked below.
        var snippets = node["snippets"]!.AsArray().Select(s => s!.AsObject()).Where(s => s["language"]!.GetValue<string>() == "csharp").ToList();
        Assert.Equal(["validator", "resultValidator"], snippets.Select(s => s["name"]!.GetValue<string>()));
        Assert.Equal(["stepValidator", "resultValidator"], snippets.Select(s => s["kind"]!.GetValue<string>()));
        Assert.All(snippets, s =>
        {
            Assert.Equal(["name", "kind", "description", "header", "code", "language", "help"], s.Select(p => p.Key));
            Assert.StartsWith("// args: ", s["header"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.StartsWith(s["header"]!.GetValue<string>() + "\n[", s["code"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Contains(" Nombre(", s["code"]!.GetValue<string>(), StringComparison.Ordinal);
        });
        Assert.Contains("[ResultValidator(", snippets[1]["code"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Snippets_include_the_javascript_validators_with_their_header_and_the_members_of_args()
    {
        var node = (await (await _client.GetAsync("/api/code/snippets")).ReadJsonAsync())!;

        var js = node["snippets"]!.AsArray().Select(s => s!.AsObject()).Where(s => s["language"]!.GetValue<string>() == "javascript").ToList();
        Assert.Equal(["jsValidator", "jsResultValidator"], js.Select(s => s["name"]!.GetValue<string>()));
        Assert.Equal(["stepValidator", "resultValidator"], js.Select(s => s["kind"]!.GetValue<string>()));
        Assert.All(js, s =>
        {
            Assert.StartsWith(s["header"]!.GetValue<string>() + "\nexports.Nombre = function (args) {", s["code"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.StartsWith("// args\n//   result: JSON — solo lectura", s["header"]!.GetValue<string>(), StringComparison.Ordinal);
        });
        Assert.Equal(["args.result", "args.step", "args.step.name", "args.vars"], js[0]["members"]!.AsArray().Select(m => m!["path"]!.GetValue<string>()));
        Assert.Equal(["args.result", "args.vars"], js[1]["members"]!.AsArray().Select(m => m!["path"]!.GetValue<string>()));
        Assert.Equal("lectura/escritura", js[0]["members"]![3]!["access"]!.GetValue<string>());
        Assert.Equal(["validator", "resultValidator"], js.Select(s => s["help"]!.GetValue<string>()));
    }

    [Fact]
    public async Task The_help_topics_are_listed_and_each_one_is_markdown_and_nothing_else_is_reachable()
    {
        var list = (await (await _client.GetAsync("/api/help")).ReadJsonAsync())!;
        var topics = list["topics"]!.AsArray().Select(t => t!.GetValue<string>()).ToList();
        var post = await _client.GetAsync("/api/help/hook.postProcess");
        var missing = await _client.GetAsync("/api/help/nope");
        var traversal = await _client.GetAsync("/api/help/..%2FWorkflowDesigner.Core.csproj");

        Assert.Contains("hooks", topics);
        Assert.Contains("validator", topics);
        Assert.Contains("hook.parseResponse", topics);
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        var node = (await post.ReadJsonAsync())!;
        Assert.Equal("hook.postProcess", node["topic"]!.GetValue<string>());
        Assert.StartsWith("# postProcess", node["markdown"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("help_topic_not_found", (await missing.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, traversal.StatusCode);
    }

    [Fact]
    public async Task The_catalog_lists_selectConversation_and_only_onConversationCreated_stays_csharp_only()
    {
        var catalog = (await (await _client.GetAsync("/api/catalog")).ReadJsonAsync())!;
        var slots = catalog["steps"]!.AsArray().Single(s => s!["tag"]!.GetValue<string>() == "LlmStep")!["hookSlots"]!.AsArray()
            .ToDictionary(s => s!["name"]!.GetValue<string>(), s => s!);
        var help = (await (await _client.GetAsync("/api/help/hook.selectConversation")).ReadJsonAsync())!;

        var select = slots["selectConversation"];
        Assert.Equal("Func<SelectConversationArgs, Task>", select["signature"]!.GetValue<string>());
        Assert.Equal(["csharp", "javascript"], select["languages"]!.AsArray().Select(l => l!.GetValue<string>()));
        Assert.Contains(select["jsMembers"]!.AsArray(), m => m!["path"]!.GetValue<string>() == "args.useHistory" && m["access"]!.GetValue<string>() == "lectura/escritura");
        Assert.Equal(["onConversationCreated"], slots.Where(s => s.Value["jsUnsupported"] is not null).Select(s => s.Key));
        foreach (var name in new[] { "enrichActivityBefore", "enrichActivityAfter", "enrichStarted", "enrichCompleted", "configureRequest" })
        {
            Assert.Equal(["csharp", "javascript"], slots[name]["languages"]!.AsArray().Select(l => l!.GetValue<string>()));
        }

        Assert.StartsWith("# selectConversation", help["markdown"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_args_dot_in_a_hook_the_members_come_with_their_meaning()
    {
        var id = await Pkg.CreateOpenAsync(_client, "code-complete-hook");
        const string text = "public static class Hooks\n{\n    [Hook]\n    public static Task P(PostProcessArgs args)\n    {\n        var r = args.|;\n        return Task.CompletedTask;\n    }\n}\n";

        var node = (await (await _client.PostJsonAsync("/api/code/complete", Body(text, id, stepId: null))).ReadJsonAsync())!;

        var result = node["items"]!.AsArray().Single(i => i!["label"]!.GetValue<string>() == "Result")!;
        Assert.Equal("property", result["kind"]!.GetValue<string>());
        Assert.Contains("asígnale otro", result["info"]!.GetValue<string>(), StringComparison.Ordinal);
    }
}
