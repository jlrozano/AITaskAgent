using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OddAgent.Host;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace OddAgent.Tests;

/// <summary>A manual clock for the conversations' TTL.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>The host in memory (TestServer, no ports) over the harness engine: scripted model, fake dotnet/git.</summary>
internal sealed class HostRig : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _config;
    private readonly Action<IServiceCollection>? _services;

    public HostRig(OddHarness harness, Dictionary<string, string?>? config = null, Action<IServiceCollection>? services = null)
    {
        Harness = harness;
        _config = config ?? [];
        _services = services;
    }

    public OddHarness Harness { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        string settings = Path.Combine(Harness.Root, "odd.settings.json");
        File.WriteAllText(settings, "{}");
        Dictionary<string, string?> values = new()
        {
            ["OddHost:RepoRoot"] = Harness.RepoRoot,
            ["OddHost:DocsRoot"] = Harness.DocsRoot,
            ["OddHost:SettingsFile"] = settings,
            ["OddHost:AllowListFile"] = Path.Combine(Harness.Root, "allow.json")
        };
        foreach ((string key, string? value) in _config)
        {
            values["OddHost:" + key] = value;
        }

        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(values));
        builder.ConfigureTestServices(s =>
        {
            s.RemoveAll<OddRuntime>();
            s.AddSingleton(Harness.Runtime);
            _services?.Invoke(s);
        });
    }
}

/// <summary>A host with its harness, disposed in the right order.</summary>
internal sealed class HostCase : IDisposable
{
    public HostCase(OddScenario scenario, Dictionary<string, string?>? config = null, Action<IServiceCollection>? services = null, Action<OddHarness>? beforeStart = null)
    {
        Harness = new OddHarness(scenario);
        beforeStart?.Invoke(Harness);
        Rig = new HostRig(Harness, config, services);
        Client = Rig.CreateClient();
    }

    public OddHarness Harness { get; }

    public HostRig Rig { get; }

    public HttpClient Client { get; }

    public OddRuntime Runtime => Harness.Runtime;

    public T Service<T>() where T : notnull => Rig.Services.GetRequiredService<T>();

    public async Task<(HttpStatusCode Code, JsonObject Body)> Turn(object body, HttpClient? client = null)
    {
        HttpResponseMessage response = await (client ?? Client).PostAsJsonAsync("/turn", body);
        string text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject());
    }

    public void Dispose()
    {
        Client.Dispose();
        Rig.Dispose();
        Harness.Dispose();
    }
}

internal sealed record SseItem(long? Id, string Event, JsonObject Data);

/// <summary>Tests of the HTTP host (<c>OddAgent.Host</c>): contract, state per conversation, SSE, security, persistence.</summary>
[Collection("OddFakePath")]
public sealed class OddHostTests
{
    private const string AskNode = """{"command":"cargo","args":["--version"],"reason":"ver la versión de cargo"}""";

    private static OddScenario Small() => new() { NeedsFanOut = false };

    private static OddScenario AsksForNode() => new() { NeedsFanOut = false, ToolCalls = [new ScriptedToolCall(OddCall.CoderRed, 1, "run_command", AskNode)] };

    private static OddScenario Decision() => new() { Size = "large", Risk = "high", NeedsDecision = true, Tasks = 3 };

