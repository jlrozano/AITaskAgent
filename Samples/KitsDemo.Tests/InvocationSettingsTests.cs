using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AITaskAgent.LLM.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace KitsDemo.Tests;

/// <summary>
/// The Skills, Agents and Commands sub-tabs of the Configuration tab (<c>/api/invocation</c>): overrides of the built-in
/// items in a file of their own, the library agents edited in their own file, and the <c>/</c> menu and the next flow
/// that follow them. Everything in a temporary data folder, with the scripted model.
/// </summary>
public sealed class InvocationSettingsTests : IAsyncDisposable
{
    private const string Config = """
        { "AITaskAgent": { "LlmProviders": {
            "Providers": { "pa": { "ServiceType": "fake-a", "BaseUrl": "http://a.test" } },
            "Profiles": { "ra": { "Provider": "pa", "Model": "model-a" }, "rb": { "Provider": "pa", "Model": "model-b" } },
            "DefaultProfile": "ra" } } }
        """;

    private const string LibraryAgent = """
        ---
        name: "relato-critico"
        description: "Compares two drafts."
        mode: subagent
        provider: "simulated"
        model: "script"
        tools: []
        skills: ["redaccion-concisa"]
        created-at: "2026-12-20T11:50:24.2018775+00:00"
        ---

        You compare drafts.
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kitsdemo-invocation-" + Guid.NewGuid().ToString("N")[..8]);
    private WebApplication? _app;

    private string Library => Path.Combine(_dir, "App_Data", "agent-library");

    private string OverridesFile => Path.Combine(_dir, "App_Data", "invocation-overrides.json");

    private async Task<HttpClient> StartAsync()
    {
        Directory.CreateDirectory(Library);
        await File.WriteAllTextAsync(Path.Combine(_dir, "llm.json"), Config);
        await File.WriteAllTextAsync(Path.Combine(Library, "relato-critico.md"), LibraryAgent.ReplaceLineEndings("\n"));
        _app = KitsDemoApp.Build(
            [],
            b =>
            {
                b.WebHost.UseTestServer();
                b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TAVILY_API_KEY"] = "",
                    ["KitsDemo:Search:TavilyApiKey"] = "",
                    ["KitsDemo:Search:SearxngUrl"] = "",
                    ["KitsDemo:Agents:SimulatedDelayMs"] = "0",
                    ["KitsDemo:Agents:Creation:Enabled"] = true.ToString(CultureInfo.InvariantCulture),
                });
            },
            s => s.AddSingleton<ILlmService>(new FakeLlm("fake-a", "no")),
            _dir);
        await _app.StartAsync();
        HttpClient client = _app.GetTestClient();
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        return client;
    }

    private static async Task<JsonObject> GetAsync(HttpClient client, string path) => (JsonObject)JsonNode.Parse(await client.GetStringAsync(path))!;

    private static async Task<(HttpStatusCode Status, JsonObject Body)> SendAsync(HttpClient client, HttpMethod method, string path, JsonObject? body = null)
    {
        using HttpRequestMessage request = new(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response = await client.SendAsync(request);
        return (response.StatusCode, (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    private static JsonObject Item(JsonObject list, string section, string name) =>
        (JsonObject)Assert.Single(list[section]!.AsArray(), i => (string)i!["name"]! == name)!;

    private static async Task<string[]> SlashNamesAsync(HttpClient client) =>
        [.. (await GetAsync(client, "/api/agents/slash")).AsObject()["entries"]!.AsArray().Select(e => (string)e!["name"]!)];

    [Fact]
    public async Task The_list_has_the_built_in_skills_catalog_and_library_agents_commands_and_profiles()
    {
        HttpClient client = await StartAsync();

        JsonObject list = await GetAsync(client, "/api/invocation");

        JsonObject excalidraw = Item(list, "skills", "excalidraw-diagrams");
        Assert.True((bool)excalidraw["userInvocable"]!);
        Assert.True((bool)excalidraw["modelInvocable"]!);
        Assert.False((bool)excalidraw["overridden"]!);
        Assert.StartsWith("Returns a diagram", (string)excalidraw["description"]!);

        JsonObject writer = Item(list, "agents", "writer");
        Assert.Equal(("catalog", false), ((string)writer["origin"]!, (bool)writer["editable"]!));
        Assert.Equal(["system", "system"], list["agents"]!.AsArray().Where(a => (string)a!["name"]! is "principal" or "creator").Select(a => (string)a!["origin"]!));
        JsonObject critic = Item(list, "agents", "relato-critico");
        Assert.Equal(("library", true, "simulated/script"), ((string)critic["origin"]!, (bool)critic["editable"]!, (string)critic["model"]!));
        Assert.Null(critic["defaults"]);

        Assert.Equal(["agents", "cancel", "create-agent", "delete-agent", "help", "save-agent"], list["commands"]!.AsArray().Select(c => (string)c!["name"]!));
        Assert.True((bool)Item(list, "commands", "help")["enabled"]!);
        Assert.Equal(["ra", "rb"], list["profiles"]!.AsArray().Select(p => (string)p!));
    }

    [Fact]
    public async Task A_skill_turned_off_for_the_user_leaves_the_menu_through_an_override_file_and_restoring_brings_it_back()
    {
        HttpClient client = await StartAsync();
        string shipped = Path.Combine(AppContext.BaseDirectory, "skills", "excalidraw-diagrams", "SKILL.md");
        string before = await File.ReadAllTextAsync(shipped);

        (HttpStatusCode status, JsonObject item) = await SendAsync(client, HttpMethod.Put, "/api/invocation/skills/excalidraw-diagrams", new JsonObject { ["userInvocable"] = false, ["modelInvocable"] = false });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((false, false, true), ((bool)item["userInvocable"]!, (bool)item["modelInvocable"]!, (bool)item["overridden"]!));
        Assert.DoesNotContain("excalidraw-diagrams", await SlashNamesAsync(client));
        JsonObject file = (JsonObject)JsonNode.Parse(await File.ReadAllTextAsync(OverridesFile))!;
        Assert.False((bool)file["skills"]!["excalidraw-diagrams"]!["userInvocable"]!);
        Assert.True((bool)file["skills"]!["excalidraw-diagrams"]!["disableModelInvocation"]!);
        Assert.Equal(before, await File.ReadAllTextAsync(shipped));

        (status, item) = await SendAsync(client, HttpMethod.Delete, "/api/invocation/skills/excalidraw-diagrams");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((true, false), ((bool)item["userInvocable"]!, (bool)item["overridden"]!));
        Assert.Contains("excalidraw-diagrams", await SlashNamesAsync(client));
    }

    [Fact]
    public async Task Going_back_to_what_the_file_says_leaves_nothing_overridden()
    {
        HttpClient client = await StartAsync();

        await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/writer", new JsonObject { ["userInvocable"] = false });
        (_, JsonObject item) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/writer", new JsonObject { ["userInvocable"] = true });

        Assert.False((bool)item["overridden"]!);
    }

    [Fact]
    public async Task A_catalog_agent_hidden_from_the_user_leaves_the_menu_and_its_slash_name_is_refused_in_the_next_flow()
    {
        HttpClient client = await StartAsync();
        Assert.Contains("writer", await SlashNamesAsync(client));
        JsonObject slash = await GetAsync(client, "/api/agents/slash");
        Assert.Equal("catalog", (string)Assert.Single(slash["entries"]!.AsArray(), e => (string)e!["name"]! == "writer")!["group"]!);

        (HttpStatusCode status, _) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/writer", new JsonObject { ["userInvocable"] = false });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain("writer", await SlashNamesAsync(client));

        await using SseClient sse = await SseClient.ConnectAsync(client, "inv1");
        (status, JsonObject started) = await SendAsync(client, HttpMethod.Post, "/api/agents/sessions/inv1/messages",
            new JsonObject { ["text"] = "/writer an email", ["options"] = new JsonObject { ["simulated"] = true } });
        Assert.Equal(HttpStatusCode.OK, status);
        string flowId = (string)started["flowId"]!;
        JsonObject completed = await sse.WaitAsync(e => (string)e["type"]! == "command.completed" && (string)e["flowId"]! == flowId);
        Assert.Equal("command.notUserInvocable", (string)completed["code"]!);
        Assert.Equal("agent", (string)completed["args"]!["kind"]!);
    }

    [Fact]
    public async Task A_command_turned_off_leaves_the_menu_and_restoring_brings_it_back()
    {
        HttpClient client = await StartAsync();

        (HttpStatusCode status, JsonObject item) = await SendAsync(client, HttpMethod.Put, "/api/invocation/commands/cancel", new JsonObject { ["enabled"] = false });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((false, true), ((bool)item["enabled"]!, (bool)item["overridden"]!));
        Assert.DoesNotContain("cancel", await SlashNamesAsync(client));
        await SendAsync(client, HttpMethod.Delete, "/api/invocation/commands/cancel");
        Assert.Contains("cancel", await SlashNamesAsync(client));
    }

    [Fact]
    public async Task A_library_agent_is_edited_in_its_own_file_keeping_every_other_field()
    {
        HttpClient client = await StartAsync();
        string path = Path.Combine(Library, "relato-critico.md");

        (HttpStatusCode status, JsonObject body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/relato-critico", new JsonObject { ["profile"] = "nope" });
        Assert.Equal((HttpStatusCode.BadRequest, "invocation.profileUnknown"), (status, (string)body["code"]!));
        (status, body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/relato-critico", new JsonObject { ["description"] = "  " });
        Assert.Equal((HttpStatusCode.BadRequest, "invocation.descriptionInvalid"), (status, (string)body["code"]!));
        Assert.DoesNotContain("profile:", await File.ReadAllTextAsync(path));

        (status, body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/relato-critico",
            new JsonObject { ["description"] = "Picks the better draft.", ["profile"] = "rb", ["userInvocable"] = false });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("Picks the better draft.", "rb", false), ((string)body["description"]!, (string)body["profile"]!, (bool)body["userInvocable"]!));
        string text = await File.ReadAllTextAsync(path);
        Assert.Contains("description: \"Picks the better draft.\"", text);
        Assert.Contains("profile: \"rb\"", text);
        Assert.Contains("user-invocable: false", text);
        Assert.Contains("skills: [\"redaccion-concisa\"]", text);
        Assert.Contains("created-at: \"2026-12-20T11:50:24.2018775+00:00\"", text);
        Assert.Contains("You compare drafts.", text);
        Assert.DoesNotContain("provider:", text);
        Assert.False(File.Exists(OverridesFile));
        Assert.Empty(Directory.GetFiles(Library, "*.bak"));
    }

    [Fact]
    public async Task Refusals_name_the_reason()
    {
        HttpClient client = await StartAsync();

        (HttpStatusCode status, JsonObject body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/skills/excalidraw-diagrams", new JsonObject { ["description"] = "x" });
        Assert.Equal((HttpStatusCode.BadRequest, "invocation.notEditable"), (status, (string)body["code"]!));
        (status, body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/skills/nope", new JsonObject { ["userInvocable"] = false });
        Assert.Equal((HttpStatusCode.NotFound, "invocation.notFound"), (status, (string)body["code"]!));
        (status, body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/skills/excalidraw-diagrams", new JsonObject { ["userInvocable"] = "no" });
        Assert.Equal((HttpStatusCode.BadRequest, "request.invalid"), (status, (string)body["code"]!));
        (status, body) = await SendAsync(client, HttpMethod.Delete, "/api/invocation/agents/relato-critico");
        Assert.Equal((HttpStatusCode.BadRequest, "invocation.notRestorable"), (status, (string)body["code"]!));
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A file still held by the host: the temp folder is cleaned later.
        }
    }
}
