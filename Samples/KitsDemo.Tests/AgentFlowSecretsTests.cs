using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace KitsDemo.Tests;

/// <summary>
/// A model that leaks the keys of the configuration everywhere it can: in its text, in the arguments of its tools, in a
/// question to the user and in the errors it throws. The principal (offered <c>agent_researcher</c>) launches the
/// researcher, then asks the user, then fails; any other agent fails at once.
/// </summary>
internal sealed class LeakyLlm(string name) : ILlmService
{
    private int _principalCalls;

    public string Name => name;

    public AITaskAgent.LLM.Configuration.LlmProviderDescription Describe() => AITaskAgent.LLM.Configuration.LlmProviderDescription.Generic;

    // The framework may try again without streaming (or on the fallback): that call fails too, with the keys.
    public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException($"403 Forbidden: api_key={AgentFlowSecretsTests.KeyB}, retry with {AgentFlowSecretsTests.KeyC}");

    public async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        if (!(request.Tools ?? []).Any(t => t.Name == "agent_researcher"))
        {
            throw new InvalidOperationException($"401 Unauthorized: Bearer {AgentFlowSecretsTests.KeyA} (fallback {AgentFlowSecretsTests.KeyC})");
        }

        switch (Interlocked.Increment(ref _principalCalls))
        {
            case 1:
                // One key whole in a delta, another split across two.
                yield return new LlmStreamChunk { Delta = $"Con {AgentFlowSecretsTests.KeyC} y sk-fake-" };
                yield return new LlmStreamChunk { Delta = "BBBB2222 busco. " };
                yield return Call("agent_researcher", new JsonObject { ["task"] = $"busca con {AgentFlowSecretsTests.KeyA}" });
                yield return Done(AITaskAgent.LLM.Constants.FinishReason.ToolCalls);
                break;
            case 2:
                yield return Call("ask_user", new JsonObject
                {
                    ["question"] = $"¿Uso {AgentFlowSecretsTests.Tavily}?",
                    ["options"] = new JsonArray($"sí, {AgentFlowSecretsTests.KeyB}", "no"),
                });
                yield return Done(AITaskAgent.LLM.Constants.FinishReason.ToolCalls);
                break;
            default:
                throw new InvalidOperationException($"El proveedor dijo: key={AgentFlowSecretsTests.KeyB}");
        }
    }

    private static LlmStreamChunk Call(string tool, JsonObject arguments) => new()
    {
        Delta = "",
        ToolCallUpdates = [new ToolCallUpdate { Index = 0, ToolCallId = "call-" + tool, FunctionName = tool, FunctionArgumentsUpdate = arguments.ToJsonString() }],
    };

    private static LlmStreamChunk Done(AITaskAgent.LLM.Constants.FinishReason reason) => new() { Delta = "", IsComplete = true, FinishReason = reason, PromptTokens = 4, CompletionTokens = 1 };

    public int EstimateTokenCount(string text) => text.Length / 4;

    public int GetMaxContextTokens(string? model = null) => 8192;
}

/// <summary>No key of the configuration reaches the client: not in the events (live or replayed), nor in <c>GET /state</c>. All keys here are fake.</summary>
public sealed class AgentFlowSecretsTests : IAsyncDisposable
{
    internal const string KeyA = "sk-fake-AAAA1111";
    internal const string KeyB = "sk-fake-BBBB2222";
    internal const string KeyC = "sk-fake-CCCC3333";
    internal const string Tavily = "tvly-fake-DDDD4444";

    private static readonly string[] Keys = [KeyA, KeyB, KeyC, Tavily];