    private static async Task<List<SseItem>> ReadEvents(HttpClient client, string url, Func<List<SseItem>, bool> until, string? lastEventId = null, List<string>? comments = null, int seconds = 20)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(seconds));
        using HttpRequestMessage request = new(HttpMethod.Get, url);
        if (lastEventId is not null)
        {
            request.Headers.Add("Last-Event-ID", lastEventId);
        }

        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using StreamReader reader = new(await response.Content.ReadAsStreamAsync(cts.Token));
        List<SseItem> items = [];
        long? id = null;
        string evt = "message";
        string? data = null;
        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.StartsWith(':'))
            {
                comments?.Add(line);
                if (until(items))
                {
                    break;
                }

                continue;
            }

            if (line.Length == 0)
            {
                if (data is not null)
                {
                    items.Add(new SseItem(id, evt, JsonNode.Parse(data)!.AsObject()));
                    if (until(items))
                    {
                        break;
                    }
                }

                id = null;
                evt = "message";
                data = null;
            }
            else if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                id = long.Parse(line[4..], System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                evt = line[7..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data = line[6..];
            }
        }

        return items;
    }

    private static int Calls(HostCase h, OddCall kind) => h.Harness.Llm.Of(kind).Count;

    private static string Str(JsonObject o, string name) => (string)o[name]!;

    // ── contract: done, readonly, ambiguous ──────────────────────────────────

    [Fact]
    public async Task Health_is_open_and_trivial()
    {
        using HostCase h = new(Small());
        HttpResponseMessage response = await h.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["status"]);
    }

    [Fact]
    public async Task A_change_turn_ends_done_with_the_report_a_new_conversation_and_the_cost()
    {
        using HostCase h = new(Small() with { CostPerCallUsd = 0.01m });
        (HttpStatusCode code, JsonObject body) = await h.Turn(new { message = h.Harness.Scenario.Message });

        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("done", Str(body, "status"));
        Assert.Matches("^[0-9a-f]{32}$", Str(body, "idConversacion"));
        Assert.Null(body["idContexto"]);
        Assert.Contains("Verificado", Str(body, "response"), StringComparison.Ordinal);
        Assert.Equal("done", (string?)body["finalReport"]!["status"]);
        Assert.StartsWith("Risk: none", (string?)body["finalReport"]!["riskLine"], StringComparison.Ordinal);
        Assert.True((decimal)body["costUsd"]! > 0);
        Assert.Equal((decimal)body["costUsd"]!, (decimal)body["turnCostUsd"]!);
        Assert.Equal(1, Calls(h, OddCall.Authorize));
    }

    [Fact]
    public async Task A_readonly_turn_answers_with_the_text()
    {
        using HostCase h = new(Small() with { Intent = "readonly" });
        (_, JsonObject body) = await h.Turn(new { message = "¿cómo funciona el validador?" });

        Assert.Equal("done", Str(body, "status"));
        Assert.Equal(OddScenario.ReadonlyAnswer, Str(body, "response"));
        Assert.Null(body["finalReport"]);
    }

    [Fact]
    public async Task An_ambiguous_turn_asks_and_the_next_turn_of_the_same_conversation_carries_the_workflow_keys()
    {
        using HostCase h = new(Small() with { Intent = "ambiguous", FollowUpIntent = "readonly" });
        (_, JsonObject first) = await h.Turn(new { message = "mejora esto" });

        Assert.Equal("awaiting_user", Str(first, "status"));
        Assert.Equal(OddScenario.AmbiguousQuestion, Str(first, "question"));
        string id = Str(first, "idConversacion");
        Conversation conversation = h.Service<ConversationStore>().Find(id)!;
        Assert.Equal("mejora esto", (string?)conversation.Keys["userMessage"]);
        Assert.DoesNotContain(conversation.Keys.Keys, k => k.StartsWith("__", StringComparison.Ordinal) || k.StartsWith("odd.", StringComparison.Ordinal) || k is "repoRoot" or "docsRoot" or "childEnv" or "CostUsd" or "TokensUsed");

        (HttpStatusCode code, JsonObject second) = await h.Turn(new { idConversacion = id, message = "solo explícamelo" });

        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("done", Str(second, "status"));
        Assert.Equal(id, Str(second, "idConversacion"));
        Assert.Equal(OddScenario.ReadonlyAnswer, Str(second, "response"));
        Assert.Equal(2, Calls(h, OddCall.Authorize));
        // The reply does not replace the request: the original stays, the answer is kept with its question, and a finished turn clears them.
        Assert.Equal("mejora esto", (string?)conversation.Keys["userMessage"]);
        Assert.Empty((Newtonsoft.Json.Linq.JArray)conversation.Keys["userAnswers"]);
        Assert.False(conversation.Keys.ContainsKey("pendingQuestion"));
    }

    [Fact]
    public async Task The_reply_to_an_awaiting_user_turn_reaches_authorize_with_the_original_request_the_question_and_the_answer()
    {
        using HostCase h = new(Small() with { Intent = "ambiguous", FollowUpIntent = "change" });
        (_, JsonObject first) = await h.Turn(new { message = "mejora esto" });
        string id = Str(first, "idConversacion");
        Conversation conversation = h.Service<ConversationStore>().Find(id)!;
        Assert.Equal(OddScenario.AmbiguousQuestion, (string?)conversation.Keys["pendingQuestion"]);
        Assert.Empty((Newtonsoft.Json.Linq.JArray)conversation.Keys["userAnswers"]);

        (_, JsonObject second) = await h.Turn(new { idConversacion = id, message = "modifica el validador de pedidos" });

        Assert.Equal("done", Str(second, "status"));
        string authorize = h.Harness.Llm.Of(OddCall.Authorize)[1].User;
        Assert.Contains("mejora esto", authorize, StringComparison.Ordinal);
        Assert.Contains(OddScenario.AmbiguousQuestion, authorize, StringComparison.Ordinal);
        Assert.Contains("modifica el validador de pedidos", authorize, StringComparison.Ordinal);
        // The planner sees them too, and the task document would still start with the literal original request.
        string plan = h.Harness.Llm.Of(OddCall.Plan)[0].User;
        Assert.Contains("Petición (literal): mejora esto", plan, StringComparison.Ordinal);
        Assert.Contains("modifica el validador de pedidos", plan, StringComparison.Ordinal);
        Assert.Equal("mejora esto", (string?)conversation.Keys["userMessage"]);
        Assert.Empty((Newtonsoft.Json.Linq.JArray)conversation.Keys["userAnswers"]);
        Assert.False(conversation.Keys.ContainsKey("pendingQuestion"));
    }

    [Fact]
    public async Task A_reply_that_is_really_a_new_request_replaces_the_old_one_and_recalls_memory_again()
    {
        using HostCase h = new(Small() with { Intent = "ambiguous", FollowUpIntent = "readonly", FollowUpIsNewRequest = true });
        (_, JsonObject first) = await h.Turn(new { message = "mejora esto" });
        string id = Str(first, "idConversacion");

        (_, JsonObject second) = await h.Turn(new { idConversacion = id, message = "¿cómo funciona el validador?" });

        Assert.Equal("done", Str(second, "status"));
        Assert.Equal(OddScenario.ReadonlyAnswer, Str(second, "response"));
        Assert.Equal(3, Calls(h, OddCall.Recall));
        Assert.DoesNotContain("mejora esto", h.Harness.Llm.Of(OddCall.AnswerReadonly)[0].User, StringComparison.Ordinal);
        Assert.Contains("¿cómo funciona el validador?", h.Harness.Llm.Of(OddCall.AnswerReadonly)[0].User, StringComparison.Ordinal);
        Conversation conversation = h.Service<ConversationStore>().Find(id)!;
        Assert.Equal("¿cómo funciona el validador?", (string?)conversation.Keys["userMessage"]);
        Assert.Empty((Newtonsoft.Json.Linq.JArray)conversation.Keys["userAnswers"]);
    }

    // ── permission ───────────────────────────────────────────────────────────

    private static async Task<string> AskPermission(HostCase h)
    {
        (HttpStatusCode code, JsonObject body) = await h.Turn(new { message = h.Harness.Scenario.Message });
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("awaiting_permission", Str(body, "status"));
        Assert.Equal("cargo", (string?)body["permission"]!["command"]);
        Assert.Equal("--version", (string?)body["permission"]!["args"]![0]);
        Assert.Equal("ver la versión de cargo", (string?)body["permission"]!["reason"]);
        Assert.Contains("cargo --version", Str(body, "response"), StringComparison.Ordinal);
        return Str(body, "idConversacion");
    }

    [Fact]
    public async Task Grant_adds_the_name_to_the_allow_list_and_resumes_with_the_granted_message()
    {
        using HostCase h = new(AsksForNode());
        string id = await AskPermission(h);
        Assert.False(h.Runtime.AllowList.Contains("cargo"));
        int authorize = h.Harness.Llm.Of(OddCall.Authorize).Count;

        (HttpStatusCode code, JsonObject body) = await h.Turn(new { idConversacion = id, permission = new { command = "cargo", grant = true } });

        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("done", Str(body, "status"));
        Assert.True(h.Runtime.AllowList.Contains("cargo"));
        Assert.Contains(OddPermissions.GrantedMessage("cargo"), h.Harness.Llm.Of(OddCall.CoderRed)[1].User, StringComparison.Ordinal);
        Assert.Equal(authorize, Calls(h, OddCall.Authorize)); // a retry, not a new request
        Assert.Null(h.Service<ConversationStore>().Find(id)!.Pending);
    }

    [Fact]
    public async Task Deny_does_not_touch_the_allow_list_and_resumes_with_the_denied_message()
    {
        using HostCase h = new(AsksForNode());
        string id = await AskPermission(h);

        (_, JsonObject body) = await h.Turn(new { idConversacion = id, permission = new { command = "CARGO", grant = false } });

        Assert.Equal("done", Str(body, "status"));
        Assert.False(h.Runtime.AllowList.Contains("cargo"));
        Assert.Contains(OddPermissions.DeniedMessage("CARGO"), h.Harness.Llm.Of(OddCall.CoderRed)[1].User, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_permission_for_another_command_is_a_409_and_the_request_stays_pending()
    {
        using HostCase h = new(AsksForNode());
        string id = await AskPermission(h);

        (HttpStatusCode code, JsonObject body) = await h.Turn(new { idConversacion = id, permission = new { command = "git", grant = true } });

        Assert.Equal(HttpStatusCode.Conflict, code);
        Assert.Equal("permission_mismatch", Str(body, "error"));
        Assert.Equal("cargo", (string?)body["permission"]!["command"]);
        Assert.NotNull(h.Service<ConversationStore>().Find(id)!.Pending);
        Assert.Equal(["dotnet", "git"], h.Runtime.AllowList.Names);
    }

    [Fact]
    public async Task A_blocked_interpreter_is_rejected_and_never_granted()
    {
        using HostCase h = new(AsksForNode());
        string id = await AskPermission(h);

        foreach (string interpreter in new[] { "powershell", "cmd.exe", "bash", "sh" })
        {
            (HttpStatusCode code, JsonObject body) = await h.Turn(new { idConversacion = id, permission = new { command = interpreter, grant = true } });
            Assert.Equal(HttpStatusCode.BadRequest, code);
            Assert.Equal("blocked_command", Str(body, "error"));
        }

        Assert.Equal(["dotnet", "git"], h.Runtime.AllowList.Names);
        Assert.NotNull(h.Service<ConversationStore>().Find(id)!.Pending);
    }

    [Fact]
    public async Task A_plain_message_while_a_permission_is_pending_is_a_409_with_the_request()
    {
        using HostCase h = new(AsksForNode());
        string id = await AskPermission(h);

        (HttpStatusCode code, JsonObject body) = await h.Turn(new { idConversacion = id, message = "sigue" });

        Assert.Equal(HttpStatusCode.Conflict, code);
        Assert.Equal("permission_pending", Str(body, "error"));
        Assert.Equal("cargo", (string?)body["permission"]!["command"]);
    }

    [Fact]
    public async Task A_permission_without_a_pending_request_or_without_a_conversation_is_refused()
    {
        using HostCase h = new(Small());
        (_, JsonObject done) = await h.Turn(new { message = "hola" });

        (HttpStatusCode noPending, JsonObject a) = await h.Turn(new { idConversacion = Str(done, "idConversacion"), permission = new { command = "cargo", grant = true } });
        Assert.Equal(HttpStatusCode.Conflict, noPending);
        Assert.Equal("no_pending_permission", Str(a, "error"));

        (HttpStatusCode noConversation, JsonObject b) = await h.Turn(new { permission = new { command = "cargo", grant = true } });
        Assert.Equal(HttpStatusCode.BadRequest, noConversation);
        Assert.Equal("invalid_request", Str(b, "error"));

        (HttpStatusCode noGrant, _) = await h.Turn(new { idConversacion = Str(done, "idConversacion"), permission = new { command = "cargo" } });
        Assert.Equal(HttpStatusCode.BadRequest, noGrant);
    }

    // ── suspended runs ───────────────────────────────────────────────────────

    [Fact]
    public async Task A_suspended_run_is_a_question_and_resumes_with_its_idContexto()
    {
        using HostCase h = new(Decision());
        (HttpStatusCode code, JsonObject first) = await h.Turn(new { message = h.Harness.Scenario.Message });

        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("suspended", Str(first, "status"));
        Assert.Equal(OddScenario.DecisionQuestion, Str(first, "question"));
        Assert.Equal("Rechazar", (string?)first["options"]![0]!["label"]);
        string contextId = Str(first, "idContexto");
        string id = Str(first, "idConversacion");
        Assert.Equal(0, Calls(h, OddCall.Plan));

        // Unknown, or from another conversation: 404.
        (HttpStatusCode unknown, _) = await h.Turn(new { idContexto = "no-such-context", answer = new { choice = "Rechazar" } });
        Assert.Equal(HttpStatusCode.NotFound, unknown);
        (HttpStatusCode other, _) = await h.Turn(new { idContexto = contextId, idConversacion = new string('a', 32), answer = new { choice = "Rechazar" } });
        Assert.Equal(HttpStatusCode.NotFound, other);

        // An answer the SuspendStep's schema rejects does not fail the run: it suspends again with the same idContexto.
        (_, JsonObject rejected) = await h.Turn(new { idContexto = contextId, answer = new { comment = "sin elección" } });
        Assert.Equal("suspended", Str(rejected, "status"));
        Assert.Equal(contextId, Str(rejected, "idContexto"));
        Assert.False(string.IsNullOrEmpty((string?)rejected["error"]));

        // The right answer finishes the work; finished steps are not repeated.
        (_, JsonObject done) = await h.Turn(new { idContexto = contextId, answer = new { choice = "Rechazar", comment = "" } });
        Assert.Equal("done", Str(done, "status"));
        Assert.Equal(id, Str(done, "idConversacion"));
        Assert.Null(done["idContexto"]);
        Assert.Equal(1, Calls(h, OddCall.Authorize));
        Assert.Equal(1, Calls(h, OddCall.Frame));
        Assert.Equal(1, Calls(h, OddCall.Plan));
        Assert.Equal(3, Calls(h, OddCall.CoderGreen));
        Assert.StartsWith("Risk: item 3", (string?)done["finalReport"]!["riskLine"], StringComparison.Ordinal);

        // Spent: a second resume of the same id is a 404.
        (HttpStatusCode again, _) = await h.Turn(new { idContexto = contextId, answer = new { choice = "Rechazar" } });
        Assert.Equal(HttpStatusCode.NotFound, again);
    }

    [Fact]
    public async Task A_message_alone_answers_a_suspension_as_the_choice()
    {
        using HostCase h = new(Decision());
        (_, JsonObject first) = await h.Turn(new { message = h.Harness.Scenario.Message });

        (_, JsonObject done) = await h.Turn(new { idContexto = Str(first, "idContexto"), message = "Abono" });

        Assert.Equal("done", Str(done, "status"));
        Assert.Equal("Abono", (string?)h.Service<ConversationStore>().Find(Str(done, "idConversacion"))!.Keys["decision"]["choice"]);
    }

    [Fact]
    public async Task A_new_turn_without_idContexto_discards_the_suspended_run()
    {
        using HostCase h = new(Decision() with { FollowUpIntent = "readonly" });
        (_, JsonObject first) = await h.Turn(new { message = h.Harness.Scenario.Message });
        string id = Str(first, "idConversacion");

        (_, JsonObject next) = await h.Turn(new { idConversacion = id, message = "mejor otra cosa" });

        Assert.Equal("done", Str(next, "status"));
        (HttpStatusCode code, _) = await h.Turn(new { idContexto = Str(first, "idContexto"), answer = new { choice = "Rechazar" } });
        Assert.Equal(HttpStatusCode.NotFound, code);
    }

    // ── concurrency, errors ──────────────────────────────────────────────────

    [Fact]
    public async Task A_second_turn_on_a_busy_conversation_is_a_409_but_other_conversations_run_in_parallel()
    {
        using HostCase h = new(Small() with { Intent = "readonly" });
        (_, JsonObject first) = await h.Turn(new { message = "hola" });
        string id = Str(first, "idConversacion");

        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Harness.Llm.BeforeCall = async ct =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        };

        Task<(HttpStatusCode Code, JsonObject Body)> running = h.Turn(new { idConversacion = id, message = "segundo" });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));

        (HttpStatusCode busy, JsonObject body) = await h.Turn(new { idConversacion = id, message = "tercero" });
        Assert.Equal(HttpStatusCode.Conflict, busy);
        Assert.Equal("turn_in_progress", Str(body, "error"));

        Task<(HttpStatusCode Code, JsonObject Body)> parallel = h.Turn(new { message = "otra conversación" });
        release.SetResult();
        (HttpStatusCode a, JsonObject ra) = await running.WaitAsync(TimeSpan.FromSeconds(30));
        (HttpStatusCode b, JsonObject rb) = await parallel.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.OK, a);
        Assert.Equal(HttpStatusCode.OK, b);
        Assert.NotEqual(Str(ra, "idConversacion"), Str(rb, "idConversacion"));

        // Free again afterwards.
        h.Harness.Llm.BeforeCall = null;
        (HttpStatusCode after, _) = await h.Turn(new { idConversacion = id, message = "cuarto" });
        Assert.Equal(HttpStatusCode.OK, after);
    }

    [Fact]
    public async Task Bad_requests_are_400_404_or_413_with_a_code()
    {
        using HostCase h = new(Small(), new() { ["MaxMessageChars"] = "40" });

        (HttpStatusCode empty, JsonObject e1) = await h.Turn(new { message = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, empty);
        Assert.Equal("empty_message", Str(e1, "error"));

        (HttpStatusCode none, _) = await h.Turn(new { });
        Assert.Equal(HttpStatusCode.BadRequest, none);

        (HttpStatusCode tooLong, JsonObject e2) = await h.Turn(new { message = new string('x', 41) });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLong);
        Assert.Equal("message_too_long", Str(e2, "error"));

        (HttpStatusCode unknown, JsonObject e3) = await h.Turn(new { idConversacion = new string('a', 32), message = "hola" });
        Assert.Equal(HttpStatusCode.NotFound, unknown);
        Assert.Equal("conversation_not_found", Str(e3, "error"));

        // A path-like id never reaches the file system: it is simply unknown.
        (HttpStatusCode traversal, _) = await h.Turn(new { idConversacion = "..\\..\\x", message = "hola" });
        Assert.Equal(HttpStatusCode.NotFound, traversal);

        HttpResponseMessage bad = await h.Client.PostAsync("/turn", new StringContent("{ not json", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        HttpResponseMessage noConversation = await h.Client.GetAsync("/events?idConversacion=" + new string('a', 32));
        Assert.Equal(HttpStatusCode.NotFound, noConversation.StatusCode);
        HttpResponseMessage missing = await h.Client.GetAsync("/events");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [Fact]
    public async Task The_client_cannot_choose_the_repository_or_the_commit_policy()
    {
        using HostCase h = new(Small());
        (HttpStatusCode code, JsonObject body) = await h.Turn(new { message = "hola", repoRoot = "C:\\Windows", docsRoot = "C:\\Windows", autoCommit = true });

        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("done", Str(body, "status"));
        Conversation conversation = h.Service<ConversationStore>().Find(Str(body, "idConversacion"))!;
        Assert.DoesNotContain("repoRoot", conversation.Keys.Keys);
        Assert.DoesNotContain(h.Harness.ExecPolicy.Requests, r => r.WorkingDirectory is not null && !r.WorkingDirectory.StartsWith(h.Harness.RepoRoot, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(h.Harness.FakeCalls(), c => c.Tool == "git");
    }

    // ── cost ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_cost_cap_of_a_turn_ends_with_cost_limit_and_the_conversation_cap_blocks_the_next_turn()
    {
        using HostCase h = new(Small() with { CostPerCallUsd = 1m, MaxCostUsd = 2.5m });
        (HttpStatusCode code, JsonObject first) = await h.Turn(new { message = h.Harness.Scenario.Message });

        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("cost_limit", Str(first, "status"));
        Assert.Contains("Cost cap exceeded", Str(first, "error"), StringComparison.Ordinal);
        Assert.True((decimal)first["costUsd"]! >= 3m);
        string id = Str(first, "idConversacion");
        int calls = h.Harness.Llm.Calls.Count;

        // By default the conversation's cap is the settings' cap: it is spent, so the next turn does not even start.
        (_, JsonObject second) = await h.Turn(new { idConversacion = id, message = "otra vez" });
        Assert.Equal("cost_limit", Str(second, "status"));
        Assert.Equal(calls, h.Harness.Llm.Calls.Count);
    }

    [Fact]
    public async Task A_conversation_cap_from_the_host_options_cuts_a_run_even_without_a_turn_cap()
    {
        using HostCase h = new(Small() with { CostPerCallUsd = 1m, MaxCostUsd = 0m }, new() { ["MaxConversationCostUsd"] = "2.5" });
        (_, JsonObject first) = await h.Turn(new { message = h.Harness.Scenario.Message });

        Assert.Equal("cost_limit", Str(first, "status"));
        Assert.Equal(3, h.Harness.Llm.Calls.Count); // recall, authorize, scout: the third pushed it over 2.5
    }

    [Fact]
    public async Task A_negative_conversation_cap_means_none()
    {
        using HostCase h = new(Small() with { CostPerCallUsd = 1m, MaxCostUsd = 0m }, new() { ["MaxConversationCostUsd"] = "-1" });
        (_, JsonObject first) = await h.Turn(new { message = h.Harness.Scenario.Message });
        Assert.Equal("done", Str(first, "status"));
        (_, JsonObject second) = await h.Turn(new { idConversacion = Str(first, "idConversacion"), message = "otra" });
        Assert.Equal("done", Str(second, "status"));
    }

    // ── SSE ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Events_arrive_in_order_with_incremental_ids_and_Last_Event_ID_replays_what_was_missed()
    {
        using HostCase h = new(Small() with { Intent = "readonly" }, new() { ["EventTextMaxChars"] = "30" });
        (_, JsonObject turn) = await h.Turn(new { message = "hola" });
        string url = "/events?idConversacion=" + Str(turn, "idConversacion");

        List<SseItem> all = await ReadEvents(h.Client, url, items => items.Any(i => i.Event == "turn.completed"));

        Assert.Equal("turn.started", all[0].Event);
        Assert.Equal("turn.completed", all[^1].Event);
        Assert.Equal("done", (string?)all[^1].Data["status"]);
        Assert.Equal(Enumerable.Range(1, all.Count).Select(i => (long?)i), all.Select(i => i.Id));
        string[] types = [.. all.Select(i => i.Event)];
        Assert.Contains("pipeline.started", types);
        Assert.Contains("step.started", types);
        Assert.Contains("step.completed", types);
        Assert.Contains("step.routing", types);
        Assert.Contains("llm.response", types);
        Assert.Contains("pipeline.completed", types);

        // Text is cut, and nothing of the engine's secrets travels.
        foreach (SseItem item in all.Where(i => i.Event == "llm.response"))
        {
            Assert.True(((string)item.Data["content"]!).Length <= 31, (string?)item.Data["content"]);
        }

        Assert.DoesNotContain(all, i => i.Data.ToJsonString().Contains("dummy", StringComparison.Ordinal));

        // Resuming after the third event delivers exactly the rest.
        long last = all[2].Id!.Value;
        List<SseItem> rest = await ReadEvents(h.Client, url, items => items.Any(i => i.Event == "turn.completed"), lastEventId: last.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(all.Count - 3, rest.Count);
        Assert.Equal(all[3].Id, rest[0].Id);
        Assert.Equal(all[^1].Id, rest[^1].Id);
    }

    [Fact]
    public async Task A_live_stream_receives_the_events_of_a_turn_that_starts_after_it_connected_and_sends_keep_alives()
    {
        using HostCase h = new(Small() with { Intent = "readonly" }, new() { ["KeepAliveSeconds"] = "1" });
        (_, JsonObject first) = await h.Turn(new { message = "hola" });
        string id = Str(first, "idConversacion");
        string url = "/events?idConversacion=" + id;

        long last = h.Service<ConversationStore>().Find(id)!.Feed.ReadAfter(0).LastId;
        List<string> comments = [];
        Task<List<SseItem>> reading = ReadEvents(h.Client, url, items => items.Count(i => i.Event == "turn.completed") == 1 && comments.Any(c => c.Contains("keep-alive", StringComparison.Ordinal)),
            lastEventId: last.ToString(System.Globalization.CultureInfo.InvariantCulture), comments: comments);

        await Task.Delay(1500); // silence long enough for a keep-alive
        await h.Turn(new { idConversacion = id, message = "otra" });
        List<SseItem> live = await reading;

        Assert.Equal("turn.started", live[0].Event);
        Assert.Equal(last + 1, live[0].Id);
        Assert.Contains(comments, c => c.Contains("keep-alive", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tool_events_carry_the_tool_name_and_no_arguments()
    {
        using HostCase h = new(AsksForNode());
        (_, JsonObject turn) = await h.Turn(new { message = h.Harness.Scenario.Message });
        List<SseItem> all = await ReadEvents(h.Client, "/events?idConversacion=" + Str(turn, "idConversacion"), items => items.Any(i => i.Event == "turn.completed"));

        SseItem started = Assert.Single(all, i => i.Event == "tool.started");
        Assert.Equal("run_command", (string?)started.Data["toolName"]);
        Assert.DoesNotContain(all, i => i.Event.StartsWith("tool.", StringComparison.Ordinal) && i.Data.ToJsonString().Contains("--version", StringComparison.Ordinal) && !i.Data.ContainsKey("display"));
        Assert.All(all.Where(i => i.Event == "tool.started"), i => Assert.False(i.Data.ContainsKey("additionalData")));
    }

    [Fact]
    public void The_feed_is_bounded_reports_gaps_and_treats_a_future_cursor_as_a_restart()
    {
        EventFeed feed = new(3);
        for (int i = 1; i <= 5; i++)
        {
            feed.Append("t", new JsonObject { ["n"] = i });
        }

        FeedRead all = feed.ReadAfter(0);
        Assert.Equal([3L, 4, 5], all.Events.Select(e => e.Id));
        Assert.True(all.Gap);
        Assert.False(feed.ReadAfter(3).Gap);
        Assert.Equal([5L], feed.ReadAfter(4).Events.Select(e => e.Id));
        Assert.Equal([3L, 4, 5], feed.ReadAfter(99).Events.Select(e => e.Id)); // a cursor from before a restart

        Task signal = feed.ReadAfter(5).Signal;
        Assert.False(signal.IsCompleted);
        feed.Append("t", []);
        Assert.True(signal.IsCompleted);
        feed.Complete();
        Assert.True(feed.ReadAfter(6).Completed);
        Assert.Equal(0, feed.Append("t", []));
    }

    [Fact]
    public void The_redactor_removes_secrets_and_cuts_text()
    {
        SecretRedactor redactor = new(["sk-very-secret-key", "short", null]);

        Assert.Equal("clave *** fin", redactor.Redact("clave sk-very-secret-key fin"));
        Assert.Equal("short", redactor.Redact("short")); // too short to be treated as a secret
        Assert.Equal("abcde…", redactor.Clip("abcdefghij", 5));
        Assert.Equal("***…", redactor.Clip("sk-very-secret-keyXXXXXXXX", 3));
        Assert.Null(redactor.Redact(null));
    }

    // ── security ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task With_a_host_key_turn_and_events_need_it_as_X_Api_Key_or_Bearer_and_the_key_never_comes_back()
    {
        const string key = "host-key-0123456789";
        using HostCase h = new(Small(), new() { ["HostApiKey"] = key });

        (HttpStatusCode none, JsonObject body) = await h.Turn(new { message = "hola" });
        Assert.Equal(HttpStatusCode.Unauthorized, none);
        Assert.Equal("unauthorized", Str(body, "error"));
        Assert.DoesNotContain(key, body.ToJsonString(), StringComparison.Ordinal);

        using HttpClient wrong = h.Rig.CreateClient();
        wrong.DefaultRequestHeaders.Add("X-Api-Key", key + "x");
        (HttpStatusCode bad, JsonObject badBody) = await h.Turn(new { message = "hola" }, wrong);
        Assert.Equal(HttpStatusCode.Unauthorized, bad);
        Assert.DoesNotContain(key, badBody.ToJsonString(), StringComparison.Ordinal);

        using HttpClient viaHeader = h.Rig.CreateClient();
        viaHeader.DefaultRequestHeaders.Add("X-Api-Key", key);
        (HttpStatusCode ok1, JsonObject done) = await h.Turn(new { message = "hola" }, viaHeader);
        Assert.Equal(HttpStatusCode.OK, ok1);

        using HttpClient viaBearer = h.Rig.CreateClient();
        viaBearer.DefaultRequestHeaders.Authorization = new("Bearer", key);
        (HttpStatusCode ok2, _) = await h.Turn(new { message = "hola" }, viaBearer);
        Assert.Equal(HttpStatusCode.OK, ok2);

        string url = "/events?idConversacion=" + Str(done, "idConversacion");
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync(url)).StatusCode);
        List<SseItem> events = await ReadEvents(viaHeader, url, items => items.Any(i => i.Event == "turn.completed"));
        Assert.DoesNotContain(events, i => i.Data.ToJsonString().Contains(key, StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.OK, (await h.Client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public void The_configuration_is_validated_with_every_problem_listed()
    {
        string root = Path.Combine(Path.GetTempPath(), "odd-host-cfg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        string repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(repo);
        try
        {
            IConfiguration none = new ConfigurationBuilder().Build();
            OddConfigurationException e1 = Assert.Throws<OddConfigurationException>(() => HostConfig.Resolve(new OddHostOptions(), none, root));
            Assert.Contains("RepoRoot is required", e1.Message, StringComparison.Ordinal);
            Assert.Contains("odd.settings.json", e1.Message, StringComparison.Ordinal);

            OddConfigurationException e2 = Assert.Throws<OddConfigurationException>(() => HostConfig.Resolve(
                new OddHostOptions { RepoRoot = Path.Combine(root, "nope"), MaxConversations = 0 }, none, root));
            Assert.Contains("is not an existing folder", e2.Message, StringComparison.Ordinal);
            Assert.Contains("MaxConversations must be greater than 0", e2.Message, StringComparison.Ordinal);

            File.WriteAllText(Path.Combine(root, "odd.settings.json"), "{}");
            ResolvedHostOptions ok = HostConfig.Resolve(new OddHostOptions { RepoRoot = repo }, none, root);
            Assert.Equal(Path.GetFullPath(repo), ok.RepoRoot);
            Assert.Equal(Path.Combine(Path.GetFullPath(repo), "docs"), ok.DocsRoot);
            Assert.Equal(Path.Combine(root, "odd.allowlist.json"), ok.AllowListFile);
            Assert.Null(ok.HostApiKey);
            Assert.Null(ok.PersistenceDir);

            // Beyond loopback only with a key.
            IConfiguration wide = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = "http://0.0.0.0:5200;http://127.0.0.1:5201" }).Build();
            OddConfigurationException e3 = Assert.Throws<OddConfigurationException>(() => HostConfig.Resolve(new OddHostOptions { RepoRoot = repo }, wide, root));
            Assert.Contains("0.0.0.0", e3.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("127.0.0.1:5201", e3.Message, StringComparison.Ordinal);
            Assert.NotNull(HostConfig.Resolve(new OddHostOptions { RepoRoot = repo, HostApiKey = "a-key-0123456789abcdef" }, wide, root).HostApiKey);

            // The shipped appsettings.json listens on loopback.
            IConfiguration shipped = new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build();
            Assert.All(HostConfig.ListeningUrls(shipped), url => Assert.True(HostConfig.IsLoopbackUrl(url), url));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("http://127.0.0.1:5200", true)]
    [InlineData("http://localhost:5200", true)]
    [InlineData("http://[::1]:5200", true)]
    [InlineData("http://0.0.0.0:5200", false)]
    [InlineData("http://*:5200", false)]
    [InlineData("http://+:5200", false)]
    [InlineData("http://192.168.1.5:5200", false)]
    [InlineData("https://example.com", false)]
    public void Loopback_detection(string url, bool expected) => Assert.Equal(expected, HostConfig.IsLoopbackUrl(url));

    [Fact]
    public void Environment_variables_with_the_prefix_become_keys_of_the_section()
    {
        Dictionary<string, string?> map = HostConfig.EnvironmentOverrides(new Dictionary<string, string?>
        {
            ["ODD_HOST_RepoRoot"] = "C:\\repo",
            ["odd_host_HostApiKey"] = "k",
            ["ODD_HOST_Nested__Key"] = "v",
            ["OTHER"] = "x",
            ["ODD_HOST_"] = "empty-name"
        });

        Assert.Equal("C:\\repo", map["OddHost:RepoRoot"]);
        Assert.Equal("k", map["OddHost:HostApiKey"]);
        Assert.Equal("v", map["OddHost:Nested:Key"]);
        Assert.Equal(3, map.Count);
    }

    // ── conversations: TTL and cap ───────────────────────────────────────────

    [Fact]
    public async Task Idle_conversations_expire_and_the_number_of_conversations_is_bounded()
    {
        ManualClock clock = new(new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));
        using HostCase h = new(Small(), new() { ["MaxConversations"] = "2", ["ConversationTtlMinutes"] = "60" }, s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(clock);
        });

        (_, JsonObject a) = await h.Turn(new { message = "uno" });
        clock.Advance(TimeSpan.FromMinutes(30));
        (_, JsonObject b) = await h.Turn(new { message = "dos" });
        (HttpStatusCode full, JsonObject error) = await h.Turn(new { message = "tres" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, full);
        Assert.Equal("too_many_conversations", Str(error, "error"));

        // Only the first one is older than the TTL.
        clock.Advance(TimeSpan.FromMinutes(40));
        ConversationStore store = h.Service<ConversationStore>();
        Assert.Equal(1, store.Purge());
        Assert.Null(store.Find(Str(a, "idConversacion")));
        Assert.NotNull(store.Find(Str(b, "idConversacion")));

        (HttpStatusCode gone, _) = await h.Turn(new { idConversacion = Str(a, "idConversacion"), message = "hola" });
        Assert.Equal(HttpStatusCode.NotFound, gone);
        (HttpStatusCode created, _) = await h.Turn(new { message = "tres" });
        Assert.Equal(HttpStatusCode.OK, created);
    }

    // ── persistence ──────────────────────────────────────────────────────────

    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "odd-host-state-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task A_conversation_survives_a_restart_when_a_folder_is_configured()
    {
        string dir = TempDir();
        try
        {
            string id;
            using (HostCase first = new(Small() with { Intent = "ambiguous" }, new() { ["PersistenceDir"] = dir }))
            {
                (_, JsonObject turn) = await first.Turn(new { message = "mejora esto" });
                Assert.Equal("awaiting_user", Str(turn, "status"));
                id = Str(turn, "idConversacion");
            }

            using HostCase second = new(Small() with { Intent = "readonly" }, new() { ["PersistenceDir"] = dir });
            Conversation restored = second.Service<ConversationStore>().Find(id)!;
            Assert.Equal("mejora esto", (string?)restored.Keys["userMessage"]);
            Assert.Equal(1, restored.Turns);

            (HttpStatusCode code, JsonObject done) = await second.Turn(new { idConversacion = id, message = "explícamelo" });
            Assert.Equal(HttpStatusCode.OK, code);
            Assert.Equal("done", Str(done, "status"));
            Assert.Equal(id, Str(done, "idConversacion"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_pending_permission_survives_a_restart()
    {
        string dir = TempDir();
        try
        {
            string id;
            using (HostCase first = new(AsksForNode(), new() { ["PersistenceDir"] = dir }))
            {
                id = await AskPermission(first);
            }

            using HostCase second = new(Small(), new() { ["PersistenceDir"] = dir });
            (HttpStatusCode plain, JsonObject pending) = await second.Turn(new { idConversacion = id, message = "sigue" });
            Assert.Equal(HttpStatusCode.Conflict, plain);
            Assert.Equal("cargo", (string?)pending["permission"]!["command"]);

            (HttpStatusCode mismatch, _) = await second.Turn(new { idConversacion = id, permission = new { command = "git", grant = true } });
            Assert.Equal(HttpStatusCode.Conflict, mismatch);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_suspended_run_is_resumed_by_a_restarted_host_from_its_stored_context_and_no_live_object_or_secret_is_written()
    {
        string dir = TempDir();
        try
        {
            string contextId;
            string id;
            using (HostCase first = new(Decision(), new() { ["PersistenceDir"] = dir, ["HostApiKey"] = "host-key-0123456789" }))
            {
                using HttpClient client = first.Rig.CreateClient();
                client.DefaultRequestHeaders.Add("X-Api-Key", "host-key-0123456789");
                (_, JsonObject turn) = await first.Turn(new { message = first.Harness.Scenario.Message }, client);
                Assert.Equal("suspended", Str(turn, "status"));
                contextId = Str(turn, "idContexto");
                id = Str(turn, "idConversacion");
            }

            Assert.True(File.Exists(Path.Combine(dir, id + ".context.json")));
            string stored = File.ReadAllText(Path.Combine(dir, id + ".context.json")) + File.ReadAllText(Path.Combine(dir, id + ".json"));
            Assert.DoesNotContain("host-key-0123456789", stored, StringComparison.Ordinal);
            Assert.DoesNotContain("dummy", stored, StringComparison.Ordinal);
            Assert.DoesNotContain(OddContextKeys.AllowList, stored, StringComparison.Ordinal);
            Assert.DoesNotContain(OddContextKeys.TurnState, stored, StringComparison.Ordinal);

            using HostCase second = new(Decision(), new() { ["PersistenceDir"] = dir });
            (HttpStatusCode code, JsonObject done) = await second.Turn(new { idContexto = contextId, answer = new { choice = "Rechazar", comment = "" } });

            Assert.Equal(HttpStatusCode.OK, code);
            Assert.True("done" == Str(done, "status"), done.ToJsonString());
            Assert.Equal(id, Str(done, "idConversacion"));

            // Steps finished before the restart were not run again: the new process's model never classified, framed or planned from scratch.
            Assert.Equal(0, Calls(second, OddCall.Authorize));
            Assert.Equal(0, Calls(second, OddCall.Frame));
            Assert.Equal(3, Calls(second, OddCall.CoderGreen));
            Assert.False(File.Exists(Path.Combine(dir, id + ".context.json")));

            (HttpStatusCode again, _) = await second.Turn(new { idContexto = contextId, answer = new { choice = "Rechazar" } });
            Assert.Equal(HttpStatusCode.NotFound, again);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Expired_conversations_lose_their_files()
    {
        string dir = TempDir();
        try
        {
            ManualClock clock = new(new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));
            using HostCase h = new(Decision(), new() { ["PersistenceDir"] = dir, ["ConversationTtlMinutes"] = "60" }, s =>
            {
                s.RemoveAll<TimeProvider>();
                s.AddSingleton<TimeProvider>(clock);
            });
            (_, JsonObject turn) = await h.Turn(new { message = h.Harness.Scenario.Message });
            string id = Str(turn, "idConversacion");
            Assert.True(File.Exists(Path.Combine(dir, id + ".json")));
            Assert.True(File.Exists(Path.Combine(dir, id + ".context.json")));

            clock.Advance(TimeSpan.FromMinutes(61));
            Assert.Equal(1, h.Service<ConversationStore>().Purge());

            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
