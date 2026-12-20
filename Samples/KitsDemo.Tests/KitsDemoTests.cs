using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using KitsDemo.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace KitsDemo.Tests;

/// <summary>A model that answers with fixed chunks, optionally asks for one tool on its first request, and remembers what it was asked.</summary>
internal sealed class FakeLlm(string name, params string[] chunks) : ILlmService
{
    public List<string> Models { get; } = [];

    /// <summary>The messages (with their attachments) of each request.</summary>
    public List<List<Message>> Requests { get; } = [];

    /// <summary>The tool names offered in each request.</summary>
    public List<string[]> ToolsOffered { get; } = [];

    /// <summary>When set, the first request answers with this tool call instead of text.</summary>
    public (string Name, string Arguments)? FirstCallsTool { get; set; }

    public string Name => name;

    /// <summary>The options of each request.</summary>
    public List<Newtonsoft.Json.Linq.JObject> Options { get; } = [];

    /// <summary>What the service says about itself; null: the generic schema.</summary>
    public AITaskAgent.LLM.Configuration.LlmProviderDescription? Description { get; set; }

    public AITaskAgent.LLM.Configuration.LlmProviderDescription Describe() => Description ?? AITaskAgent.LLM.Configuration.LlmProviderDescription.Generic;

    public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Models.Add(request.Model);
        Options.Add((Newtonsoft.Json.Linq.JObject)request.Options.DeepClone());
        Requests.Add(request.Conversation.GetMessagesForRequest(useSlidingWindow: false));
        ToolsOffered.Add([.. (request.Tools ?? []).Select(t => t.Name)]);
        if (FirstCallsTool is { } call && Models.Count == 1)
        {
            yield return new LlmStreamChunk
            {
                Delta = "",
                ToolCallUpdates = [new ToolCallUpdate { Index = 0, ToolCallId = "call-1", FunctionName = call.Name, FunctionArgumentsUpdate = call.Arguments }],
            };
            yield return new LlmStreamChunk { Delta = "", IsComplete = true, FinishReason = AITaskAgent.LLM.Constants.FinishReason.ToolCalls, PromptTokens = 4, CompletionTokens = 1 };
            yield break;
        }

        foreach (string chunk in chunks)
        {
            yield return new LlmStreamChunk { Delta = chunk };
            await Task.Yield();
        }

        yield return new LlmStreamChunk { Delta = "", IsComplete = true, FinishReason = AITaskAgent.LLM.Constants.FinishReason.Stop, PromptTokens = 3, CompletionTokens = 2 };
    }

    public int EstimateTokenCount(string text) => text.Length / 4;

    public int GetMaxContextTokens(string? model = null) => 8192;
}