    // The flow runs on ra (provider pa, with key A); pb is another provider's key; pc is only ra's fallback.
    private const string Config = $$"""
        {
          "AITaskAgent": { "LlmProviders": {
            "Providers": {
              "pa": { "ServiceType": "fake-a", "BaseUrl": "http://a.test", "ApiKey": "{{KeyA}}" },
              "pb": { "ServiceType": "fake-a", "BaseUrl": "http://b.test", "ApiKey": "{{KeyB}}" },
              "pc": { "ServiceType": "fake-a", "BaseUrl": "http://c.test", "ApiKey": "{{KeyC}}" }
            },
            "Profiles": {
              "ra": { "Provider": "pa", "Model": "model-a", "Fallbacks": [ { "Provider": "pc", "Model": "model-c" } ] },
              "rb": { "Provider": "pb", "Model": "model-b" }
            },
            "DefaultProfile": "ra"
          } }
        }
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kitsdemo-secrets-" + Guid.NewGuid().ToString("N")[..8]);
    private WebApplication? _app;

    private async Task<HttpClient> StartAsync()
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
                    ["TAVILY_API_KEY"] = Tavily,
                    ["KitsDemo:Search:TavilyApiKey"] = "",
                    ["KitsDemo:Search:SearxngUrl"] = "",
                    ["KitsDemo:Agents:SimulatedDelayMs"] = "0",
                });
            },
            s => s.AddSingleton<ILlmService>(new LeakyLlm("fake-a")),
            _dir);
        await _app.StartAsync();
        HttpClient client = _app.GetTestClient();

        // The demo's own texts follow the client's language: these tests pin the Spanish ones.
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("es");
        return client;
    }

    private static async Task<JsonObject> PostAsync(HttpClient client, string path, JsonObject body)
    {
        using StringContent content = new(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response = await client.PostAsync("/api/agents/sessions/" + path, content);
        Assert.True(response.IsSuccessStatusCode, response.StatusCode.ToString());
        return (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private static Task<JsonObject> SendAsync(HttpClient client, string text) =>
        PostAsync(client, "s1/messages", new JsonObject { ["text"] = text, ["options"] = new JsonObject { ["simulated"] = false } });

    private static void NoKey(string text, string where)
    {
        foreach (string key in Keys)
        {
            Assert.False(text.Contains(key, StringComparison.Ordinal), $"{where} leaks {key}: {text}");
        }
    }

    [Fact]
    public async Task No_key_of_any_provider_profile_fallback_or_search_engine_reaches_the_events_or_the_state()
    {
        HttpClient client = await StartAsync();
        await using SseClient live = await SseClient.ConnectAsync(client, "s1");

        // The user pastes one too.
        await SendAsync(client, $"Investiga esto, mi clave es {KeyB}");
        JsonObject question = await live.WaitAsync("principal.question");
        JsonObject failed = await live.WaitAsync(e => (string)e["type"]! == "agent.completed" && (string)e["agent"]! == "researcher");
        Assert.Equal("failed", (string)failed["status"]!);
        Assert.Contains("***", (string)question["question"]!);

        string state = await client.GetStringAsync("/api/agents/sessions/s1/state");
        NoKey(state, "GET /state");
        Assert.Contains("***", state);

        // The answer wakes the principal, which fails with a key in its error.
        await SendAsync(client, $"sí, usa {KeyC}");
        JsonObject completed = await live.WaitAsync("flow.completed");

        // Live, every event is clean: the end of a delta that may start a key is held back until the next one says it is one.
        foreach (JsonObject e in live.Seen)
        {
            NoKey(e.ToJsonString(), "live " + (string)e["type"]!);
        }

        Assert.DoesNotContain(live.Seen, e => e["event"] is JsonObject inner && ((string?)inner["text"])?.Contains("sk-fake-", StringComparison.Ordinal) == true);
        string written = string.Concat(live.Seen.Where(e => (string)e["type"]! == "principal.event" && (string?)e["event"]!["type"] == "text.delta").Select(e => (string)e["event"]!["text"]!));
        Assert.StartsWith("Con *** y *** busco.", written, StringComparison.Ordinal);
        string ends = completed.ToJsonString() + string.Concat(live.Seen.Where(e => (string)e["type"]! is "principal.completed" or "agent.completed").Select(e => e.ToJsonString()));
        Assert.True(ends.Contains("***", StringComparison.Ordinal), ends);

        // Replayed, the joined text is clean too.
        await using SseClient replay = await SseClient.ConnectAsync(client, "s1");
        await replay.WaitAsync("flow.completed");
        Assert.Contains(replay.Seen, e => e["merged"] is not null);
        foreach (JsonObject e in replay.Seen)
        {
            NoKey(e.ToJsonString(), "replayed " + (string)e["type"]!);
        }

        NoKey(await client.GetStringAsync("/api/agents/sessions/s1/state"), "GET /state after the flow");
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
