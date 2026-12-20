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
/// The editors of the Configuration tab: the user skills (<c>App_Data/skills</c>, over the shipped ones), the instructions
/// override of the shipped agents (<c>App_Data/agent-overrides</c>), the full edit of a library agent, what each command
/// runs and the coordinator's prompts. Everything in a temporary data folder, with the scripted model; the shipped files
/// of the output folder are checked to stay as they were.
/// </summary>
public sealed class ConfigEditorTests : IAsyncDisposable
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
        profile: "ra"
        tools: []
        skills: []
        created-at: "2026-12-20T11:50:24.2018775+00:00"
        ---

        You compare drafts.
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kitsdemo-editor-" + Guid.NewGuid().ToString("N")[..8]);
    private WebApplication? _app;

    private string Library => Path.Combine(_dir, "App_Data", "agent-library");

    private string UserSkills => Path.Combine(_dir, "App_Data", "skills");

    private string AgentOverrides => Path.Combine(_dir, "App_Data", "agent-overrides");

    private static string Shipped(params string[] parts) => Path.Combine([AppContext.BaseDirectory, .. parts]);

    private string ShippedCopy => Path.Combine(_dir, "shipped-skills");

    private async Task<HttpClient> StartAsync(string language = "en", bool shippedCopy = false)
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
                    // An absolute path replaces the output folder's "skills" (a copy the test may add files to).
                    ["KitsDemo:Agents:SkillsDirectory"] = shippedCopy ? ShippedCopy : null,
                });
            },
            s => s.AddSingleton<ILlmService>(new FakeLlm("fake-a", "no")),
            _dir);
        await _app.StartAsync();
        HttpClient client = _app.GetTestClient();
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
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

    private static async Task<JsonObject> SlashEntryAsync(HttpClient client, string name) =>
        (JsonObject)Assert.Single((await GetAsync(client, "/api/agents/slash"))["entries"]!.AsArray(), e => (string)e!["name"]! == name)!;

    private static async Task<string[]> SlashNamesAsync(HttpClient client) =>
        [.. (await GetAsync(client, "/api/agents/slash"))["entries"]!.AsArray().Select(e => (string)e!["name"]!)];

    private static JsonObject Draft(string name, string description = "Writes a short story.", string body = "# Story\n\nWrite it.", bool userInvocable = true, bool? disable = true, string? hint = "<idea>") => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["argumentHint"] = hint,
        ["userInvocable"] = userInvocable,
        ["disableModelInvocation"] = disable,
        ["body"] = body,
    };

    // ------------------------------------------------------------------ skills

    [Fact]
    public async Task A_user_skill_is_created_reaches_the_menu_is_edited_renamed_and_deleted()
    {
        HttpClient client = await StartAsync();

        (HttpStatusCode status, JsonObject created) = await SendAsync(client, HttpMethod.Post, "/api/invocation/skills", Draft("relato"));
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(("user", true, false), ((string)created["origin"]!, (bool)created["editable"]!, (bool)created["customized"]!));
        Assert.Equal((true, false), ((bool)created["userInvocable"]!, (bool)created["modelInvocable"]!));
        string file = Path.Combine(UserSkills, "relato", "SKILL.md");
        string text = await File.ReadAllTextAsync(file);
        Assert.Contains("user-invocable: true", text);
        Assert.Contains("disable-model-invocation: true", text);
        Assert.Contains("argument-hint: \"<idea>\"", text);
        Assert.EndsWith("# Story\n\nWrite it.\n", text);
        JsonObject slash = await SlashEntryAsync(client, "relato");
        Assert.Equal("/relato <idea>", (string)slash["usage"]!);

        (status, JsonObject edited) = await SendAsync(client, HttpMethod.Put, "/api/invocation/skills/relato/content",
            Draft("relato", "A new description.", "Other body.", disable: null, hint: null));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("A new description.", (string)edited["file"]!["description"]!);
        Assert.Null(edited["file"]!["disableModelInvocation"]);
        Assert.Equal("Other body.", (string)edited["file"]!["body"]!);
        // Null is "not listed, but grantable": only the first format's field says it (without any field the skill is listed).
        string explicitText = await File.ReadAllTextAsync(file);
        Assert.DoesNotContain("disable-model-invocation", explicitText);
        Assert.Contains("invocation: explicit", explicitText);

        (status, JsonObject renamed) = await SendAsync(client, HttpMethod.Put, "/api/invocation/skills/relato/content", Draft("relato-corto"));
        Assert.Equal((HttpStatusCode.OK, "relato-corto"), (status, (string)renamed["name"]!));
        Assert.False(Directory.Exists(Path.Combine(UserSkills, "relato")));
        Assert.True(File.Exists(Path.Combine(UserSkills, "relato-corto", "SKILL.md")));
        string[] names = await SlashNamesAsync(client);
        Assert.Contains("relato-corto", names);
        Assert.DoesNotContain("relato", names);

        (status, JsonObject deleted) = await SendAsync(client, HttpMethod.Delete, "/api/invocation/skills/relato-corto/content");
        Assert.Equal((HttpStatusCode.OK, "relato-corto"), (status, (string)deleted["deleted"]!));
        Assert.Null(deleted["item"]);
        Assert.False(Directory.Exists(Path.Combine(UserSkills, "relato-corto")));
        Assert.DoesNotContain("relato-corto", await SlashNamesAsync(client));
    }

    [Fact]
    public async Task A_shipped_skill_is_read_only_and_its_duplicate_wins_until_it_is_restored()
    {
        // The shipped skill, copied with a file of its own so that the duplicate has a resource to copy.
        string shippedFolder = Path.Combine(ShippedCopy, "redaccion-concisa");
        Directory.CreateDirectory(Path.Combine(shippedFolder, "ref"));
        File.Copy(Shipped("skills", "redaccion-concisa", "SKILL.md"), Path.Combine(shippedFolder, "SKILL.md"));
        await File.WriteAllTextAsync(Path.Combine(shippedFolder, "ref", "guide.md"), "A guide.");
        HttpClient client = await StartAsync(shippedCopy: true);
        string shippedFile = Path.Combine(shippedFolder, "SKILL.md");
        string before = await File.ReadAllTextAsync(shippedFile);

        JsonObject detail = await GetAsync(client, "/api/invocation/skills/redaccion-concisa");
        Assert.Equal(("builtin", false), ((string)detail["origin"]!, (bool)detail["editable"]!));
        Assert.Equal(["ref/guide.md"], detail["resources"]!.AsArray().Select(r => (string)r!));
        (HttpStatusCode status, JsonObject refused) = await SendAsync(client, HttpMethod.Put, "/api/invocation/skills/redaccion-concisa/content", Draft("redaccion-concisa"));
        Assert.Equal((HttpStatusCode.BadRequest, "skills.notEditable"), (status, (string)refused["code"]!));

        (status, JsonObject copy) = await SendAsync(client, HttpMethod.Post, "/api/invocation/skills/redaccion-concisa/duplicate");
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(("user", true), ((string)copy["origin"]!, (bool)copy["customized"]!));
        Assert.NotNull(copy["original"]);
        Assert.True(File.Exists(Path.Combine(UserSkills, "redaccion-concisa", "ref", "guide.md")));

        // The user's copy wins over the shipped skill of the same name: in the list, in the menu and in what the flows read.
        (status, _) = await SendAsync(client, HttpMethod.Put, "/api/invocation/skills/redaccion-concisa/content",
            Draft("redaccion-concisa", "My own style.", "Be brief.", disable: false, hint: null));
        Assert.Equal(HttpStatusCode.OK, status);
        JsonObject listed = Item(await GetAsync(client, "/api/invocation"), "skills", "redaccion-concisa");
        Assert.Equal(("My own style.", "user", true), ((string)listed["description"]!, (string)listed["origin"]!, (bool)listed["customized"]!));
        Assert.Equal("My own style.", (string)(await SlashEntryAsync(client, "redaccion-concisa"))["description"]!);
        Assert.Equal(before, await File.ReadAllTextAsync(shippedFile));

        (status, JsonObject restored) = await SendAsync(client, HttpMethod.Delete, "/api/invocation/skills/redaccion-concisa/content");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("builtin", (string)restored["item"]!["origin"]!);
        Assert.Equal("builtin", (string)Item(await GetAsync(client, "/api/invocation"), "skills", "redaccion-concisa")["origin"]!);
        Assert.Equal(before, await File.ReadAllTextAsync(shippedFile));
    }

    [Fact]
    public async Task The_framework_parser_and_the_limits_refuse_a_skill_and_nothing_is_written()
    {
        HttpClient client = await StartAsync();

        (HttpStatusCode status, JsonObject body) = await SendAsync(client, HttpMethod.Post, "/api/invocation/skills", Draft("relato", description: "  "));
        Assert.Equal((HttpStatusCode.BadRequest, "skills.invalid"), (status, (string)body["code"]!));
        Assert.Contains("description", (string)body["message"]!);

        foreach (string bad in new[] { "../evil", "a/b", "Bad Name", "..", "con-" })
        {
            (status, body) = await SendAsync(client, HttpMethod.Post, "/api/invocation/skills", Draft(bad));
            Assert.Equal((HttpStatusCode.BadRequest, "skills.invalid"), (status, (string)body["code"]!));
        }

        (status, body) = await SendAsync(client, HttpMethod.Post, "/api/invocation/skills", Draft("excalidraw-diagrams"));
        Assert.Equal((HttpStatusCode.Conflict, "skills.exists"), (status, (string)body["code"]!));

        (status, body) = await SendAsync(client, HttpMethod.Post, "/api/invocation/skills", Draft("grande", body: new string('x', 300 * 1024)));
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "skills.tooLarge"), (status, (string)body["code"]!));
        (status, body) = await SendAsync(client, HttpMethod.Post, "/api/invocation/skills", Draft("enorme", body: new string('x', 600 * 1024)));
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "request.tooLarge"), (status, (string)body["code"]!));

        Assert.False(Directory.Exists(UserSkills) && Directory.EnumerateFileSystemEntries(UserSkills).Any());
        Assert.False(Directory.Exists(Path.Combine(_dir, "evil")));
    }

    [Fact]
    public async Task The_switches_of_a_user_skill_write_its_file_and_a_hand_edit_is_seen_without_a_restart()
    {
        HttpClient client = await StartAsync();
        string folder = Path.Combine(UserSkills, "notas");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "SKILL.md"), "---\nname: notas\ndescription: Takes notes.\ncustom: kept\n---\n\nTake notes.\n");

        JsonObject listed = Item(await GetAsync(client, "/api/invocation"), "skills", "notas");
        Assert.Equal(("user", true), ((string)listed["origin"]!, (bool)listed["modelInvocable"]!));

        (HttpStatusCode status, JsonObject item) = await SendAsync(client, HttpMethod.Put, "/api/invocation/skills/notas", new JsonObject { ["modelInvocable"] = false, ["userInvocable"] = false });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((false, false, false), ((bool)item["userInvocable"]!, (bool)item["modelInvocable"]!, (bool)item["overridden"]!));
        string text = await File.ReadAllTextAsync(Path.Combine(folder, "SKILL.md"));
        Assert.Contains("user-invocable: false", text);
        Assert.Contains("disable-model-invocation: true", text);
        Assert.Contains("custom: \"kept\"", text);
        Assert.False(File.Exists(Path.Combine(_dir, "App_Data", "invocation-overrides.json")));
        Assert.DoesNotContain("notas", await SlashNamesAsync(client));
    }

    // ------------------------------------------------------------------ agents

    [Fact]
    public async Task The_system_agents_are_listed_with_their_prompts_and_without_flags()
    {
        HttpClient client = await StartAsync();

        JsonObject list = await GetAsync(client, "/api/invocation");
        JsonObject principal = Item(list, "agents", "principal");
        Assert.Equal(("system", "principal", false, false), ((string)principal["origin"]!, (string)principal["role"]!, (bool)principal["flagsApplicable"]!, (bool)principal["profileEditable"]!));
        JsonObject creator = Item(list, "agents", "creator");
        Assert.Equal(("system", "creator", false, true), ((string)creator["origin"]!, (string)creator["role"]!, (bool)creator["flagsApplicable"]!, (bool)creator["profileEditable"]!));
        Assert.Contains("ra", list["profiles"]!.AsArray().Select(p => (string)p!));
        Assert.Contains("web_fetch", list["tools"]!.AsArray().Select(t => (string)t!));

        JsonObject detail = await GetAsync(client, "/api/invocation/agents/principal");
        Assert.StartsWith("You coordinate", (string)detail["systemPrompt"]!);
        Assert.Equal("primary", (string)detail["mode"]!);
        Assert.Equal("principal-creation", (string)Assert.Single(detail["addedPrompts"]!.AsArray())!["name"]!);
        detail = await GetAsync(client, "/api/invocation/agents/creator");
        Assert.StartsWith("You create agents", (string)detail["systemPrompt"]!);
        Assert.StartsWith("You design new agents", (string)Assert.Single(detail["addedPrompts"]!.AsArray())!["text"]!);

        (HttpStatusCode status, JsonObject body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/principal", new JsonObject { ["userInvocable"] = false });
        Assert.Equal((HttpStatusCode.BadRequest, "invocation.flagsNotApplicable"), (status, (string)body["code"]!));
        (status, body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/principal", new JsonObject { ["profile"] = "rb" });
        Assert.Equal((HttpStatusCode.BadRequest, "invocation.profileNotEditable"), (status, (string)body["code"]!));
    }

    [Fact]
    public async Task A_catalog_agent_override_is_kept_aside_reaches_the_menu_and_is_restored()
    {
        HttpClient client = await StartAsync();
        string shippedFile = Shipped("agents", "catalog", "writer.md");
        string before = await File.ReadAllTextAsync(shippedFile);

        (HttpStatusCode status, JsonObject item) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/writer",
            new JsonObject { ["description"] = "Writes in verse.", ["systemPrompt"] = "You write poems.", ["profile"] = "rb" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("Writes in verse.", "rb", true), ((string)item["description"]!, (string)item["profile"]!, (bool)item["contentOverridden"]!));
        string overrideText = await File.ReadAllTextAsync(Path.Combine(AgentOverrides, "writer.md"));
        Assert.Contains("profile: \"rb\"", overrideText);
        Assert.Contains("You write poems.", overrideText);
        Assert.Equal(before, await File.ReadAllTextAsync(shippedFile));
        Assert.Equal("Writes in verse.", (string)(await SlashEntryAsync(client, "writer"))["description"]!);

        JsonObject detail = await GetAsync(client, "/api/invocation/agents/writer");
        Assert.Equal("You write poems.", (string)detail["systemPrompt"]!);
        Assert.StartsWith("You are a writing agent", (string)detail["original"]!["systemPrompt"]!);
        Assert.Equal(["excalidraw-diagrams", "redaccion-concisa"], detail["skills"]!.AsArray().Select(s => (string)s!));

        (status, JsonObject body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/writer", new JsonObject { ["tools"] = new JsonArray("web_fetch") });
        Assert.Equal((HttpStatusCode.BadRequest, "invocation.notEditable"), (status, (string)body["code"]!));

        (status, JsonObject restored) = await SendAsync(client, HttpMethod.Delete, "/api/invocation/agents/writer/content");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False((bool)restored["contentOverridden"]!);
        Assert.StartsWith("You are a writing agent", (string)restored["systemPrompt"]!);
        Assert.False(File.Exists(Path.Combine(AgentOverrides, "writer.md")));
        Assert.Equal(before, await File.ReadAllTextAsync(shippedFile));
    }

    [Fact]
    public async Task An_override_back_to_the_shipped_text_leaves_nothing_and_invalid_ones_are_refused()
    {
        HttpClient client = await StartAsync();
        string original = (string)(await GetAsync(client, "/api/invocation/agents/reviewer"))["systemPrompt"]!;

        (HttpStatusCode status, JsonObject body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/reviewer", new JsonObject { ["systemPrompt"] = "   " });
        Assert.Equal((HttpStatusCode.BadRequest, "invocation.promptInvalid"), (status, (string)body["code"]!));
        (status, body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/reviewer", new JsonObject { ["profile"] = "nope" });
        Assert.Equal((HttpStatusCode.BadRequest, "invocation.profileUnknown"), (status, (string)body["code"]!));
        Assert.False(Directory.Exists(AgentOverrides) && Directory.EnumerateFiles(AgentOverrides).Any());

        await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/reviewer", new JsonObject { ["systemPrompt"] = "Review briefly." });
        Assert.True(File.Exists(Path.Combine(AgentOverrides, "reviewer.md")));
        (status, body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/reviewer", new JsonObject { ["systemPrompt"] = original });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False((bool)body["contentOverridden"]!);
        Assert.False(File.Exists(Path.Combine(AgentOverrides, "reviewer.md")));
    }

    [Fact]
    public async Task The_overridden_creator_and_principal_still_run_a_simulated_flow()
    {
        HttpClient client = await StartAsync();
        await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/creator", new JsonObject { ["systemPrompt"] = "You create agents, briefly.", ["profile"] = "rb" });
        await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/principal", new JsonObject { ["description"] = "The boss." });
        Assert.Equal("The boss.", (string)Item(await GetAsync(client, "/api/invocation"), "agents", "principal")["description"]!);

        await using SseClient sse = await SseClient.ConnectAsync(client, "ed1");
        (HttpStatusCode status, JsonObject started) = await SendAsync(client, HttpMethod.Post, "/api/agents/sessions/ed1/messages",
            new JsonObject { ["text"] = "/create-agent crea un agente para hacer gráficos excalidraw", ["options"] = new JsonObject { ["simulated"] = true } });
        Assert.Equal(HttpStatusCode.OK, status);
        string flowId = (string)started["flowId"]!;
        JsonObject completed = await sse.WaitAsync(e => (string)e["type"]! == "command.completed" && (string)e["flowId"]! == flowId);
        Assert.Equal("succeeded", (string)completed["status"]!);
    }

    [Fact]
    public async Task A_library_agent_gets_its_prompt_tools_and_skills_from_the_pickers()
    {
        HttpClient client = await StartAsync();
        await SendAsync(client, HttpMethod.Post, "/api/invocation/skills", Draft("solo-usuario", disable: true));
        string path = Path.Combine(Library, "relato-critico.md");

        (HttpStatusCode status, JsonObject body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/relato-critico", new JsonObject { ["tools"] = new JsonArray("nope") });
        Assert.Equal((HttpStatusCode.BadRequest, "invocation.toolUnknown"), (status, (string)body["code"]!));
        (status, body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/relato-critico", new JsonObject { ["skills"] = new JsonArray("solo-usuario") });
        Assert.Equal((HttpStatusCode.BadRequest, "invocation.skillNotGrantable"), (status, (string)body["code"]!));

        (status, body) = await SendAsync(client, HttpMethod.Put, "/api/invocation/agents/relato-critico", new JsonObject
        {
            ["systemPrompt"] = "You compare two drafts and pick one.",
            ["tools"] = new JsonArray("web_fetch"),
            ["skills"] = new JsonArray("redaccion-concisa"),
            ["modelInvocable"] = false,
        });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False((bool)body["modelInvocable"]!);
        string text = await File.ReadAllTextAsync(path);
        Assert.Contains("tools: [\"web_fetch\"]", text);
        Assert.Contains("skills: [\"redaccion-concisa\"]", text);
        Assert.Contains("disable-model-invocation: true", text);
        Assert.Contains("You compare two drafts and pick one.", text);
        Assert.Contains("created-at: \"2026-12-20T11:50:24.2018775+00:00\"", text);
        JsonObject detail = await GetAsync(client, "/api/invocation/agents/relato-critico");
        Assert.Equal(("library", "You compare two drafts and pick one."), ((string)detail["origin"]!, (string)detail["systemPrompt"]!));
        Assert.False(Directory.Exists(AgentOverrides));
    }

    // ------------------------------------------------------------------ commands and prompts

    [Fact]
    public async Task Each_command_says_whether_it_runs_a_model()
    {
        HttpClient client = await StartAsync();

        JsonObject list = await GetAsync(client, "/api/invocation");

        JsonObject create = Item(list, "commands", "create-agent");
        Assert.Equal(("agent", "creator"), ((string)create["runs"]!, (string)create["agent"]!));
        foreach (string name in new[] { "agents", "cancel", "delete-agent", "help", "save-agent" })
        {
            JsonObject command = Item(list, "commands", name);
            Assert.Equal("deterministic", (string)command["runs"]!);
            Assert.Null(command["agent"]);
        }
    }

    [Fact]
    public async Task The_coordinator_prompts_are_listed_with_the_demo_texts_of_the_language()
    {
        HttpClient client = await StartAsync("es");

        JsonObject prompts = await GetAsync(client, "/api/invocation/prompts");

        Assert.Equal("agents/coordinator/es", (string)prompts["directory"]!);
        JsonArray items = prompts["items"]!.AsArray();
        JsonObject question = (JsonObject)Assert.Single(items, i => (string)i!["name"]! == "plan-confirm-question")!;
        Assert.Equal(("demo", true), ((string)question["source"]!, (bool)question["overridden"]!));
        JsonObject creator = (JsonObject)Assert.Single(items, i => (string)i!["name"]! == "creator")!;
        Assert.Equal(("framework", false), ((string)creator["source"]!, (bool)creator["overridden"]!));
        Assert.Equal("host", (string)Assert.Single(items, i => (string)i!["name"]! == "principal-creation")!["source"]!);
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
