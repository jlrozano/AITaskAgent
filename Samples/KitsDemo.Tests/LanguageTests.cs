using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;

namespace KitsDemo.Tests;

/// <summary>How the server reads the language of a request (<c>Accept-Language</c>).</summary>
public sealed class DemoLanguageTests
{
    [Theory]
    [InlineData("es", UiLanguage.Es)]
    [InlineData("es-ES", UiLanguage.Es)]
    [InlineData("ES", UiLanguage.Es)]
    [InlineData("es-ES,es;q=0.9", UiLanguage.Es)]
    [InlineData("es;q=0.8", UiLanguage.Es)]
    [InlineData("en", UiLanguage.En)]
    [InlineData("en-US,es;q=0.9", UiLanguage.En)]
    [InlineData("fr", UiLanguage.En)]
    [InlineData("", UiLanguage.En)]
    [InlineData(null, UiLanguage.En)]
    public void Only_a_first_tag_that_starts_with_es_is_Spanish(string? header, UiLanguage expected) =>
        Assert.Equal(expected, DemoLanguage.Parse(header));
}

/// <summary>
/// The texts the demo writes itself follow the client's language, end to end: the simulated model, the coordinator's
/// prompts of a plan, the errors of the endpoints and the <c>/</c> menu. The codes and the shapes of the events do not change.
/// </summary>
public sealed partial class AgentFlowTests
{
    [Fact]
    public async Task In_English_a_plan_is_proposed_with_Run_and_Change_and_Change_gets_the_English_reply()
    {
        HttpClient client = await StartAsync(language: "en");
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (HttpStatusCode status, JsonObject started) = await SendAsync(client, "s1", "Prepare a technical report on serverless computing, researching pros and cons");
        Assert.Equal(HttpStatusCode.OK, status);
        string flowId = (string)started["flowId"]!;

        JsonObject question = await sse.WaitAsync("principal.question");
        Assert.Equal(["Run", "Change…"], question["options"]!.AsArray().Select(o => (string)o!));
        string text = (string)question["question"]!;
        Assert.StartsWith("Plan: Technical report of pros and cons\n1a. researcher (in parallel): Research the pros", text, StringComparison.Ordinal);
        Assert.EndsWith("\nShall I run it?", text, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "s1", "Change…")).Status);
        await sse.WaitAsync(e => Is(e, "flow.completed") && (string)e["flowId"]! == flowId);
        List<JsonObject> events = [.. sse.Seen.Where(e => (string?)e["flowId"] == flowId)];

        Assert.DoesNotContain(events, e => Is(e, "plan.started") || Is(e, "agent.started"));
        int last = events.Where(e => Is(e, "principal.started")).Max(e => (int)e["activation"]!);
        Assert.StartsWith("OK, I won't run it. Tell me what to change", StreamTexts(events)[$"{flowId}|p|{last}|text.delta"].Trim(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task In_English_a_request_that_asks_for_a_review_launches_three_agents_and_every_text_of_the_flow_is_English()
    {
        HttpClient client = await StartAsync(language: "en");
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (HttpStatusCode status, JsonObject started) = await SendAsync(client, "s1", "Prepare a short note on specialty coffee and review it");
        Assert.Equal(HttpStatusCode.OK, status);

        // The writer asks the tone with the English options.
        JsonObject question = await sse.WaitAsync(IsUserQuestion);
        Assert.Equal("What tone do you prefer: formal or friendly?", (string)question["question"]!);
        Assert.Equal(["Formal", "Friendly"], question["options"]!.AsArray().Select(o => (string)o!));
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(client, "s1", question, "Friendly")).Status);
        await sse.WaitAsync("flow.completed");

        List<JsonObject> events = sse.Seen;
        Assert.Equal(["researcher", "reviewer", "writer"],
            events.Where(e => (string)e["type"]! == "agent.started" && (int)e["activation"]! == 1).Select(e => (string)e["agent"]!).Order(StringComparer.Ordinal));
        string principal = Text(events, "principal.event");
        Assert.Contains("I've launched 3 agents in the background: ", principal);
        Assert.Contains("## Final result", principal);
        Assert.Contains("**Requested tone:** Friendly", principal);
        Assert.Contains("- **Finding 1.**", principal);
        Assert.Contains("- **Verdict:** valid with minor changes.", principal);
        Assert.DoesNotContain("He lanzado", principal);
        Assert.DoesNotContain("Resultado final", principal);
        Assert.Equal("completed", (string)events[^1]["reason"]!);
    }

    [Fact]
    public async Task The_error_of_an_unknown_profile_follows_the_language_of_the_request_and_keeps_its_code()
    {
        HttpClient spanish = await StartAsync();
        HttpClient english = ClientFor("en");
        HttpClient none = _app!.GetTestClient();

        (HttpStatusCode es, JsonObject esBody) = await SendAsync(spanish, "s1", "hola", simulated: false, profile: "nope");
        (HttpStatusCode en, JsonObject enBody) = await SendAsync(english, "s2", "hello", simulated: false, profile: "nope");
        (HttpStatusCode missing, JsonObject missingBody) = await SendAsync(none, "s3", "hello", simulated: false, profile: "nope");

        Assert.Equal((HttpStatusCode.BadRequest, "agents.profileUnknown"), (es, (string)esBody["code"]!));
        Assert.Equal("El perfil 'nope' no existe en la configuración.", (string)esBody["message"]!);
        Assert.Equal((HttpStatusCode.BadRequest, "agents.profileUnknown"), (en, (string)enBody["code"]!));
        Assert.Equal("The profile 'nope' does not exist in the configuration.", (string)enBody["message"]!);

        // No header: English.
        Assert.Equal("The profile 'nope' does not exist in the configuration.", (string)missingBody["message"]!);
        Assert.Equal(HttpStatusCode.BadRequest, missing);
    }

    [Fact]
    public async Task The_slash_menu_describes_commands_agents_and_example_skills_in_the_language_of_the_request()
    {
        HttpClient spanish = await StartAsync();
        HttpClient english = ClientFor("en");

        JsonArray es = (await GetJsonAsync(spanish, "/api/agents/slash"))["entries"]!.AsArray();
        JsonArray en = (await GetJsonAsync(english, "/api/agents/slash"))["entries"]!.AsArray();
        JsonNode Entry(JsonArray entries, string name) => Assert.Single(entries, e => (string)e!["name"]! == name)!;

        Assert.Equal("Lista los comandos, las skills y los agentes que puedes llamar con /.", (string)Entry(es, "help")["description"]!);
        Assert.Equal("Lists the commands, skills and agents you can call with /.", (string)Entry(en, "help")["description"]!);
        Assert.Equal("/cancel <id del proceso>", (string)Entry(es, "cancel")["usage"]!);
        Assert.Equal("/cancel <process id>", (string)Entry(en, "cancel")["usage"]!);
        Assert.Equal("/create-agent <what the agent should do>", (string)Entry(en, "create-agent")["usage"]!);
        Assert.Equal("/researcher <encargo>", (string)Entry(es, "researcher")["usage"]!);
        Assert.Equal("/researcher <task>", (string)Entry(en, "researcher")["usage"]!);

        // The example skills: their files are Spanish, and in English the demo describes them itself.
        Assert.Equal("/excalidraw-diagrams <qué quieres dibujar>", (string)Entry(es, "excalidraw-diagrams")["usage"]!);
        Assert.Equal("/excalidraw-diagrams <what to draw>", (string)Entry(en, "excalidraw-diagrams")["usage"]!);
        Assert.StartsWith("Devuelve un diagrama", (string)Entry(es, "excalidraw-diagrams")["description"]!);
        Assert.StartsWith("Returns a diagram", (string)Entry(en, "excalidraw-diagrams")["description"]!);
        Assert.StartsWith("The demo's writing style", (string)Entry(en, "redaccion-concisa")["description"]!);

        // Same entries, same kinds: only the texts change.
        Assert.Equal(es.Select(e => ((string)e!["kind"]!, (string)e["name"]!)), en.Select(e => ((string)e!["kind"]!, (string)e["name"]!)));
    }

    [Fact]
    public async Task In_English_stop_the_research_is_a_stop_and_stop_by_tomorrow_is_a_request()
    {
        HttpClient client = await StartAsync(language: "en");
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        await SendAsync(client, "s1", "Stop the research");
        await sse.WaitAsync("flow.completed");
        Assert.Contains("There is no process of “researcher” in this flow", Text(sse.Seen, "principal.event"));
        Assert.DoesNotContain(sse.Seen, e => (string)e["type"]! == "agent.started");

        // The trigger phrases are recognised in either language: a Spanish stop in an English flow, answered in English.
        await using SseClient again = await SseClient.ConnectAsync(client, "s2");
        await SendAsync(client, "s2", "Detén al redactor");
        await again.WaitAsync("flow.completed");
        Assert.Contains("There is no process of “writer” in this flow", Text(again.Seen, "principal.event"));

        await using SseClient request = await SseClient.ConnectAsync(client, "s3");
        await RunFlowAsync(client, request, "s3", "Stop by tomorrow, prepare a short note on coffee");
        Assert.Contains(request.Seen, e => (string)e["type"]! == "agent.started" && (string)e["agent"]! == "researcher");
    }

    private static async Task<JsonObject> GetJsonAsync(HttpClient client, string path) =>
        (JsonObject)JsonNode.Parse(await client.GetStringAsync(path))!;
}