public sealed class KitsDemoTests : IAsyncDisposable
{
    private const string Config = """
        {
          "AITaskAgent": { "LlmProviders": {
            "Providers": {
              "pa": { "ServiceType": "fake-a", "BaseUrl": "http://a.test" },
              "pb": { "ServiceType": "fake-b", "BaseUrl": "http://b.test" }
            },
            "Profiles": {
              "ra": { "Provider": "pa", "Model": "model-a" },
              "rb": { "Provider": "pb", "Model": "model-b" }
            },
            "DefaultProfile": "ra"
          } }
        }
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kitsdemo-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeLlm _a = new("fake-a", "Ho", "la ", "mundo");
    private readonly FakeLlm _b = new("fake-b", "desde B");
    private WebApplication? _app;

    private async Task<HttpClient> StartAsync(string? llmJson = Config, Action<IServiceCollection>? services = null, string? searxngUrl = "")
    {
        Directory.CreateDirectory(_dir);
        if (llmJson is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(_dir, "llm.json"), llmJson);
        }

        _app = KitsDemoApp.Build(
            [],
            b =>
            {
                b.WebHost.UseTestServer();
                // The environment of the machine running the tests must not decide whether web_search exists.
                b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TAVILY_API_KEY"] = "",
                    ["KitsDemo:Search:TavilyApiKey"] = "",
                    ["KitsDemo:Search:SearxngUrl"] = searxngUrl,
                });
            },
            s => { s.AddSingleton<ILlmService>(_a); s.AddSingleton<ILlmService>(_b); services?.Invoke(s); },
            _dir);
        await _app.StartAsync();
        HttpClient client = _app.GetTestClient();

        // The demo's own texts follow the client's language: these tests pin the Spanish ones.
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("es");
        return client;
    }

    private static async Task<List<JsonObject>> ChatAsync(HttpClient client, string text, string session = "s1", JsonObject? options = null)
    {
        JsonObject request = new() { ["type"] = "message", ["text"] = text };
        if (options is not null)
        {
            request["options"] = options;
        }

        using StringContent body = new(request.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response = await client.PostAsync($"/api/chat/sessions/{session}/messages", body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        string sse = await response.Content.ReadAsStringAsync();
        return [.. sse.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(block => (JsonObject)JsonNode.Parse(block.Split('\n').Single(l => l.StartsWith("data: ", StringComparison.Ordinal))[6..])!)];
    }

    private const string ReasoningConfig = """
        {
          "AITaskAgent": { "LlmProviders": {
            "Providers": {
              "pa": { "ServiceType": "fake-a", "BaseUrl": "http://a.test", "Inference": { "Options": { "effort": "medium" } } },
              "pb": { "ServiceType": "fake-b", "BaseUrl": "http://b.test" }
            },
            "Profiles": {
              "ra": { "Provider": "pa", "Model": "model-a", "Inference": { "Options": { "effort": "low" } } },
              "ra2": { "Provider": "pa", "Model": "model-a" },
              "rb": { "Provider": "pb", "Model": "model-b" }
            },
            "DefaultProfile": "ra"
          } }
        }
        """;

    private void MarkReasoningOnA()
    {
        NJsonSchema.JsonSchema schema = AITaskAgent.LLM.Configuration.LlmProviderSchema.AddBaseUrl(AITaskAgent.LLM.Configuration.LlmProviderSchema.Create("fake a"), "Base URL.");
        AITaskAgent.LLM.Configuration.LlmProviderSchema.AddOption(schema, "effort", NJsonSchema.JsonObjectType.String, "Effort.", AITaskAgent.LLM.Configuration.LlmProviderSchema.AllScopes);
        AITaskAgent.LLM.Configuration.LlmProviderSchema.MarkReasoning(schema, "effort", ["low", "medium", "high"], closed: true);
        _a.Description = new AITaskAgent.LLM.Configuration.LlmProviderDescription(schema);
    }

    [Fact]
    public async Task Models_list_the_reasoning_option_of_each_profile_and_provider_with_its_value_in_effect()
    {
        MarkReasoningOnA();
        HttpClient client = await StartAsync(ReasoningConfig);

        JsonNode models = JsonNode.Parse(await client.GetStringAsync("/api/chat/models"))!;
        JsonNode Profile(string name) => models["profiles"]!.AsArray().Single(r => (string)r!["name"]! == name)!;
        JsonNode Provider(string name) => models["providers"]!.AsArray().Single(p => (string)p!["name"]! == name)!;

        Assert.Equal("effort", (string)Profile("ra")["reasoning"]!["key"]!);
        Assert.Equal(["low", "medium", "high"], Profile("ra")["reasoning"]!["levels"]!.AsArray().Select(l => (string)l!));
        Assert.True((bool)Profile("ra")["reasoning"]!["closed"]!);
        Assert.Equal("low", (string)Profile("ra")["reasoning"]!["value"]!);
        Assert.Equal("medium", (string)Profile("ra2")["reasoning"]!["value"]!);
        Assert.Equal("medium", (string)Provider("pa")["reasoning"]!["value"]!);
        Assert.Null(Profile("rb")["reasoning"]);
        Assert.Null(Provider("pb")["reasoning"]);
    }

    [Fact]
    public async Task An_llm_json_with_the_legacy_keys_lists_its_entries_as_profiles_and_the_chat_runs_on_its_default()
    {
        // The keys before profiles: Roles, DefaultRole and an entry with a SystemPrompt (read as an anonymous agent).
        const string legacy = """
            {
              "AITaskAgent": { "LlmProviders": {
                "Providers": {
                  "pa": { "ServiceType": "fake-a", "BaseUrl": "http://a.test" },
                  "pb": { "ServiceType": "fake-b", "BaseUrl": "http://b.test" }
                },
                "Roles": {
                  "old-a": { "Provider": "pa", "Model": "model-a" },
                  "old-b": { "Provider": "pb", "Model": "model-b", "SystemPrompt": "Be brief." }
                },
                "DefaultRole": "old-b"
              } }
            }
            """;
        HttpClient client = await StartAsync(legacy);

        JsonNode models = JsonNode.Parse(await client.GetStringAsync("/api/chat/models"))!;
        List<JsonObject> events = await ChatAsync(client, "hola");

        Assert.Equal("old-b", (string)models["defaultProfile"]!);
        Assert.Null(models["defaultRole"]);
        Assert.Null(models["roles"]);
        Assert.Equal(
            new HashSet<(string, string, string)> { ("old-a", "pa", "model-a"), ("old-b", "pb", "model-b") },
            models["profiles"]!.AsArray().Select(p => ((string)p!["name"]!, (string)p["provider"]!, (string)p["model"]!)).ToHashSet());
        Assert.Equal("completed", (string)events[^1]["reason"]!);
        Assert.Equal(["model-b"], _b.Models);
        Assert.Empty(_a.Models);
    }

    [Fact]
    public async Task The_reasoning_of_a_turn_replaces_the_marked_key_for_that_turn_only()
    {
        MarkReasoningOnA();
        HttpClient client = await StartAsync(ReasoningConfig);

        await ChatAsync(client, "uno", options: new JsonObject { ["reasoning"] = "high" });
        await ChatAsync(client, "dos", session: "s2");

        Assert.Equal("high", (string?)_a.Options[0]["effort"]);
        Assert.Equal("low", (string?)_a.Options[1]["effort"]);
        JsonNode models = JsonNode.Parse(await client.GetStringAsync("/api/chat/models"))!;
        Assert.Equal("low", (string)models["profiles"]!.AsArray().Single(r => (string)r!["name"]! == "ra")!["reasoning"]!["value"]!);
    }

    [Fact]
    public async Task A_reasoning_for_a_service_that_marks_none_is_ignored_with_a_notice()
    {
        HttpClient client = await StartAsync();

        List<JsonObject> events = await ChatAsync(client, "hola", options: new JsonObject { ["reasoning"] = "high" });

        Assert.Contains(events, e => (string)e["type"]! == "notice" && (string)e["code"]! == "reasoning.unsupported");
        Assert.Null(_a.Options[0]["effort"]);
    }

    [Fact]
    public async Task Chat_streams_the_model_text_in_order_and_closes_with_done()
    {
        HttpClient client = await StartAsync();

        List<JsonObject> events = await ChatAsync(client, "hola");

        Assert.Equal(["turn.start", "text.delta", "text.delta", "text.delta", "usage", "done"], events.Select(e => (string)e["type"]!));
        Assert.Equal("Hola mundo", string.Concat(events.Where(e => (string)e["type"]! == "text.delta").Select(e => (string)e["text"]!)));
        Assert.Equal(Enumerable.Range(0, events.Count), events.Select(e => (int)e["seq"]!));
        Assert.Single(events.Select(e => (string)e["turnId"]!).Distinct());
        Assert.Equal("completed", (string)events[^1]["reason"]!);
        Assert.Equal(["model-a"], _a.Models);
    }

    [Fact]
    public async Task Changing_the_default_profile_through_the_config_endpoint_changes_the_service_used_by_the_next_turn()
    {
        HttpClient client = await StartAsync();
        await ChatAsync(client, "uno");

        HttpResponseMessage get = await client.GetAsync("/api/llm-config/environment");
        JsonNode env = JsonNode.Parse(await get.Content.ReadAsStringAsync())!;
        env["DefaultProfile"] = "rb";
        using StringContent put = new(env.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage saved = await client.PutAsync("/api/llm-config/environment", put);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        List<JsonObject> events = await ChatAsync(client, "dos");

        Assert.Equal("desde B", string.Concat(events.Where(e => (string)e["type"]! == "text.delta").Select(e => (string)e["text"]!)));
        Assert.Equal(["model-a"], _a.Models);
        Assert.Equal(["model-b"], _b.Models);
    }

    [Fact]
    public async Task Without_a_default_profile_the_chat_answers_an_error_that_points_to_the_configuration_tab()
    {
        HttpClient client = await StartAsync("{ \"AITaskAgent\": { \"LlmProviders\": { \"Providers\": {}, \"Profiles\": {} } } }");

        List<JsonObject> events = await ChatAsync(client, "hola");

        Assert.Equal(["turn.start", "error", "done"], events.Select(e => (string)e["type"]!));
        Assert.Equal("chat.notConfigured", (string)events[1]["code"]!);
        Assert.Contains("Configuración", (string)events[1]["message"]!);
        Assert.Equal("error", (string)events[2]["reason"]!);
    }

    [Fact]
    public async Task The_service_types_come_from_the_registered_services()
    {
        HttpClient client = await StartAsync();

        JsonArray types = (JsonArray)JsonNode.Parse(await client.GetStringAsync("/api/llm-config/service-types"))!;
        string[] names = [.. types.Select(t => (string)t!["name"]!)];

        Assert.Contains("claude-code", names);
        Assert.Contains("copilot-cli", names);
        Assert.Contains("openai", names);
        Assert.Contains("fake-a", names);
    }

    private static string[] Types(IEnumerable<JsonObject> events) => [.. events.Select(e => (string)e["type"]!)];

    [Fact]
    public async Task A_tool_requested_by_the_model_runs_in_the_framework_loop_and_the_chat_gets_the_tool_events_in_order()
    {
        _a.FirstCallsTool = ("get_current_time", "{}");
        HttpClient client = await StartAsync();

        List<JsonObject> events = await ChatAsync(client, "what time is it?", options: new JsonObject { ["tools"] = new JsonArray("get_current_time") });

        string[] types = Types(events);
        Assert.Equal("turn.start", types[0]);
        Assert.Equal("done", types[^1]);
        int started = Array.IndexOf(types, "tool.started"), completed = Array.IndexOf(types, "tool.completed"), firstText = Array.IndexOf(types, "text.delta");
        Assert.InRange(started, 1, completed - 1);
        Assert.InRange(firstText, completed + 1, types.Length - 2);
        Assert.Equal("get_current_time", (string)events[started]["name"]!);
        Assert.Equal((string)events[started]["callId"]!, (string)events[completed]["callId"]!);
        Assert.True((bool)events[completed]["ok"]!);
        Assert.Contains("utc:", (string)events[completed]["output"]!);
        Assert.Equal("Hola mundo", string.Concat(events.Where(e => (string)e["type"]! == "text.delta").Select(e => (string)e["text"]!)));
        Assert.Equal(2, _a.Models.Count);                                   // the request with the tool call and the one with its result
        Assert.Contains(_a.Requests[1], m => m.Role == "tool");
        Assert.Equal(1, (int)events[^1]["toolCalls"]!);
    }

    [Fact]
    public async Task Only_the_tools_the_panel_switches_on_are_offered_to_the_model()
    {
        HttpClient client = await StartAsync();

        await ChatAsync(client, "hola");
        await ChatAsync(client, "otra", "s2", new JsonObject { ["tools"] = new JsonArray("web_fetch", "no_such_tool") });

        Assert.Empty(_a.ToolsOffered[0]);
        Assert.Equal(["web_fetch"], _a.ToolsOffered[1]);
    }

    [Fact]
    public async Task web_search_is_not_offered_without_a_search_engine_and_is_with_SearXNG_configured()
    {
        HttpClient without = await StartAsync();
        JsonArray none = (JsonArray)JsonNode.Parse(await without.GetStringAsync("/api/chat/tools"))!;
        Assert.DoesNotContain("web_search", none.Select(t => (string)t!["name"]!));
        Assert.Contains("web_fetch", none.Select(t => (string)t!["name"]!));
        await DisposeAsync();

        HttpClient with = await StartAsync(searxngUrl: "http://127.0.0.1:8888");
        JsonArray some = (JsonArray)JsonNode.Parse(await with.GetStringAsync("/api/chat/tools"))!;
        Assert.Contains("web_search", some.Select(t => (string)t!["name"]!));
    }

    [Fact]
    public async Task The_turn_uses_the_model_chosen_in_the_request_and_says_so_in_turn_start()
    {
        HttpClient client = await StartAsync();

        List<JsonObject> byModel = await ChatAsync(client, "uno", "s1", new JsonObject { ["modelRef"] = new JsonObject { ["profileId"] = "pb", ["modelId"] = "model-b2" } });
        List<JsonObject> byProfile = await ChatAsync(client, "dos", "s2", new JsonObject { ["profile"] = "rb" });
        List<JsonObject> unknown = await ChatAsync(client, "tres", "s3", new JsonObject { ["profile"] = "nope" });
        // The legacy option name is still read, as an alias of "profile".
        List<JsonObject> byAlias = await ChatAsync(client, "cuatro", "s4", new JsonObject { ["role"] = "rb" });

        Assert.Empty(_a.Models);
        Assert.Equal(["model-b2", "model-b", "model-b"], _b.Models);
        Assert.Equal("pb", (string)byModel[0]["modelRef"]!["profileId"]!);
        Assert.Equal("model-b2", (string)byModel[0]["modelRef"]!["modelId"]!);
        Assert.Equal("model-b", (string)byProfile[0]["model"]!);
        Assert.Equal("model-b", (string)byAlias[0]["model"]!);
        Assert.Equal("chat.profileUnknown", (string)unknown[1]["code"]!);
        Assert.Equal("El perfil 'nope' no existe en la configuración.", (string)unknown[1]["message"]!);
    }

    private static async Task<JsonObject> UploadAsync(HttpClient client, string session, string fileName, byte[] bytes)
    {
        using MultipartFormDataContent form = new() { { new ByteArrayContent(bytes), "file", fileName } };
        HttpResponseMessage response = await client.PostAsync($"/api/chat/sessions/{session}/attachments", form);
        string text = await response.Content.ReadAsStringAsync();
        JsonObject json = (JsonObject)JsonNode.Parse(text)!;
        json["status"] = (int)response.StatusCode;
        return json;
    }

    [Fact]
    public async Task An_uploaded_image_reaches_the_model_request_as_a_framework_attachment_and_a_text_file_goes_in_the_message()
    {
        HttpClient client = await StartAsync();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
        JsonObject image = await UploadAsync(client, "s1", "chart.png", png);
        JsonObject note = await UploadAsync(client, "s1", "notes.txt", Encoding.UTF8.GetBytes("remember the milk"));
        Assert.Equal(201, (int)image["status"]!);
        Assert.Equal("image", (string)image["kind"]!);

        List<JsonObject> events = await ChatAsync(client, "look at these", "s1", new JsonObject { ["attachments"] = new JsonArray((string)image["id"]!, (string)note["id"]!) });

        Assert.Equal(2, (int)events[0]["attachments"]!);
        Assert.Contains(events, e => (string)e["type"]! == "notice" && ((string)e["message"]!).Contains("chart.png"));
        List<Message> sent = _a.Requests[0];
        MessageAttachment attachment = Assert.Single(sent.SelectMany(m => m.Attachments ?? []));
        Assert.Equal(AttachmentKind.Image, attachment.Kind);
        Assert.Equal("image/png", attachment.MediaType);
        Assert.Equal(png, attachment.Data.ToArray());
        Assert.Contains(sent, m => m.Role == "user" && (m.Content ?? "").Contains("remember the milk") && (m.Content ?? "").Contains("notes.txt"));

        // One turn only: the next turn does not carry them again.
        await ChatAsync(client, "and now?", "s1");
        Assert.Empty(_a.Requests[1].SelectMany(m => m.Attachments ?? []));
    }

    [Fact]
    public async Task Uploads_are_limited_by_type_and_size()
    {
        HttpClient client = await StartAsync();

        JsonObject exe = await UploadAsync(client, "s1", "run.exe", [1, 2, 3]);
        JsonObject big = await UploadAsync(client, "s1", "huge.png", new byte[AttachmentRules.MaxBytes + 1]);

        Assert.Equal(415, (int)exe["status"]!);
        Assert.Equal("attachment.unsupported", (string)exe["code"]!);
        Assert.Equal(413, (int)big["status"]!);
    }

    [Fact]
    public async Task The_demo_command_answers_a_fixed_markdown_without_calling_the_model()
    {
        HttpClient client = await StartAsync();

        List<JsonObject> events = await ChatAsync(client, "/demo");

        string text = string.Concat(events.Where(e => (string)e["type"]! == "text.delta").Select(e => (string)e["text"]!));
        Assert.Equal(DemoReply.Markdown, text);
        Assert.Contains("```mermaid", text);
        Assert.Contains("```csharp", text);
        Assert.Contains("tool.started", Types(events));
        Assert.Empty(_a.Models);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/x")]
    [InlineData("http://10.1.2.3/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://192.168.0.1/")]
    [InlineData("http://172.16.5.5/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://localhost/")]
    [InlineData("file:///c:/windows/win.ini")]
    public async Task web_fetch_refuses_private_loopback_and_link_local_addresses_without_connecting(string url)
    {
        StubHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("secret") });
        WebFetcher fetcher = new(handler);

        WebFetchException e = await Assert.ThrowsAsync<WebFetchException>(() => fetcher.FetchAsync(url, CancellationToken.None));

        Assert.StartsWith("Blocked", e.Message);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task web_fetch_does_not_follow_a_redirect_to_a_private_address()
    {
        StubHandler handler = new(req => req.RequestUri!.Host == "93.184.216.34"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("http://127.0.0.1/admin") } }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("secret") });
        WebFetcher fetcher = new(handler);

        WebFetchException e = await Assert.ThrowsAsync<WebFetchException>(() => fetcher.FetchAsync("http://93.184.216.34/start", CancellationToken.None));

        Assert.StartsWith("Blocked", e.Message);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task web_fetch_returns_the_main_content_as_markdown_without_scripts_or_navigation()
    {
        const string Html = """
            <html><head><title>Hello page</title><script>var secret = 1;</script><style>p{color:red}</style></head>
            <body><nav><a href="/a">Menu</a></nav>
            <article><h1>Big news</h1><p>First paragraph of the article, long enough to be the main content of the page. It talks about things that matter to readers and keeps going for a while.</p>
            <p>Second paragraph with <strong>bold</strong> text and a <a href="https://example.com/x">link</a>, also long enough so the readability heuristics keep it as content.</p></article>
            </body></html>
            """;
        WebFetcher fetcher = new(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Html, Encoding.UTF8, "text/html") }));

        string result = await fetcher.FetchAsync("http://93.184.216.34/news", CancellationToken.None);

        Assert.Contains("Title: Hello page", result);
        Assert.Contains("First paragraph of the article", result);
        Assert.Contains("**bold**", result);
        Assert.DoesNotContain("var secret", result);
        Assert.DoesNotContain("color:red", result);
    }

    [Fact]
    public async Task The_SearXNG_provider_reads_the_json_api()
    {
        StubHandler handler = new(req => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{ "results": [ { "title": "A", "url": "https://a.test", "content": "snippet a" }, { "title": "B", "url": "https://b.test", "content": "snippet b" } ] }""", Encoding.UTF8, "application/json"),
        });
        SearxngSearchProvider provider = new(new HttpClient(handler), new Uri("http://127.0.0.1:8888"));

        IReadOnlyList<SearchHit> hits = await provider.SearchAsync("c# news", 1, CancellationToken.None);

        SearchHit hit = Assert.Single(hits);
        Assert.Equal(("A", "https://a.test", "snippet a"), (hit.Title, hit.Url, hit.Snippet));
        Assert.Equal("http://127.0.0.1:8888/search?format=json&q=c%23%20news", handler.LastUri);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public string? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUri = request.RequestUri?.AbsoluteUri;
            return Task.FromResult(respond(request));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
