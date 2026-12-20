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
/// The commands, skills and agent creation of the Agents tab, driven by the scripted model (creator and created agents
/// included): nothing here calls a real one.
/// </summary>
public sealed class AgentCreationTests : IAsyncDisposable
{
    private const string Excalidraw = "/create-agent crea un agente para hacer gráficos excalidraw";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kitsdemo-creation-" + Guid.NewGuid().ToString("N")[..8]);
    private WebApplication? _app;

    private string Library => Path.Combine(_dir, "App_Data", "agent-library");

    private async Task<HttpClient> StartAsync(bool creationEnabled = true)
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(Path.Combine(_dir, "llm.json"), "{}");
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
                    ["KitsDemo:Agents:Creation:Enabled"] = creationEnabled.ToString(CultureInfo.InvariantCulture),
                });
            },
            s => s.AddSingleton<ILlmService>(new FakeLlm("fake-a", "no")),
            _dir);
        await _app.StartAsync();
        HttpClient client = _app.GetTestClient();

        // The demo's own texts follow the client's language: these tests pin the Spanish ones.
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("es");
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> SendAsync(HttpClient client, string session, string text, bool creation = true)
    {
        JsonObject body = new() { ["text"] = text, ["options"] = new JsonObject { ["simulated"] = true, ["creation"] = creation } };
        using StringContent content = new(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response = await client.PostAsync($"/api/agents/sessions/{session}/messages", content);
        return (response.StatusCode, (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    /// <summary>Sends a message that starts a flow and reads its events up to its <c>flow.completed</c>.</summary>
    private static async Task<List<JsonObject>> RunAsync(HttpClient client, SseClient sse, string session, string text, bool creation = true)
    {
        int from = sse.Seen.Count;
        (HttpStatusCode status, JsonObject started) = await SendAsync(client, session, text, creation);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("started", (string)started["delivery"]!);
        string flowId = (string)started["flowId"]!;
        await sse.WaitAsync(e => (string)e["type"]! == "flow.completed" && (string)e["flowId"]! == flowId);
        return [.. sse.Seen.Skip(from).Where(e => (string)e["flowId"]! == flowId)];
    }

    private static async Task<JsonObject> GetAsync(HttpClient client, string path) =>
        (JsonObject)JsonNode.Parse(await client.GetStringAsync(path))!;

    private static JsonObject Single(List<JsonObject> events, string type) => Assert.Single(events, e => (string)e["type"]! == type);

    private static string[] Names(JsonNode? array) => [.. array!.AsArray().Select(n => (string)n!)];

    private static string Text(IEnumerable<JsonObject> events, string type, string? agent = null) => string.Concat(events
        .Where(e => (string)e["type"]! == type && (agent is null || (string?)e["agent"] == agent) && (string)e["event"]!["type"]! == "text.delta")
        .Select(e => (string)e["event"]!["text"]!));

    private static string[] Tools(IEnumerable<JsonObject> events, string type, string? agent = null) => [.. events
        .Where(e => (string)e["type"]! == type && (agent is null || (string?)e["agent"] == agent) && (string)e["event"]!["type"]! == "tool.started")
        .Select(e => (string)e["event"]!["name"]!)];

    [Fact]
    public async Task The_slash_endpoint_lists_the_commands_in_spanish_and_the_example_skills_and_follows_the_creation_option()
    {
        HttpClient client = await StartAsync();

        JsonObject on = await GetAsync(client, "/api/agents/slash");
        Assert.True((bool)on["creation"]!);
        JsonArray entries = on["entries"]!.AsArray();
        JsonNode create = Assert.Single(entries, e => (string)e!["name"]! == "create-agent")!;
        Assert.Equal("command", (string)create["kind"]!);
        Assert.Equal("/create-agent <qué debe hacer el agente>", (string)create["usage"]!);
        Assert.StartsWith("Crea un agente", (string)create["description"]!);
        foreach (string command in new[] { "help", "agents", "delete-agent", "save-agent" })
        {
            Assert.Contains(entries, e => (string)e!["name"]! == command && (string)e["kind"]! == "command");
        }

        JsonNode skill = Assert.Single(entries, e => (string)e!["name"]! == "excalidraw-diagrams")!;
        Assert.Equal("skill", (string)skill["kind"]!);
        Assert.Equal("/excalidraw-diagrams <qué quieres dibujar>", (string)skill["usage"]!);
        Assert.Contains(entries, e => (string)e!["name"]! == "redaccion-concisa" && (string)e["kind"]! == "skill");

        JsonObject off = await GetAsync(client, "/api/agents/slash?creation=false");
        Assert.False((bool)off["creation"]!);
        Assert.Equal(["cancel", "help"], off["entries"]!.AsArray().Where(e => (string)e!["kind"]! == "command").Select(e => (string)e!["name"]!));

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/agents/slash?creation=quizá")).StatusCode);
        Assert.True((bool)(await GetAsync(client, "/api/agents/catalog"))["creationAvailable"]!);
    }

    [Fact]
    public async Task Create_agent_runs_the_creator_as_a_command_that_keeps_the_agent_in_the_library_and_the_events_carry_its_card()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "c1");

        List<JsonObject> events = await RunAsync(client, sse, "c1", Excalidraw);

        // The catalog of flow.started does not list the creator; it says the flow has one.
        JsonObject flow = Single(events, "flow.started");
        Assert.True((bool)flow["creation"]!);
        Assert.Equal("creator", (string)flow["creator"]!);
        Assert.DoesNotContain(flow["agents"]!.AsArray(), a => (string)a!["name"]! == "creator");

        JsonObject started = Single(events, "command.started");
        Assert.Equal("create-agent", (string)started["command"]!);
        Assert.Equal("crea un agente para hacer gráficos excalidraw", (string)started["arguments"]!);
        string commandId = (string)started["commandId"]!;

        // The creator is a process of the user's command, and its tools are attributed to it.
        JsonObject creator = Single(events, "agent.started");
        Assert.Equal("creator", (string)creator["agent"]!);
        Assert.Equal("catalog", (string)creator["origin"]!);
        Assert.Equal(commandId, (string)creator["commandId"]!);
        Assert.Equal(["list_models", "define_agent"], Tools(events, "agent.event", "creator"));

        JsonObject created = Single(events, "agent.created");
        Assert.Equal("dibujante-excalidraw", (string)created["agent"]!);
        Assert.Equal("library", (string)created["origin"]!);
        Assert.Equal(["simulated", "script"], new[] { (string)created["provider"]!, (string)created["model"]! });
        Assert.Equal(["excalidraw-diagrams"], Names(created["skills"]));
        Assert.Empty(Names(created["tools"]));
        Assert.Equal(commandId, (string)created["commandId"]!);
        Assert.Contains("excalidraw-diagrams", (string)created["systemPrompt"]!);

        JsonObject completed = Single(events, "command.completed");
        Assert.Equal(commandId, (string)completed["commandId"]!);
        Assert.Equal("succeeded", (string)completed["status"]!);
        Assert.Contains("**dibujante-excalidraw**", (string)completed["message"]!);
        Assert.Equal((string)creator["processId"]!, (string)completed["processId"]!);

        // The principal never ran: a command is not a request for it.
        Assert.DoesNotContain(events, e => (string)e["type"]! == "principal.started");

        Assert.True(File.Exists(Path.Combine(Library, "dibujante-excalidraw.json")) || Directory.EnumerateFiles(Library).Any());
        JsonObject state = await GetAsync(client, "/api/agents/sessions/c1/state");
        JsonNode card = Assert.Single(state["createdAgents"]!.AsArray())!;
        Assert.Equal("dibujante-excalidraw", (string)card["name"]!);
        Assert.Equal("library", (string)card["origin"]!);
        Assert.Null(card["unavailable"]);
    }

    [Fact]
    public async Task The_principal_launches_a_library_agent_by_name_and_that_agent_loads_its_granted_skill_and_draws()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "c2");
        await RunAsync(client, sse, "c2", Excalidraw);

        List<JsonObject> events = await RunAsync(client, sse, "c2", "usa el agente dibujante-excalidraw para dibujar el alta de un cliente: solicitud, validación y alta");

        Assert.Contains("launch_agent", Tools(events, "principal.event"));
        JsonObject started = Single(events, "agent.started");
        Assert.Equal("dibujante-excalidraw", (string)started["agent"]!);
        Assert.Equal("library", (string)started["origin"]!);
        Assert.Null(started["commandId"]);

        // A created agent's traffic is attributed to it: the skill it was granted reaches it as one it can load.
        Assert.Equal(["load_skill"], Tools(events, "agent.event", "dibujante-excalidraw"));
        string drawing = Text(events, "agent.event", "dibujante-excalidraw");
        Assert.Contains("```excalidraw title=el-alta-de-un-cliente.excalidraw\n{", drawing, StringComparison.Ordinal);
        Assert.Contains("\"type\": \"excalidraw\"", drawing);
        Assert.Contains("Solicitud", drawing, StringComparison.OrdinalIgnoreCase);

        string principal = Text(events, "principal.event");
        Assert.Contains("He lanzado 1 agente", principal);
        Assert.Contains("## Resultado final", principal);
    }

    [Fact]
    public async Task A_skill_called_with_slash_is_activated_for_the_principal_which_answers_as_the_skill_says()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "c3");

        List<JsonObject> events = await RunAsync(client, sse, "c3", "/excalidraw-diagrams el ciclo de un pedido: alta, pago y envío");

        JsonObject activated = Single(events, "skill.activated");
        Assert.Equal(["excalidraw-diagrams"], Names(activated["skills"]));
        Assert.Equal(1, (int)activated["activation"]!);
        string text = Text(events, "principal.event");
        Assert.Contains("skill excalidraw-diagrams", text);
        Assert.Contains("```excalidraw title=el-ciclo-de-un-pedido.excalidraw\n{", text, StringComparison.Ordinal);
        Assert.Contains("\"type\": \"excalidraw\"", text);
        Assert.DoesNotContain(events, e => (string)e["type"]! == "agent.started");
    }

    [Fact]
    public async Task An_unknown_slash_name_is_reported_with_what_can_be_called_and_reaches_no_model()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "c4");

        List<JsonObject> events = await RunAsync(client, sse, "c4", "/foo algo");

        JsonObject unknown = Single(events, "command.unknown");
        Assert.Equal("foo", (string)unknown["name"]!);
        Assert.Contains(unknown["entries"]!.AsArray(), e => (string)e!["name"]! == "help" && (string)e["kind"]! == "command");
        Assert.Contains(unknown["entries"]!.AsArray(), e => (string)e!["name"]! == "excalidraw-diagrams" && (string)e["kind"]! == "skill");
        Assert.DoesNotContain(events, e => (string)e["type"]! is "principal.started" or "agent.started");
    }

    [Fact]
    public async Task Help_agents_and_delete_agent_answer_as_commands_and_the_state_follows_the_library()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "c5");
        await RunAsync(client, sse, "c5", Excalidraw);

        JsonObject help = Single(await RunAsync(client, sse, "c5", "/help"), "command.completed");
        Assert.Equal("succeeded", (string)help["status"]!);
        Assert.Contains("/create-agent", (string)help["message"]!);

        string agents = (string)Single(await RunAsync(client, sse, "c5", "/agents"), "command.completed")["message"]!;
        Assert.Contains("researcher", agents);
        Assert.True(agents.Contains("dibujante-excalidraw", StringComparison.Ordinal), agents);

        JsonObject deleted = Single(await RunAsync(client, sse, "c5", "/delete-agent dibujante-excalidraw"), "command.completed");
        Assert.Equal("succeeded", (string)deleted["status"]!);
        Assert.Empty((await GetAsync(client, "/api/agents/sessions/c5/state"))["createdAgents"]!.AsArray());

        JsonObject again = Single(await RunAsync(client, sse, "c5", "/delete-agent dibujante-excalidraw"), "command.completed");
        Assert.Equal("failed", (string)again["status"]!);
    }

    [Fact]
    public async Task Each_command_says_its_outcome_by_code_args_and_data_and_its_english_message_is_only_a_fallback()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "c9");
        await RunAsync(client, sse, "c9", Excalidraw);

        // /help: the entries of the flow, described in Spanish as GET /slash describes them.
        JsonObject help = Single(await RunAsync(client, sse, "c9", "/help"), "command.completed");
        Assert.Equal(("help", "succeeded"), ((string)help["code"]!, (string)help["status"]!));
        JsonNode create = Assert.Single(help["data"]!.AsArray(), e => (string)e!["name"]! == "create-agent")!;
        Assert.Equal("command", (string)create["kind"]!);
        Assert.StartsWith("Crea un agente", (string)create["description"]!);
        Assert.Contains(help["data"]!.AsArray(), e => (string)e!["name"]! == "excalidraw-diagrams" && (string)e["kind"]! == "skill");

        // /agents: the catalog with its launch tools, the conversation and the library, as data.
        JsonObject agents = Single(await RunAsync(client, sse, "c9", "/agents"), "command.completed");
        Assert.Equal("agents.list", (string)agents["code"]!);
        JsonObject listing = agents["data"]!.AsObject();
        Assert.Contains(listing["catalog"]!.AsArray(), a => (string)a!["name"]! == "researcher" && (string)a["tool"]! == "agent_researcher");
        Assert.Empty(listing["conversation"]!.AsArray());
        JsonNode kept = Assert.Single(listing["library"]!.AsArray())!;
        Assert.Equal(("dibujante-excalidraw", "library"), ((string)kept["name"]!, (string)kept["origin"]!));

        JsonObject notFound = Single(await RunAsync(client, sse, "c9", "/delete-agent nadie"), "command.completed");
        Assert.Equal(("library.notFound", "nadie", "failed"), ((string)notFound["code"]!, (string)notFound["args"]!["name"]!, (string)notFound["status"]!));
        Assert.NotNull(notFound["message"]);

        JsonObject cancel = Single(await RunAsync(client, sse, "c9", "/cancel p-99"), "command.completed");
        Assert.Equal(("process.notFound", "p-99"), ((string)cancel["code"]!, (string)cancel["args"]!["processId"]!));

        JsonObject usage = Single(await RunAsync(client, sse, "c9", "/delete-agent"), "command.completed");
        Assert.Equal("command.usage", (string)usage["code"]!);
        Assert.False(string.IsNullOrEmpty((string?)usage["args"]!["usage"]));

        JsonObject unknown = Single(await RunAsync(client, sse, "c9", "/foo algo"), "command.unknown");
        Assert.Equal(("command.unknown", "foo"), ((string)unknown["code"]!, (string)unknown["args"]!["name"]!));
    }

    [Fact]
    public async Task An_agent_the_principal_creates_lasts_the_conversation_and_save_agent_keeps_it_in_the_library()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "c6");

        List<JsonObject> events = await RunAsync(client, sse, "c6", "crea un agente que redacte avisos para los clientes");

        Assert.Contains("agent_creator", Tools(events, "principal.event"));
        JsonObject created = Single(events, "agent.created");
        Assert.Equal("redactor", (string)created["agent"]!);
        Assert.Equal("conversation", (string)created["origin"]!);
        Assert.Null(created["commandId"]);
        Assert.Equal(["redaccion-concisa"], Names(created["skills"]));
        Assert.Contains("redactor", Text(events, "principal.event"));
        JsonNode card = Assert.Single((await GetAsync(client, "/api/agents/sessions/c6/state"))["createdAgents"]!.AsArray())!;
        Assert.Equal("conversation", (string)card["origin"]!);

        List<JsonObject> saved = await RunAsync(client, sse, "c6", "/save-agent redactor");
        Assert.Equal("succeeded", (string)Single(saved, "command.completed")["status"]!);
        JsonObject kept = Single(saved, "agent.created");
        Assert.Equal("library", (string)kept["origin"]!);
        Assert.Equal((string)Single(saved, "command.started")["commandId"]!, (string)kept["commandId"]!);
        card = Assert.Single((await GetAsync(client, "/api/agents/sessions/c6/state"))["createdAgents"]!.AsArray())!;
        Assert.Equal("library", (string)card["origin"]!);
    }

    [Fact]
    public async Task With_creation_off_the_flow_has_no_creator_and_create_agent_is_unknown()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "c7");

        List<JsonObject> events = await RunAsync(client, sse, "c7", Excalidraw, creation: false);

        JsonObject flow = Single(events, "flow.started");
        Assert.False((bool)flow["creation"]!);
        Assert.Null(flow["creator"]);
        Assert.Equal("create-agent", (string)Single(events, "command.unknown")["name"]!);
        Assert.False(Directory.Exists(Library) && Directory.EnumerateFiles(Library).Any());
    }

    [Fact]
    public async Task Creation_disabled_in_the_configuration_cannot_be_turned_on_by_a_flow()
    {
        HttpClient client = await StartAsync(creationEnabled: false);
        await using SseClient sse = await SseClient.ConnectAsync(client, "c8");

        Assert.False((bool)(await GetAsync(client, "/api/agents/slash"))["creation"]!);
        Assert.False((bool)(await GetAsync(client, "/api/agents/catalog"))["creationAvailable"]!);
        List<JsonObject> events = await RunAsync(client, sse, "c8", Excalidraw);
        Assert.False((bool)Single(events, "flow.started")["creation"]!);
        Assert.Equal("create-agent", (string)Single(events, "command.unknown")["name"]!);
    }

    [Fact]
    public async Task A_creation_of_several_agents_answers_with_all_of_them_and_slash_name_launches_one_with_its_task()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "c10");

        List<JsonObject> creation = await RunAsync(client, sse, "c10", "/create-agent crea dos agentes: un redactor de avisos y un investigador web");

        Assert.Equal(["redactor", "investigador-web"], creation.Where(e => (string)e["type"]! == "agent.created").Select(e => (string)e["agent"]!));
        JsonObject completed = Single(creation, "command.completed");
        Assert.Equal("creator.created", (string)completed["code"]!);
        Assert.Equal(("redactor", "redactor, investigador-web", "2"),
            ((string)completed["args"]!["name"]!, (string)completed["args"]!["names"]!, (string)completed["args"]!["count"]!));
        Assert.Equal(["redactor", "investigador-web"], completed["data"]!.AsArray().Select(a => (string)a!["name"]!));
        Assert.Contains("He creado 2 agentes", (string)completed["message"]!);

        // The menu of the session lists both, as agents, with the usage in Spanish.
        JsonArray menu = (await GetAsync(client, "/api/agents/slash?sid=c10"))["entries"]!.AsArray();
        JsonNode redactor = Assert.Single(menu, e => (string)e!["name"]! == "redactor")!;
        Assert.Equal(("agent", "/redactor <encargo>"), ((string)redactor["kind"]!, (string)redactor["usage"]!));
        Assert.Contains(menu, e => (string)e!["name"]! == "investigador-web" && (string)e["kind"]! == "agent");

        List<JsonObject> launch = await RunAsync(client, sse, "c10", "/redactor escribe un aviso de corte de agua");

        Assert.DoesNotContain(launch, e => (string)e["type"]! == "command.unknown");
        JsonObject launched = Single(launch, "command.completed");
        Assert.Equal(("agent.launched", "redactor", "succeeded"), ((string)launched["code"]!, (string)launched["args"]!["name"]!, (string)launched["status"]!));
        JsonObject started = Single(launch, "agent.started");
        Assert.Equal(("redactor", "escribe un aviso de corte de agua", "library"), ((string)started["agent"]!, (string)started["task"]!, (string)started["origin"]!));
        Assert.Equal((string)launched["commandId"]!, (string)started["launchCommandId"]!);
        Assert.Null(started["commandId"]);
        Assert.Equal((string)launched["processId"]!, (string)started["processId"]!);

        // The principal did not launch it: it is woken by its end and answers with its result.
        Assert.DoesNotContain("launch_agent", Tools(launch, "principal.event"));
        Assert.Contains(launch, e => (string)e["type"]! == "principal.started");
        string answer = Text(launch, "principal.event");
        Assert.Contains("redactor", answer);
        Assert.DoesNotContain("no hay resultados que resumir", answer);
    }

    [Fact]
    public async Task The_menu_lists_the_agents_of_the_catalog_and_an_unknown_name_close_to_one_suggests_it()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "c11");

        JsonArray menu = (await GetAsync(client, "/api/agents/slash"))["entries"]!.AsArray();
        JsonNode researcher = Assert.Single(menu, e => (string)e!["name"]! == "researcher")!;
        Assert.Equal(("agent", "/researcher <encargo>"), ((string)researcher["kind"]!, (string)researcher["usage"]!));
        Assert.DoesNotContain(menu, e => (string)e!["name"]! is "creator" or "principal");

        JsonObject unknown = Single(await RunAsync(client, sse, "c11", "/reseacher busca algo"), "command.unknown");
        Assert.Equal(("reseacher", "researcher"), ((string)unknown["args"]!["name"]!, (string)unknown["args"]!["suggestion"]!));
        Assert.Contains(unknown["entries"]!.AsArray(), e => (string)e!["name"]! == "researcher" && (string)e["kind"]! == "agent");

        JsonObject usage = Single(await RunAsync(client, sse, "c11", "/researcher"), "command.completed");
        Assert.Equal(("command.usage", "/researcher <task>"), ((string)usage["code"]!, (string)usage["args"]!["usage"]!));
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
