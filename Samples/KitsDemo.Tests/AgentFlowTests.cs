using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AITaskAgent.LLM.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace KitsDemo.Tests;

/// <summary>A client of the session's SSE stream: reads it in the background and lets a test wait for an event.</summary>
internal sealed class SseClient : IAsyncDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<JsonObject> _events = Channel.CreateUnbounded<JsonObject>();
    private readonly HttpResponseMessage _response;
    private readonly Task _pump;

    private SseClient(HttpResponseMessage response)
    {
        _response = response;
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Every event read so far by <see cref="WaitAsync"/>, in order.</summary>
    public List<JsonObject> Seen { get; } = [];

    public static async Task<SseClient> ConnectAsync(HttpClient client, string session, long? lastEventId = null, string query = "")
    {
        using HttpRequestMessage request = new(HttpMethod.Get, $"/api/agents/sessions/{session}/events{query}");
        if (lastEventId is { } id)
        {
            request.Headers.TryAddWithoutValidation("Last-Event-ID", id.ToString(CultureInfo.InvariantCulture));
        }

        HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        return new SseClient(response);
    }

    /// <summary>Reads until an event matches and returns it; everything read is kept in <see cref="Seen"/>.</summary>
    public async Task<JsonObject> WaitAsync(Func<JsonObject, bool> match)
    {
        using CancellationTokenSource timeout = new(Limit);
        try
        {
            while (true)
            {
                JsonObject e = await _events.Reader.ReadAsync(timeout.Token);
                Seen.Add(e);
                if (match(e))
                {
                    return e;
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ChannelClosedException)
        {
            throw new TimeoutException("The expected event did not arrive. Seen: " + string.Join(", ", Seen.Select(s => (string)s["type"]!)));
        }
    }

    public Task<JsonObject> WaitAsync(string type) => WaitAsync(e => (string)e["type"]! == type);

    private async Task PumpAsync()
    {
        try
        {
            using StreamReader reader = new(await _response.Content.ReadAsStreamAsync(_cts.Token), Encoding.UTF8);
            string? id = null, type = null, data = null;
            while (await reader.ReadLineAsync(_cts.Token) is { } line)
            {
                if (line.Length == 0)
                {
                    if (data is not null)
                    {
                        JsonObject e = (JsonObject)JsonNode.Parse(data)!;
                        // The frame and its JSON say the same.
                        Assert.Equal(id, ((long)e["seq"]!).ToString(CultureInfo.InvariantCulture));
                        Assert.Equal(type, (string)e["type"]!);
                        _events.Writer.TryWrite(e);
                    }

                    id = type = data = null;
                }
                else if (line.StartsWith("id: ", StringComparison.Ordinal)) { id = line[4..]; }
                else if (line.StartsWith("event: ", StringComparison.Ordinal)) { type = line[7..]; }
                else if (line.StartsWith("data: ", StringComparison.Ordinal)) { data = line[6..]; }
            }

            _events.Writer.TryComplete();
        }
        catch (Exception e)
        {
            _events.Writer.TryComplete(e is OperationCanceledException or IOException ? null : e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _response.Dispose();
        await _pump;
        _cts.Dispose();
    }
}

/// <summary>The Agents tab's API, driven by the scripted model: nothing here calls a real one.</summary>
public sealed partial class AgentFlowTests : IAsyncDisposable
{
    private const string Request = "Prepara una nota breve sobre el café de especialidad";

    private const string Config = """
        {
          "AITaskAgent": { "LlmProviders": {
            "Providers": { "pa": { "ServiceType": "fake-a", "BaseUrl": "http://a.test" } },
            "Profiles": {
              "ra": { "Provider": "pa", "Model": "model-a" },
              "notools": { "Provider": "pa", "Model": "model-a", "Inference": { "Options": { "ToolSupport": false } } }
            },
            "DefaultProfile": "ra"
          } }
        }
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kitsdemo-agents-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeLlm _a = new("fake-a", "Ho", "la ", "mundo");
    private WebApplication? _app;

    /// <summary>
    /// Starts the host and returns a client that sends <paramref name="language"/> as its <c>Accept-Language</c> on every
    /// request (Spanish by default: most tests pin the Spanish texts of the demo).
    /// </summary>
    private async Task<HttpClient> StartAsync(int simulatedDelayMs = 0, Action<IServiceCollection>? services = null, string language = "es")
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(Path.Combine(_dir, "llm.json"), Config);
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
                    // The scripted model does not wait: the flows of the tests last milliseconds (but for the test of
                    // a time limit, which needs an agent that is still working when it expires).
                    ["KitsDemo:Agents:SimulatedDelayMs"] = simulatedDelayMs.ToString(CultureInfo.InvariantCulture),
                });
            },
            s =>
            {
                s.AddSingleton<ILlmService>(_a);
                services?.Invoke(s);
            },
            _dir);
        await _app.StartAsync();
        return ClientFor(language);
    }

    /// <summary>A client of the running host that sends <paramref name="language"/> as its <c>Accept-Language</c>.</summary>
    private HttpClient ClientFor(string language)
    {
        HttpClient client = _app!.GetTestClient();
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> PostAsync(HttpClient client, string path, JsonObject? body = null)
    {
        using StringContent content = new(body?.ToJsonString() ?? "", Encoding.UTF8, "application/json");
        HttpResponseMessage response = await client.PostAsync("/api/agents/sessions/" + path, content);
        return (response.StatusCode, (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    private static Task<(HttpStatusCode Status, JsonObject Body)> SendAsync(HttpClient client, string session, string text, bool simulated = true, string? profile = null, string profileKey = "profile")
    {
        JsonObject options = new() { ["simulated"] = simulated };
        if (profile is not null)
        {
            options[profileKey] = profile;
        }

        return PostAsync(client, $"{session}/messages", new JsonObject { ["text"] = text, ["options"] = options });
    }

    private static Task<(HttpStatusCode Status, JsonObject Body)> AnswerAsync(HttpClient client, string session, JsonObject question, string text) =>
        PostAsync(client, $"{session}/answers", new JsonObject { ["processId"] = (string)question["processId"]!, ["questionId"] = (string)question["questionId"]!, ["text"] = text });

    private static async Task<JsonObject> StateAsync(HttpClient client, string session) =>
        (JsonObject)JsonNode.Parse(await client.GetStringAsync($"/api/agents/sessions/{session}/state"))!;

    private static bool IsUserQuestion(JsonObject e) => (string)e["type"]! == "agent.question" && (string)e["target"]! == "user";

    /// <summary>The <c>user.message</c> of a flow (the first one after the events already read).</summary>
    private static Task<JsonObject> UserMessageAsync(SseClient sse, string flowId) =>
        sse.WaitAsync(e => (string)e["type"]! == "user.message" && (string)e["flowId"]! == flowId);

    /// <summary>Answers the writer's question, whether it was already read or is still to come, and reads up to <c>flow.completed</c>.</summary>
    private static async Task<JsonObject> FinishFlowAsync(HttpClient client, SseClient sse, string session, string flowId)
    {
        JsonObject writer = sse.Seen.FirstOrDefault(e => IsUserQuestion(e) && (string)e["flowId"]! == flowId) ?? await sse.WaitAsync(IsUserQuestion);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(client, session, writer, "cercano")).Status);
        return await sse.WaitAsync("flow.completed");
    }

    /// <summary>Starts a simulated flow, answers the writer's question and reads the stream up to <c>flow.completed</c>.</summary>
    private static async Task<string> RunFlowAsync(HttpClient client, SseClient sse, string session, string text = Request)
    {
        (HttpStatusCode status, JsonObject started) = await SendAsync(client, session, text);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("started", (string)started["delivery"]!);
        JsonObject question = await sse.WaitAsync(IsUserQuestion);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(client, session, question, "cercano y directo")).Status);
        await sse.WaitAsync("flow.completed");
        return (string)started["flowId"]!;
    }

    private static bool IsDelta(JsonObject e) => e["event"] is JsonObject inner && (string?)inner["type"] is "text.delta" or "thinking.delta";

    private static IEnumerable<JsonObject> NotDeltas(IEnumerable<JsonObject> events) => events.Where(e => !IsDelta(e));

    /// <summary>
    /// The text of each stream as the client builds it: per stream (an activation of the principal, a process of an
    /// agent) and kind, a delta at or below the highest <c>seq</c> (or <c>merged.to</c>) already applied is dropped.
    /// </summary>
    private static Dictionary<string, string> StreamTexts(IEnumerable<JsonObject> events)
    {
        Dictionary<string, long> applied = [];
        Dictionary<string, StringBuilder> texts = [];
        foreach (JsonObject e in events.Where(IsDelta))
        {
            string stream = (string)e["type"]! == "principal.event"
                ? $"{(string)e["flowId"]!}|p|{(int)e["activation"]!}"
                : $"{(string)e["flowId"]!}|a|{(string)e["agent"]!}|{(string?)e["processId"]}";
            long seq = (long)e["seq"]!;
            if (applied.TryGetValue(stream, out long last) && seq <= last)
            {
                continue;
            }

            applied[stream] = (long?)e["merged"]?["to"] ?? seq;
            string key = stream + "|" + (string)e["event"]!["type"]!;
            (texts.TryGetValue(key, out StringBuilder? text) ? text : texts[key] = new StringBuilder()).Append((string)e["event"]!["text"]!);
        }

        return texts.ToDictionary(t => t.Key, t => t.Value.ToString());
    }

    private static string[] Types(IEnumerable<JsonObject> events) => [.. events.Select(e => (string)e["type"]!)];

    /// <summary>The text an activation of the principal, or an agent, wrote: its <c>text.delta</c> events joined.</summary>
    private static string Text(IEnumerable<JsonObject> events, string type, string? agent = null) => string.Concat(events
        .Where(e => (string)e["type"]! == type && (agent is null || (string)e["agent"]! == agent) && (string)e["event"]!["type"]! == "text.delta")
        .Select(e => (string)e["event"]!["text"]!));

    [Fact]
    public async Task A_message_starts_a_flow_in_the_background_and_the_stream_delivers_it_from_flow_started_to_flow_completed()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (HttpStatusCode status, JsonObject started) = await SendAsync(client, "s1", Request);

        // The POST answered while the flow was still on its way: the writer has not even been answered yet.
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("started", (string)started["delivery"]!);
        string flowId = (string)started["flowId"]!;
        JsonObject state = await StateAsync(client, "s1");
        Assert.True((bool)state["running"]!);
        Assert.Equal(flowId, (string)state["flowId"]!);

        JsonObject question = await sse.WaitAsync(IsUserQuestion);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(client, "s1", question, "cercano")).Status);
        JsonObject completed = await sse.WaitAsync("flow.completed");

        List<JsonObject> events = sse.Seen;
        string[] types = Types(events);
        Assert.Equal(["flow.started", "user.message", "principal.started"], types[..3]);
        Assert.Equal("flow.completed", types[^1]);
        Assert.Equal("completed", (string)completed["reason"]!);
        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(e => (long)e["seq"]!));
        Assert.All(events, e => Assert.Equal(flowId, (string)e["flowId"]!));

        Assert.True((bool)events[0]["simulated"]!);
        // The agent files of agents/catalog, in the order of their file names.
        Assert.Equal(["researcher", "reviewer", "writer"], events[0]["agents"]!.AsArray().Select(a => (string)a!["name"]!));
        Assert.Equal(Request, (string)events[1]["text"]!);
        Assert.Equal("started", (string)events[1]["delivery"]!);

        // Two agents in parallel, each with its process; the researcher's own tool is attributed to its process.
        Assert.Equal(["researcher", "writer"], events.Where(e => (string)e["type"]! == "agent.started" && (int)e["activation"]! == 1).Select(e => (string)e["agent"]!).Order());
        JsonObject tool = events.First(e => (string)e["type"]! == "agent.event" && (string)e["event"]!["type"]! == "tool.completed");
        Assert.Equal("researcher", (string)tool["agent"]!);
        Assert.Equal("get_current_time", (string)tool["event"]!["name"]!);
        Assert.StartsWith("p-", (string)tool["processId"]!);
        Assert.Equal(2, events.Count(e => (string)e["type"]! == "agent.completed" && (string)e["status"]! == "completed"));

        // The principal launched with its tools, read the results and closed with the synthesis.
        string[] principalTools = [.. events.Where(e => (string)e["type"]! == "principal.event" && (string)e["event"]!["type"]! == "tool.started").Select(e => (string)e["event"]!["name"]!)];
        Assert.Contains("agent_researcher", principalTools);
        Assert.Contains("agent_writer", principalTools);
        Assert.DoesNotContain("agent_reviewer", principalTools);
        Assert.Contains("read_agent_results", principalTools);
        string principal = Text(events, "principal.event");
        Assert.Contains("He lanzado 2 agentes", principal);
        Assert.Contains("## Resultado final", principal);
        Assert.Contains("Tono pedido:** cercano", principal);
        Assert.Contains(events, e => (string)e["type"]! == "principal.event" && (string)e["event"]!["type"]! == "usage");

        state = await StateAsync(client, "s1");
        Assert.False((bool)state["running"]!);
        Assert.Null(state["snapshot"]);
        Assert.Equal(events.Count, (long)state["lastSeq"]!);
    }

    [Fact]
    public async Task The_writer_question_is_in_the_stream_and_in_the_state_and_only_its_first_answer_is_accepted()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        await SendAsync(client, "s1", Request);

        JsonObject question = await sse.WaitAsync(IsUserQuestion);

        Assert.Equal("writer", (string)question["agent"]!);
        Assert.Contains("tono", (string)question["question"]!);
        // The alternatives it offers travel with the question, in the event and in the snapshot of the state.
        Assert.Equal(["Formal", "Cercano"], question["options"]!.AsArray().Select(o => (string)o!));
        JsonObject snapshot = (JsonObject)(await StateAsync(client, "s1"))["snapshot"]!;
        JsonObject pending = (JsonObject)Assert.Single(snapshot["pendingQuestions"]!.AsArray())!;
        Assert.Equal((string)question["questionId"]!, (string)pending["questionId"]!);
        Assert.Equal("user", (string)pending["target"]!);
        Assert.Equal(["Formal", "Cercano"], pending["options"]!.AsArray().Select(o => (string)o!));
        Assert.Equal("waitingUser", (string)snapshot["processes"]!.AsArray().Single(p => (string)p!["agentName"]! == "writer")!["state"]!);

        (HttpStatusCode wrong, JsonObject wrongBody) = await PostAsync(client, "s1/answers",
            new JsonObject { ["processId"] = (string)question["processId"]!, ["questionId"] = "q-00000000", ["text"] = "formal" });
        Assert.Equal(HttpStatusCode.Conflict, wrong);
        Assert.Equal("question.notPending", (string)wrongBody["code"]!);

        (HttpStatusCode first, JsonObject firstBody) = await AnswerAsync(client, "s1", question, "cercano y directo");
        Assert.Equal(HttpStatusCode.OK, first);
        Assert.True((bool)firstBody["accepted"]!);

        await sse.WaitAsync("flow.completed");
        Assert.Contains(sse.Seen, e => (string)e["type"]! == "agent.answered" && (string)e["questionId"]! == (string)question["questionId"]! && (string)e["target"]! == "user");
        // The accepted answer is in the log, with its text, before the agent.answered it causes (a client that replays the log shows it).
        int answer = sse.Seen.FindIndex(e => (string)e["type"]! == "user.answer" && (string)e["questionId"]! == (string)question["questionId"]!);
        Assert.True(answer >= 0);
        Assert.Equal("cercano y directo", (string)sse.Seen[answer]["text"]!);
        Assert.True(answer < sse.Seen.FindIndex(e => (string)e["type"]! == "agent.answered" && (string)e["target"]! == "user"));
        Assert.Single(sse.Seen, e => (string)e["type"]! == "user.answer");
        Assert.Contains("Tono pedido:** cercano y directo", Text(sse.Seen, "agent.event", "writer"));

        (HttpStatusCode second, JsonObject secondBody) = await AnswerAsync(client, "s1", question, "formal");
        Assert.Equal(HttpStatusCode.Conflict, second);
        Assert.Equal("question.notPending", (string)secondBody["code"]!);
    }

    [Fact]
    public async Task A_message_while_a_flow_runs_is_posted_to_its_principal_and_a_reviewer_question_is_answered_by_it()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        (_, JsonObject started) = await SendAsync(client, "s1", Request + " y revísala");
        JsonObject question = await sse.WaitAsync(IsUserQuestion);

        (HttpStatusCode status, JsonObject posted) = await SendAsync(client, "s1", "Añade un ejemplo concreto");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("posted", (string)posted["delivery"]!);
        Assert.Equal((string)started["flowId"]!, (string)posted["flowId"]!);
        JsonObject message = await sse.WaitAsync(e => (string)e["type"]! == "user.message" && (string)e["delivery"]! == "posted");
        Assert.Equal("Añade un ejemplo concreto", (string)message["text"]!);

        await AnswerAsync(client, "s1", question, "formal");
        await sse.WaitAsync("flow.completed");

        // The principal acknowledged the message in the activation it woke, after the event that records it.
        List<JsonObject> after = sse.Seen[(sse.Seen.IndexOf(message) + 1)..];
        Assert.Contains("Añade un ejemplo concreto", Text(after, "principal.event"));

        // The word "revísala" brought the reviewer in (the accent does not count); its question went to the coordinator, and the principal answered it.
        JsonObject toCoordinator = sse.Seen.Single(e => (string)e["type"]! == "agent.question" && (string)e["target"]! == "coordinator");
        // A question to the coordinator offers nothing to choose from: its options are there, and empty.
        Assert.Empty(toCoordinator["options"]!.AsArray());
        Assert.Equal("reviewer", (string)toCoordinator["agent"]!);
        Assert.Contains(sse.Seen, e => (string)e["type"]! == "principal.event" && (string)e["event"]!["type"]! == "tool.started"
            && (string)e["event"]!["name"]! == "answer_agent_question" && (string)e["event"]!["input"]!["questionId"]! == (string)toCoordinator["questionId"]!);
        Assert.Contains(sse.Seen, e => (string)e["type"]! == "agent.answered" && (string)e["target"]! == "coordinator");
        Assert.Equal(3, sse.Seen.Count(e => (string)e["type"]! == "agent.completed" && (string)e["status"]! == "completed"));
    }

    [Fact]
    public async Task Reconnecting_with_Last_Event_ID_replays_only_what_came_after()
    {
        HttpClient client = await StartAsync();
        List<JsonObject> all;
        await using (SseClient first = await SseClient.ConnectAsync(client, "s1"))
        {
            await RunFlowAsync(client, first, "s1");
            all = first.Seen;
        }

        // The connected client received every delta as it was sent.
        Assert.DoesNotContain(all, e => e["merged"] is not null);
        Assert.Equal(Enumerable.Range(1, all.Count).Select(i => (long)i), all.Select(e => (long)e["seq"]!));

        // Coming back from the middle: the other events after that point, the same and in the same order, and the text
        // of each stream after it, the same once the client's rule is applied, in fewer events (the deltas were joined).
        long cut = (long)all[all.Count / 2]["seq"]!;
        List<JsonObject> missed = [.. all.Where(e => (long)e["seq"]! > cut)];
        await using SseClient again = await SseClient.ConnectAsync(client, "s1", lastEventId: cut);
        await again.WaitAsync("flow.completed");
        Assert.Equal(NotDeltas(missed).Select(e => e.ToJsonString()), NotDeltas(again.Seen).Select(e => e.ToJsonString()));
        Assert.Equal(StreamTexts(missed), StreamTexts(again.Seen));
        Assert.Equal(again.Seen.Select(e => (long)e["seq"]!).Order(), again.Seen.Select(e => (long)e["seq"]!));

        // From the start, a reload sees the whole flow in fewer events.
        await using SseClient fresh = await SseClient.ConnectAsync(client, "s1");
        await fresh.WaitAsync("flow.completed");
        Assert.True(fresh.Seen.Count < all.Count, $"{fresh.Seen.Count} of {all.Count}");
        Assert.Contains(fresh.Seen, e => e["merged"] is not null);
        Assert.Equal(NotDeltas(all).Select(e => e.ToJsonString()), NotDeltas(fresh.Seen).Select(e => e.ToJsonString()));
        Assert.Equal(StreamTexts(all), StreamTexts(fresh.Seen));

        // The same through the query, for the first connection of a client that already has events.
        await using SseClient byQuery = await SseClient.ConnectAsync(client, "s1", query: $"?after={all.Count - 1}");
        JsonObject last = await byQuery.WaitAsync(_ => true);
        Assert.Equal("flow.completed", (string)last["type"]!);

        // A client that is ahead of the log (the host restarted) is told where the stream starts again.
        await using SseClient ahead = await SseClient.ConnectAsync(client, "s1", lastEventId: 100000);
        JsonObject truncated = await ahead.WaitAsync(_ => true);
        Assert.Equal("log.truncated", (string)truncated["type"]!);
        Assert.Equal(1, (long)truncated["firstSeq"]!);
        Assert.Equal(1, (long)(await ahead.WaitAsync(_ => true))["seq"]!);
    }

    [Fact]
    public async Task Cancel_ends_the_flow_with_flow_completed_cancelled()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        await SendAsync(client, "s1", Request);
        await sse.WaitAsync(IsUserQuestion);

        (HttpStatusCode status, JsonObject body) = await PostAsync(client, "s1/cancel");

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.True((bool)body["cancelled"]!);
        JsonObject completed = await sse.WaitAsync("flow.completed");
        Assert.Equal("cancelled", (string)completed["reason"]!);
        Assert.Contains(sse.Seen, e => (string)e["type"]! == "agent.completed" && (string)e["agent"]! == "writer" && (string)e["status"]! == "cancelled");
        Assert.False((bool)(await StateAsync(client, "s1"))["running"]!);
        Assert.False((bool)(await PostAsync(client, "s1/cancel")).Body["cancelled"]!);
    }

    [Fact]
    public async Task A_second_flow_in_the_same_session_continues_the_stream_and_the_conversation_of_the_principal()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        string first = await RunFlowAsync(client, sse, "s1");
        string second = await RunFlowAsync(client, sse, "s1");

        Assert.NotEqual(first, second);
        List<JsonObject> events = sse.Seen;
        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(e => (long)e["seq"]!));
        Assert.Equal([first, second], events.Where(e => (string)e["type"]! == "flow.started").Select(e => (string)e["flowId"]!));
        Assert.Equal([first, second], events.Where(e => (string)e["type"]! == "flow.completed" && (string)e["reason"]! == "completed").Select(e => (string)e["flowId"]!));

        // Tool call ids do not repeat in the session.
        string[] calls = [.. events.Where(e => e["event"] is JsonObject inner && (string)inner["type"]! == "tool.started").Select(e => (string)e["event"]!["callId"]!)];
        Assert.Equal(calls.Length, calls.Distinct().Count());

        // Same request, but the second flow's principal starts with the first flow behind it: its first call carries more context.
        int FirstInput(string flowId) => (int)events.First(e => (string)e["flowId"]! == flowId && (string)e["type"]! == "principal.event" && (string)e["event"]!["type"]! == "usage")["event"]!["inputTokens"]!;
        Assert.True(FirstInput(second) > FirstInput(first));
    }

    [Fact]
    public async Task A_request_that_cannot_start_a_flow_is_refused_before_anything_runs()
    {
        HttpClient client = await StartAsync();

        (HttpStatusCode noText, JsonObject noTextBody) = await PostAsync(client, "s1/messages", new JsonObject { ["options"] = new JsonObject { ["simulated"] = true } });
        (HttpStatusCode badOption, JsonObject badOptionBody) = await PostAsync(client, "s1/messages",
            new JsonObject { ["text"] = "hola", ["options"] = new JsonObject { ["simulated"] = true, ["wakePolicy"] = "Sometimes" } });
        (HttpStatusCode unknown, JsonObject unknownBody) = await SendAsync(client, "s1", "hola", simulated: false, profile: "nope");
        // The legacy option name is still read, as an alias of "profile".
        (HttpStatusCode unknownByAlias, JsonObject unknownByAliasBody) = await SendAsync(client, "s1", "hola", simulated: false, profile: "nope", profileKey: "role");
        (HttpStatusCode noTools, JsonObject noToolsBody) = await SendAsync(client, "s1", "hola", simulated: false, profile: "notools");
        (HttpStatusCode noAnswer, JsonObject noAnswerBody) = await PostAsync(client, "s1/answers", new JsonObject { ["processId"] = "p-1", ["questionId"] = "q-1", ["text"] = "x" });

        Assert.Equal((HttpStatusCode.BadRequest, "request.invalid"), (noText, (string)noTextBody["code"]!));
        Assert.Equal((HttpStatusCode.BadRequest, "request.invalid"), (badOption, (string)badOptionBody["code"]!));
        Assert.Equal((HttpStatusCode.BadRequest, "agents.profileUnknown"), (unknown, (string)unknownBody["code"]!));
        Assert.Equal("El perfil 'nope' no existe en la configuración.", (string)unknownBody["message"]!);
        Assert.Equal((HttpStatusCode.BadRequest, "agents.profileUnknown"), (unknownByAlias, (string)unknownByAliasBody["code"]!));
        Assert.Equal((HttpStatusCode.Conflict, "agents.toolsUnsupported"), (noTools, (string)noToolsBody["code"]!));
        Assert.Contains("modo simulado", (string)noToolsBody["message"]!);
        Assert.Equal((HttpStatusCode.Conflict, "question.notPending"), (noAnswer, (string)noAnswerBody["code"]!));

        JsonObject state = await StateAsync(client, "s1");
        Assert.False((bool)state["running"]!);
        Assert.Equal(0, (long)state["lastSeq"]!);
        Assert.Empty(_a.Models);

        JsonNode catalog = JsonNode.Parse(await client.GetStringAsync("/api/agents/catalog"))!;
        Assert.Equal(["researcher", "reviewer", "writer"], catalog["agents"]!.AsArray().Select(a => (string)a!["name"]!));
        Assert.True((bool)catalog["simulatedAvailable"]!);
        Assert.Equal("EachCompletion", (string)catalog["defaults"]!["wakePolicy"]!);
    }

    [Fact]
    public async Task With_a_configured_profile_the_flow_runs_on_that_profile_with_the_coordinator_tools_and_the_text_verbatim()
    {
        // A fake service registered in the host, as the chat tests do: the path of a configured profile, with no real model.
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        // A file the template renderer would include if the text went through it (its "@[path]" pass).
        string secret = Path.Combine(_dir, "secret.txt");
        await File.WriteAllTextAsync(secret, "TOP-SECRET");
        string literal = $"Di hola. No toques {{{{ input }}}} ni @[{secret}]";

        (HttpStatusCode status, _) = await SendAsync(client, "s1", literal, simulated: false);
        JsonObject completed = await sse.WaitAsync("flow.completed");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("completed", (string)completed["reason"]!);
        JsonObject startedEvent = sse.Seen[0];
        Assert.False((bool)startedEvent["simulated"]!);
        Assert.Equal(("pa", "model-a", "ra"), ((string)startedEvent["provider"]!, (string)startedEvent["model"]!, (string)startedEvent["profile"]!));
        Assert.Equal("Hola mundo", Text(sse.Seen, "principal.event"));
        Assert.Equal(["principal.started", "principal.completed"], Types(sse.Seen).Where(t => t is "principal.started" or "principal.completed"));

        Assert.Equal(["model-a"], _a.Models);
        Assert.Superset(new HashSet<string> { "agent_researcher", "agent_writer", "agent_reviewer", "read_agent_results", "answer_agent_question" }, _a.ToolsOffered[0].ToHashSet());
        Assert.Equal(literal, _a.Requests[0].Last(m => m.Role == "user").Content);
    }

    [Fact]
    public async Task A_question_of_the_principal_keeps_the_flow_alive_with_no_agents_and_the_next_message_answers_it_in_that_flow()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (_, JsonObject first) = await SendAsync(client, "s1", Request + ", pero antes pregúntame el formato");
        string flowId = (string)first["flowId"]!;
        JsonObject question = await sse.WaitAsync("principal.question");
        JsonObject ended = await sse.WaitAsync("principal.completed");

        // The principal asked instead of launching: the typed question, with its options, is its whole turn.
        string questionId = (string)question["questionId"]!;
        Assert.Matches("^q-[0-9a-f]{8}$", questionId);
        Assert.Contains("formato", (string)question["question"]!);
        string[] options = [.. question["options"]!.AsArray().Select(o => (string)o!)];
        Assert.Equal(3, options.Length);
        Assert.DoesNotContain(sse.Seen, e => (string)e["type"]! == "agent.started");

        // The question is not written as text too; the activation it ends names it, after the question.
        Assert.Equal("", Text(sse.Seen, "principal.event"));
        Assert.True((bool)ended["ok"]!);
        Assert.Equal(questionId, (string)ended["questionId"]!);
        Assert.True(sse.Seen.IndexOf(question) < sse.Seen.IndexOf(ended));
        Assert.Null(sse.Seen.Single(e => (string)e["type"]! == "user.message")["questionId"]);

        // Nothing runs and the flow is not over: the coordinator waits for the answer. The question is in the state, as
        // the session's and as the coordinator's, for a client that connects now.
        Assert.DoesNotContain(sse.Seen, e => (string)e["type"]! == "flow.completed");
        JsonObject state = await StateAsync(client, "s1");
        Assert.True((bool)state["running"]!);
        Assert.Equal(flowId, (string)state["flowId"]!);
        JsonObject open = (JsonObject)state["principalQuestion"]!;
        Assert.Equal((flowId, questionId, (string)question["question"]!), ((string)open["flowId"]!, (string)open["questionId"]!, (string)open["question"]!));
        Assert.Equal(options, open["options"]!.AsArray().Select(o => (string)o!));
        Assert.True(DateTimeOffset.TryParse((string)open["askedAt"]!, CultureInfo.InvariantCulture, out _));
        JsonObject snapshot = (JsonObject)state["snapshot"]!;
        Assert.Equal(questionId, (string)snapshot["principalQuestion"]!["questionId"]!);
        Assert.Empty(snapshot["processes"]!.AsArray());
        Assert.False((bool)snapshot["isClosed"]!);

        // The answer is a message like any other: it goes to the flow in flight, and its user.message closes the question.
        (HttpStatusCode status, JsonObject second) = await SendAsync(client, "s1", "Resumen ejecutivo");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("posted", flowId), ((string)second["delivery"]!, (string)second["flowId"]!));
        JsonObject answer = await sse.WaitAsync(e => (string)e["type"]! == "user.message" && (string)e["delivery"]! == "posted");
        Assert.Equal(("Resumen ejecutivo", questionId), ((string)answer["text"]!, (string)answer["questionId"]!));
        Assert.Null((await StateAsync(client, "s1"))["principalQuestion"]);

        // The principal kept the question in its conversation: woken with the answer, it goes on with the usual script
        // in the same flow, names what was chosen and passes it on to the agents. Then the flow ends well.
        JsonObject completed = await FinishFlowAsync(client, sse, "s1", flowId);
        Assert.Equal("completed", (string)completed["reason"]!);
        Assert.Single(sse.Seen, e => (string)e["type"]! == "flow.started");
        Assert.Single(sse.Seen, e => (string)e["type"]! == "flow.completed");
        Assert.All(sse.Seen, e => Assert.Equal(flowId, (string)e["flowId"]!));
        List<JsonObject> after = sse.Seen[(sse.Seen.IndexOf(answer) + 1)..];
        string principal = Text(after, "principal.event");
        Assert.Contains("Anotada tu respuesta: «Resumen ejecutivo». He lanzado 2 agentes", principal);
        Assert.Contains("## Resultado final", principal);
        Assert.Equal(2, after.Count(e => (string)e["type"]! == "agent.started" && (int)e["activation"]! == 1
            && ((string)e["task"]!).Contains("el usuario ha elegido: Resumen ejecutivo", StringComparison.Ordinal)));
        Assert.Single(sse.Seen, e => (string)e["type"]! == "principal.question");
        Assert.DoesNotContain(sse.Seen, e => (string)e["type"]! == "principal.question_timed_out");
    }

    [Fact]
    public async Task A_question_of_the_principal_asked_while_agents_work_is_answered_by_a_message_posted_to_the_flow()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (_, JsonObject started) = await SendAsync(client, "s1", Request + " y pregúntame mientras lo que necesites");
        JsonObject question = await sse.WaitAsync("principal.question");

        // Asked in the activation that launched the agents, after launching them: the flow is alive.
        string flowId = (string)started["flowId"]!;
        string questionId = (string)question["questionId"]!;
        Assert.Equal(1, (int)question["activation"]!);
        Assert.Equal(2, question["options"]!.AsArray().Count);
        Assert.Equal(2, sse.Seen.Count(e => (string)e["type"]! == "principal.event" && (string)e["event"]!["type"]! == "tool.completed" && ((string)e["event"]!["name"]!).StartsWith("agent_", StringComparison.Ordinal)));
        Assert.Contains("He lanzado 2 agentes", Text(sse.Seen, "principal.event"));
        JsonObject state = await StateAsync(client, "s1");
        Assert.True((bool)state["running"]!);
        Assert.Equal(questionId, (string)state["principalQuestion"]!["questionId"]!);

        // The answer goes to the principal of the flow in flight, and its user.message closes the question.
        (HttpStatusCode status, JsonObject posted) = await SendAsync(client, "s1", "Público técnico");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("posted", flowId), ((string)posted["delivery"]!, (string)posted["flowId"]!));
        JsonObject answer = await sse.WaitAsync(e => (string)e["type"]! == "user.message" && (string)e["delivery"]! == "posted");
        Assert.Equal(("Público técnico", questionId), ((string)answer["text"]!, (string)answer["questionId"]!));
        Assert.Null((await StateAsync(client, "s1"))["principalQuestion"]);

        // The writer's own question is another matter, answered through its endpoint; then the flow ends well.
        JsonObject completed = await FinishFlowAsync(client, sse, "s1", flowId);
        Assert.Equal("completed", (string)completed["reason"]!);
        Assert.Single(sse.Seen, e => (string)e["type"]! == "principal.question");
        Assert.Equal(questionId, (string)sse.Seen.Single(e => (string)e["type"]! == "principal.completed" && e["questionId"] is not null)["questionId"]!);
        string principal = Text(sse.Seen[(sse.Seen.IndexOf(answer) + 1)..], "principal.event");
        Assert.Contains("Anotada tu respuesta: «Público técnico»", principal);
        Assert.Contains("## Resultado final", principal);
    }

    [Fact]
    public async Task Cancelling_the_flow_that_waits_for_the_answer_leaves_the_question_of_the_principal_open_for_the_next_message()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        (_, JsonObject first) = await SendAsync(client, "s1", Request + ", pero antes pregúntame el formato");
        string questionId = (string)(await sse.WaitAsync("principal.question"))["questionId"]!;
        // The turn that asked is over (and in the principal's conversation) when its principal.completed is out.
        await sse.WaitAsync(e => (string)e["type"]! == "principal.completed" && (string?)e["questionId"] == questionId);

        // The flow is alive only for the question; cancelling ends it.
        Assert.True((bool)(await StateAsync(client, "s1"))["running"]!);
        await PostAsync(client, "s1/cancel");
        Assert.Equal("cancelled", (string)(await sse.WaitAsync("flow.completed"))["reason"]!);

        // Nobody answered: the question is still the session's open question, with its flow over.
        JsonObject state = await StateAsync(client, "s1");
        Assert.False((bool)state["running"]!);
        Assert.Equal(questionId, (string)state["principalQuestion"]!["questionId"]!);

        // The next message starts a flow, and closes the question.
        (_, JsonObject next) = await SendAsync(client, "s1", "Lista de puntos");
        Assert.Equal("started", (string)next["delivery"]!);
        Assert.NotEqual((string)first["flowId"]!, (string)next["flowId"]!);
        JsonObject answer = await UserMessageAsync(sse, (string)next["flowId"]!);
        Assert.Equal(questionId, (string)answer["questionId"]!);
        Assert.Null((await StateAsync(client, "s1"))["principalQuestion"]);

        // The turn that asked had ended before the cancellation, so the principal still has the question and takes the message as its answer.
        await FinishFlowAsync(client, sse, "s1", (string)next["flowId"]!);
        Assert.Contains("Anotada tu respuesta: «Lista de puntos». He lanzado 2 agentes", Text(sse.Seen[(sse.Seen.IndexOf(answer) + 1)..], "principal.event"));
    }

    /// <summary>Starts a simulated flow that its coordinator puts to rest after one second of only waiting for the user.</summary>
    private static Task<(HttpStatusCode Status, JsonObject Body)> SendRestingAsync(HttpClient client, string session, string text) =>
        PostAsync(client, $"{session}/messages", new JsonObject { ["text"] = text, ["options"] = new JsonObject { ["simulated"] = true, ["idleTimeoutSeconds"] = 1 } });

    [Fact]
    public async Task A_flow_that_only_waits_for_the_answer_of_the_user_goes_to_rest_and_the_next_message_resumes_it_as_the_same_flow()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (_, JsonObject first) = await SendRestingAsync(client, "s1", Request + ", pero antes pregúntame el formato");
        string flowId = (string)first["flowId"]!;
        string questionId = (string)(await sse.WaitAsync("principal.question"))["questionId"]!;
        JsonObject hibernated = await sse.WaitAsync("flow.hibernated");

        // Nobody answered for a second: the run is over, but the flow is not. It is at rest, with its question open.
        Assert.Equal(flowId, (string)hibernated["flowId"]!);
        Assert.Equal(1, (long)sse.Seen[0]["options"]!["idleTimeoutSeconds"]!);
        Assert.DoesNotContain(sse.Seen, e => (string)e["type"]! == "flow.completed");
        JsonObject state = await StateAsync(client, "s1");
        Assert.False((bool)state["running"]!);
        Assert.True((bool)state["hibernated"]!);
        Assert.Equal(flowId, (string)state["flowId"]!);
        Assert.Equal(questionId, (string)state["principalQuestion"]!["questionId"]!);
        Assert.True((bool)state["snapshot"]!["isClosed"]!);
        Assert.Equal(questionId, (string)state["snapshot"]!["principalQuestion"]!["questionId"]!);

        // The next message wakes it: same flow, and the message is the answer to the question.
        (HttpStatusCode status, JsonObject second) = await SendAsync(client, "s1", "Resumen ejecutivo");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("resumed", flowId), ((string)second["delivery"]!, (string)second["flowId"]!));
        JsonObject resumed = await sse.WaitAsync("flow.resumed");
        JsonObject answer = await sse.WaitAsync("user.message");
        Assert.Equal(("Resumen ejecutivo", "resumed", questionId), ((string)answer["text"]!, (string)answer["delivery"]!, (string)answer["questionId"]!));
        Assert.Equal([(long)hibernated["seq"]! + 1, (long)hibernated["seq"]! + 2], [(long)resumed["seq"]!, (long)answer["seq"]!]);
        Assert.Null((await StateAsync(client, "s1"))["principalQuestion"]);

        // The principal had the question in its conversation, which came back with the flow: it goes on with the usual
        // script in its second activation, and the flow ends well. One flow from the first event to the last.
        JsonObject completed = await FinishFlowAsync(client, sse, "s1", flowId);
        Assert.Equal("completed", (string)completed["reason"]!);
        Assert.Single(sse.Seen, e => (string)e["type"]! == "flow.started");
        Assert.All(sse.Seen, e => Assert.Equal(flowId, (string)e["flowId"]!));
        Assert.Equal(Enumerable.Range(1, sse.Seen.Count).Select(i => (long)i), sse.Seen.Select(e => (long)e["seq"]!));
        List<JsonObject> after = sse.Seen[(sse.Seen.IndexOf(answer) + 1)..];
        Assert.Equal(2, (int)after.First(e => (string)e["type"]! == "principal.started")["activation"]!);
        string principal = Text(after, "principal.event");
        Assert.Contains("Anotada tu respuesta: «Resumen ejecutivo». He lanzado 2 agentes", principal);
        Assert.Contains("## Resultado final", principal);
        state = await StateAsync(client, "s1");
        Assert.Equal((false, false), ((bool)state["running"]!, (bool)state["hibernated"]!));
        Assert.Null(state["flowId"]);
    }

    [Fact]
    public async Task The_answer_to_the_question_of_an_agent_resumes_the_flow_at_rest_and_that_process_goes_on()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (_, JsonObject started) = await SendRestingAsync(client, "s1", Request);
        string flowId = (string)started["flowId"]!;
        JsonObject question = await sse.WaitAsync(IsUserQuestion);
        await sse.WaitAsync("flow.hibernated");

        // The researcher finished and the principal was told; only the writer's question is left, and it is in the state.
        string processId = (string)question["processId"]!;
        JsonObject state = await StateAsync(client, "s1");
        Assert.True((bool)state["hibernated"]!);
        JsonObject pending = (JsonObject)Assert.Single(state["snapshot"]!["pendingQuestions"]!.AsArray())!;
        Assert.Equal((processId, (string)question["questionId"]!), ((string)pending["processId"]!, (string)pending["questionId"]!));

        // An answer nobody waits for does not wake the flow.
        (HttpStatusCode refused, JsonObject error) = await PostAsync(client, "s1/answers",
            new JsonObject { ["processId"] = processId, ["questionId"] = "q-00000000", ["text"] = "cercano" });
        Assert.Equal(HttpStatusCode.Conflict, refused);
        Assert.Equal("question.notPending", (string)error["code"]!);
        Assert.True((bool)(await StateAsync(client, "s1"))["hibernated"]!);
        Assert.Equal("flow.hibernated", (string)sse.Seen[^1]["type"]!);

        // The right one does: the same process goes on with it and the flow ends.
        (HttpStatusCode status, JsonObject accepted) = await AnswerAsync(client, "s1", question, "cercano");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((true, "resumed"), ((bool)accepted["accepted"]!, (string)accepted["delivery"]!));
        JsonObject completed = await sse.WaitAsync("flow.completed");
        Assert.True((string)completed["reason"]! == "completed", completed.ToJsonString());
        Assert.All(sse.Seen, e => Assert.Equal(flowId, (string)e["flowId"]!));

        List<JsonObject> after = sse.Seen[(Array.IndexOf(Types(sse.Seen), "flow.hibernated") + 1)..];
        Assert.Equal(["flow.resumed", "user.answer"], Types(after)[..2]);
        Assert.Equal((processId, "cercano"), ((string)after[1]["processId"]!, (string)after[1]["text"]!));
        Assert.Equal(processId, (string)after.Single(e => (string)e["type"]! == "agent.answered")["processId"]!);
        JsonObject again = after.Single(e => (string)e["type"]! == "agent.started");
        Assert.Equal((processId, "writer", 2), ((string)again["processId"]!, (string)again["agent"]!, (int)again["activation"]!));
        Assert.Equal((processId, "completed"), ((string)after.Single(e => (string)e["type"]! == "agent.completed")["processId"]!, (string)after.Single(e => (string)e["type"]! == "agent.completed")["status"]!));
        Assert.Contains("## Resultado final", Text(after, "principal.event"));
        Assert.Single(sse.Seen, e => (string)e["type"]! == "flow.resumed");
    }

    [Fact]
    public async Task Cancelling_a_flow_at_rest_discards_it_and_the_next_message_starts_another()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        (_, JsonObject first) = await SendRestingAsync(client, "s1", Request + ", pero antes pregúntame el formato");
        string flowId = (string)first["flowId"]!;
        await sse.WaitAsync("flow.hibernated");

        (HttpStatusCode status, JsonObject cancelled) = await PostAsync(client, "s1/cancel");

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.True((bool)cancelled["cancelled"]!);
        JsonObject completed = await sse.WaitAsync("flow.completed");
        Assert.Equal((flowId, "cancelled"), ((string)completed["flowId"]!, (string)completed["reason"]!));
        JsonObject state = await StateAsync(client, "s1");
        Assert.Equal((false, false), ((bool)state["running"]!, (bool)state["hibernated"]!));
        Assert.Null(state["flowId"]);
        Assert.False((bool)(await PostAsync(client, "s1/cancel")).Body["cancelled"]!);

        // Nothing is left to resume: the next message starts a flow of its own.
        (_, JsonObject next) = await SendAsync(client, "s1", "Lista de puntos");
        Assert.Equal("started", (string)next["delivery"]!);
        Assert.NotEqual(flowId, (string)next["flowId"]!);
        await FinishFlowAsync(client, sse, "s1", (string)next["flowId"]!);
        Assert.DoesNotContain(sse.Seen, e => (string)e["type"]! == "flow.resumed");
    }

    [Fact]
    public async Task Two_messages_that_reach_a_flow_at_rest_together_resume_it_once()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        (_, JsonObject first) = await SendRestingAsync(client, "s1", Request + ", pero antes pregúntame el formato");
        string flowId = (string)first["flowId"]!;
        await sse.WaitAsync("flow.hibernated");

        (HttpStatusCode Status, JsonObject Body)[] posts = await Task.WhenAll(
            SendAsync(client, "s1", "Resumen ejecutivo"), SendAsync(client, "s1", "Y que sea breve"));

        // One of them woke the flow; the other found it in flight and went to its principal through the queue (or, had
        // the flow been closing by then, was refused). Never a second resume, never a second flow.
        (HttpStatusCode Status, JsonObject Body) resumed = Assert.Single(posts, p => (string?)p.Body["delivery"] == "resumed");
        (HttpStatusCode Status, JsonObject Body) other = Assert.Single(posts, p => (string?)p.Body["delivery"] != "resumed");
        Assert.Equal((HttpStatusCode.OK, flowId), (resumed.Status, (string)resumed.Body["flowId"]!));
        Assert.True(
            (other.Status, (string?)other.Body["delivery"], (string?)other.Body["flowId"]) == (HttpStatusCode.OK, "posted", flowId)
            || (other.Status, (string?)other.Body["code"]) == (HttpStatusCode.Conflict, "flow.closing"),
            other.Body.ToJsonString());

        int accepted = posts.Count(p => p.Status == HttpStatusCode.OK);
        for (int i = 0; i < accepted; i++)
        {
            await sse.WaitAsync("user.message");
        }

        List<JsonObject> after = sse.Seen[(Array.IndexOf(Types(sse.Seen), "flow.hibernated") + 1)..];
        Assert.Equal("flow.resumed", (string)after[0]["type"]!);
        Assert.Single(after, e => (string)e["type"]! == "flow.resumed");
        Assert.Single(after, e => (string)e["type"]! == "user.message" && (string)e["delivery"]! == "resumed");
        Assert.All(sse.Seen, e => Assert.Equal(flowId, (string)e["flowId"]!));
        Assert.Single(sse.Seen, e => (string)e["type"]! == "flow.started");
    }

    /// <summary>Starts a simulated flow whose coordinator step has a time limit of its own, in seconds.</summary>
    private static Task<(HttpStatusCode Status, JsonObject Body)> SendLimitedAsync(HttpClient client, string session, string text, int seconds) =>
        PostAsync(client, $"{session}/messages", new JsonObject { ["text"] = text, ["options"] = new JsonObject { ["simulated"] = true, ["coordinatorTimeoutSeconds"] = seconds } });

    private static bool Reads(JsonObject e, string processId) =>
        (string)e["type"]! == "principal.event" && (string)e["event"]!["type"]! == "tool.started" && (string)e["event"]!["name"]! == "read_agent_results"
        && e["event"]!["input"]!["processIds"]!.AsArray().Any(id => (string)id! == processId);

    [Fact]
    public async Task A_coordinator_out_of_time_with_an_agent_working_waits_for_it_and_goes_to_rest_and_a_message_resumes_the_flow()
    {
        // The scripted model takes its time here: the researcher's turns pause 76 times, so with 30 ms a pause it cannot
        // be done within the two seconds its coordinator has, whenever it is launched.
        HttpClient client = await StartAsync(simulatedDelayMs: 30);
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (_, JsonObject started) = await SendLimitedAsync(client, "s1", Request, seconds: 2);
        string flowId = (string)started["flowId"]!;

        // The writer is answered at once: when the time is up nothing waits for the user, there is only work in flight.
        JsonObject question = await sse.WaitAsync(IsUserQuestion);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(client, "s1", question, "cercano")).Status);
        JsonObject hibernated = await sse.WaitAsync("flow.hibernated");

        // The coordinator did not cut the researcher: it waited for it, and then put the flow to rest, not to an end.
        Assert.Equal((flowId, "timeout"), ((string)hibernated["flowId"]!, (string)hibernated["reason"]!));
        Assert.Equal(2, (long)sse.Seen[0]["options"]!["coordinatorTimeoutSeconds"]!);
        Assert.DoesNotContain(sse.Seen, e => (string)e["type"]! == "flow.completed");
        string researcher = (string)sse.Seen.Single(e => (string)e["type"]! == "agent.started" && (string)e["agent"]! == "researcher")["processId"]!;
        string writer = (string)question["processId"]!;
        Assert.Equal(
            new[] { researcher, writer }.Order(),
            sse.Seen.Where(e => (string)e["type"]! == "agent.completed" && (string)e["status"]! == "completed").Select(e => (string)e["processId"]!).Order());

        // What the researcher's completion would have woken the principal for was kept, not run.
        Assert.DoesNotContain(sse.Seen, e => Reads(e, researcher));
        JsonObject state = await StateAsync(client, "s1");
        Assert.Equal((false, true, flowId), ((bool)state["running"]!, (bool)state["hibernated"]!, (string)state["flowId"]!));
        Assert.Equal("stepTimeout", (string)state["snapshot"]!["closeReason"]!);
        Assert.Equal(0, (int)state["snapshot"]!["runningWorkers"]!);
        Assert.All(state["snapshot"]!["processes"]!.AsArray(), p => Assert.Equal("completed", (string)p!["state"]!));
        Assert.Empty(state["snapshot"]!["pendingQuestions"]!.AsArray());
        Assert.Null(state["principalQuestion"]);

        // No question is open, and the next message resumes the flow all the same.
        (HttpStatusCode status, JsonObject second) = await SendAsync(client, "s1", "Sigue");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("resumed", flowId), ((string)second["delivery"]!, (string)second["flowId"]!));
        JsonObject resumed = await sse.WaitAsync("flow.resumed");
        JsonObject message = await sse.WaitAsync("user.message");
        Assert.Equal(("Sigue", "resumed"), ((string)message["text"]!, (string)message["delivery"]!));
        Assert.Null(message["questionId"]);
        Assert.Equal([(long)hibernated["seq"]! + 1, (long)hibernated["seq"]! + 2], [(long)resumed["seq"]!, (long)message["seq"]!]);

        // The principal is told now what it was not told then, reads it and closes: one flow, the same two processes.
        JsonObject completed = await sse.WaitAsync("flow.completed");
        Assert.True((string)completed["reason"]! == "completed", completed.ToJsonString());
        List<JsonObject> after = sse.Seen[(sse.Seen.IndexOf(message) + 1)..];
        Assert.Contains(after, e => Reads(e, researcher));
        Assert.Contains("## Resultado final", Text(after, "principal.event"));
        Assert.DoesNotContain(after, e => (string)e["type"]! is "agent.started" or "flow.hibernated");
        Assert.Single(sse.Seen, e => (string)e["type"]! == "flow.started");
        Assert.Single(sse.Seen, e => (string)e["type"]! == "flow.resumed");
        Assert.All(sse.Seen, e => Assert.Equal(flowId, (string)e["flowId"]!));
        Assert.Equal(Enumerable.Range(1, sse.Seen.Count).Select(i => (long)i), sse.Seen.Select(e => (long)e["seq"]!));
        Assert.Equal([researcher, writer], sse.Seen.Where(e => (string)e["type"]! == "agent.started").Select(e => (string)e["processId"]!).Distinct().Order());
        state = await StateAsync(client, "s1");
        Assert.Equal((false, false), ((bool)state["running"]!, (bool)state["hibernated"]!));
    }

    [Fact]
    public async Task A_coordinator_out_of_time_while_the_flow_only_waits_for_an_answer_puts_it_to_rest_and_says_why()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        await using SseClient other = await SseClient.ConnectAsync(client, "s2");

        (HttpStatusCode invalid, JsonObject error) = await SendLimitedAsync(client, "s1", Request, seconds: -1);
        Assert.Equal((HttpStatusCode.BadRequest, "request.invalid"), (invalid, (string)error["code"]!));

        // Two flows that end up waiting for the writer's answer: one has a second for its coordinator, the other a second of rest.
        (_, JsonObject started) = await SendLimitedAsync(client, "s1", Request, seconds: 1);
        await SendRestingAsync(client, "s2", Request);
        string flowId = (string)started["flowId"]!;
        JsonObject question = await sse.WaitAsync(IsUserQuestion);
        JsonObject hibernated = await sse.WaitAsync("flow.hibernated");

        // Both go to rest the same way, and each says what put it there.
        Assert.Equal((flowId, "timeout"), ((string)hibernated["flowId"]!, (string)hibernated["reason"]!));
        Assert.Equal("idle", (string)(await other.WaitAsync("flow.hibernated"))["reason"]!);
        JsonObject state = await StateAsync(client, "s1");
        Assert.True((bool)state["hibernated"]!);
        Assert.Equal("stepTimeout", (string)state["snapshot"]!["closeReason"]!);
        JsonObject pending = (JsonObject)Assert.Single(state["snapshot"]!["pendingQuestions"]!.AsArray())!;
        Assert.Equal(((string)question["processId"]!, (string)question["questionId"]!), ((string)pending["processId"]!, (string)pending["questionId"]!));
        Assert.Equal("idle", (string)(await StateAsync(client, "s2"))["snapshot"]!["closeReason"]!);

        // It is resumed as any flow at rest: here, by the answer its writer waits for.
        (HttpStatusCode status, JsonObject accepted) = await AnswerAsync(client, "s1", question, "cercano");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((true, "resumed"), ((bool)accepted["accepted"]!, (string)accepted["delivery"]!));
        JsonObject completed = await sse.WaitAsync("flow.completed");
        Assert.True((string)completed["reason"]! == "completed", completed.ToJsonString());
        Assert.Single(sse.Seen, e => (string)e["type"]! == "flow.resumed");
        Assert.Single(sse.Seen, e => (string)e["type"]! == "flow.hibernated");
        Assert.All(sse.Seen, e => Assert.Equal(flowId, (string)e["flowId"]!));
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
