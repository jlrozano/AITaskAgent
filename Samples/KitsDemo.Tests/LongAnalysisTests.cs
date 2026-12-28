using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using KitsDemo.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace KitsDemo.Tests;

/// <summary>A model that answers each request with what <paramref name="next"/> says: a tool call, or a final text.</summary>
internal sealed class ScriptedLlm(Func<LlmRequest, int, (string Tool, string Arguments)?> next) : ILlmService
{
    private int _calls;
    private int _ofAgents;

    /// <summary>Requests of a step that may launch agents (the principal) and of any other one.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>What each request would send: the history after the framework's sliding window.</summary>
    public List<List<Message>> Sent { get; } = [];

    public string Name => "fake-a";

    public AITaskAgent.LLM.Configuration.LlmProviderDescription Describe() => AITaskAgent.LLM.Configuration.LlmProviderDescription.Generic;

    public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        int call;
        lock (Sent)
        {
            Sent.Add(request.Conversation.GetMessagesForRequest(request.SlidingWindowMaxTokens, useSlidingWindow: request.UseSlidingWindow));
            call = (request.Tools ?? []).Any(t => t.Name == "agent_researcher") ? Interlocked.Increment(ref _calls) : Interlocked.Increment(ref _ofAgents);
        }

        // At its tool limit a step asks for a final answer: a model that gets that message writes it.
        bool atLimit = Sent[^1] is [.., { Role: "user" } last] && last.Content!.Contains("You have reached the", StringComparison.Ordinal);
        if (!atLimit && next(request, call) is { } tool)
        {
            yield return new LlmStreamChunk
            {
                Delta = "",
                ToolCallUpdates = [new ToolCallUpdate { Index = 0, ToolCallId = "call-" + Guid.NewGuid().ToString("N")[..8], FunctionName = tool.Tool, FunctionArgumentsUpdate = tool.Arguments }],
            };
            yield return new LlmStreamChunk { Delta = "", IsComplete = true, FinishReason = AITaskAgent.LLM.Constants.FinishReason.ToolCalls, PromptTokens = 4, CompletionTokens = 1 };
            yield break;
        }

        yield return new LlmStreamChunk { Delta = "done" };
        yield return new LlmStreamChunk { Delta = "", IsComplete = true, FinishReason = AITaskAgent.LLM.Constants.FinishReason.Stop, PromptTokens = 3, CompletionTokens = 2 };
    }

    /// <summary>Requests of the steps that cannot launch agents.</summary>
    public int AgentCalls => Volatile.Read(ref _ofAgents);

    public int EstimateTokenCount(string text) => text.Length / 4;

    public int GetMaxContextTokens(string? model = null) => 200_000;
}

/// <summary>
/// What a long analysis of a legacy code base needs of the demo: a high and configurable tool-iteration limit, whole files in
/// one <c>view_file</c> call, and a history that still holds the files read a moment ago.
/// </summary>
[Collection(nameof(FileToolsRoot))]
public sealed class LongAnalysisTests : IAsyncDisposable
{
    private const string Config = """
        { "AITaskAgent": { "LlmProviders": {
            "Providers": { "pa": { "ServiceType": "fake-a", "BaseUrl": "http://a.test" } },
            "Profiles": { "ra": { "Provider": "pa", "Model": "model-a" } },
            "DefaultProfile": "ra" } } }
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kitsdemo-long-" + Guid.NewGuid().ToString("N")[..8]);
    private WebApplication? _app;

    private string Workspace => Path.Combine(_dir, "App_Data", "workspace");

    private async Task<HttpClient> StartAsync(ILlmService? llm = null, params (string Key, string Value)[] settings)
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
                    ["KitsDemo:Agents:SimulatedDelayMs"] = "0",
                });
                b.Configuration.AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value));
            },
            s => s.AddSingleton<ILlmService>(llm ?? new FakeLlm("fake-a", "ok")),
            _dir);
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private async Task<List<JsonObject>> ChatAsync(HttpClient client, JsonObject options)
    {
        JsonObject request = new() { ["type"] = "message", ["text"] = "analyze", ["options"] = options };
        using StringContent body = new(request.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response = await client.PostAsync("/api/chat/sessions/" + Guid.NewGuid().ToString("N") + "/messages", body);
        response.EnsureSuccessStatusCode();
        string sse = await response.Content.ReadAsStringAsync();
        return [.. sse.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(block => (JsonObject)JsonNode.Parse(block.Split('\n').Single(l => l.StartsWith("data: ", StringComparison.Ordinal))[6..])!)];
    }

    /// <summary>A model that never stops asking for a tool (different arguments each time, so it is not taken for a loop).</summary>
    private static ScriptedLlm Endless() => new((request, call) =>
        request.Tools is { Count: > 0 } && call <= 1100 ? ("get_current_time", $$"""{"n": {{call}}}""") : null);

    private async Task<int> ToolCallsOfOneTurnAsync(JsonNode? option, params (string Key, string Value)[] settings)
    {
        HttpClient client = await StartAsync(Endless(), settings);
        JsonObject options = new() { ["tools"] = new JsonArray("get_current_time") };
        if (option is not null)
        {
            options["maxToolIterations"] = option;
        }

        List<JsonObject> events = await ChatAsync(client, options);
        return (int)events[^1]["toolCalls"]!;
    }

    [Theory]
    [InlineData(null, null, 100)]
    [InlineData(null, "7", 7)]
    [InlineData(3, "7", 3)]
    [InlineData(5000, null, 1000)]
    [InlineData(0, null, 1)]
    [InlineData(null, "0", 1)]
    public async Task A_chat_turn_stops_at_the_limit_of_the_turn_or_else_the_configured_one(int? option, string? configured, int expected)
    {
        (string, string)[] settings = configured is null ? [] : [("KitsDemo:Chat:MaxToolIterations", configured)];

        Assert.Equal(expected, await ToolCallsOfOneTurnAsync(option, settings));
    }

    [Theory]
    [InlineData(null, 100)]
    [InlineData("30", 30)]
    public async Task The_chat_panel_learns_the_server_default(string? configured, int expected)
    {
        HttpClient client = await StartAsync(settings: configured is null ? [] : [("KitsDemo:Chat:MaxToolIterations", configured)]);

        JsonNode models = JsonNode.Parse(await client.GetStringAsync("/api/chat/models"))!;

        Assert.Equal(expected, (int)models["maxToolIterations"]!);
    }

    private static Task<JsonObject> SendToAgentsAsync(HttpClient client) => PostAgentsAsync(client, "s1/messages",
        new JsonObject { ["text"] = "analyze", ["options"] = new JsonObject { ["simulated"] = false } });

    private static async Task<JsonObject> PostAgentsAsync(HttpClient client, string path, JsonObject body)
    {
        using StringContent content = new(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response = await client.PostAsync("/api/agents/sessions/" + path, content);
        response.EnsureSuccessStatusCode();
        return (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    [Fact]
    public async Task The_principal_of_the_agents_tab_uses_the_configured_limit()
    {
        ScriptedLlm llm = Endless();
        HttpClient client = await StartAsync(llm, ("KitsDemo:Chat:MaxToolIterations", "20"));
        await using SseClient live = await SseClient.ConnectAsync(client, "s1");

        await SendToAgentsAsync(client);
        await live.WaitAsync("flow.completed");

        Assert.Equal(20, llm.Calls);
    }

    [Fact]
    public async Task A_sub_agent_of_the_agents_tab_uses_the_configured_limit()
    {
        // The principal launches the researcher once and then answers; the researcher never stops until its limit, where the
        // step asks it for a final answer without tools.
        ScriptedLlm llm = new((request, call) => (request.Tools ?? []).Any(t => t.Name == "agent_researcher")
            ? call == 1 ? ("agent_researcher", """{"task": "look"}""") : null
            : request.Tools is { Count: > 0 } && call <= 50 ? ("no_such_tool", $$"""{"n": {{call}}}""") : null);
        HttpClient client = await StartAsync(llm, ("KitsDemo:Chat:MaxToolIterations", "20"));
        await using SseClient live = await SseClient.ConnectAsync(client, "s1");

        await SendToAgentsAsync(client);
        await live.WaitAsync(e => (string)e["type"]! == "agent.completed" && (string)e["agent"]! == "researcher");

        // 20 iterations and the final answer asked for at the limit.
        Assert.Equal(21, llm.AgentCalls);
    }

    private async Task<string> ViewAsync(string file, params (string Key, string Value)[] settings)
    {
        await StartAsync(settings: settings);
        ITool view = _app!.Services.GetRequiredService<ToolCatalog>().Select(["view_file"]).Single();
        return await view.ExecuteAsync(JsonSerializer.Serialize(new { AbsolutePath = file }), new PipelineContext(), "step", NullLogger.Instance);
    }

    private string WriteUnit(string name, int lines, int width)
    {
        Directory.CreateDirectory(Workspace);
        File.WriteAllLines(Path.Combine(Workspace, name), Enumerable.Range(1, lines).Select(i => $"line{i:D5} " + new string('x', width)));
        return name;
    }

    [Fact]
    public async Task View_file_returns_a_whole_file_in_one_call_by_default()
    {
        Directory.CreateDirectory(Workspace);
        await File.WriteAllTextAsync(Path.Combine(Workspace, "Unit1.pas"),
            string.Join("\n", Enumerable.Range(1, 3000).Select(i => "// " + i)) + "\n" + new string('y', 5000) + "\nend.");

        string result = await ViewAsync("Unit1.pas");

        Assert.Contains("Showing lines 1 to 3002", result);
        Assert.Contains(new string('y', 5000), result);
        Assert.Contains("3002: end.", result);
    }

    [Fact]
    public async Task The_view_file_limits_can_be_configured()
    {
        string file = WriteUnit("Unit2.pas", 50, 100);

        string result = await ViewAsync(file, ("KitsDemo:FileTools:MaxViewLines", "10"), ("KitsDemo:FileTools:MaxLineChars", "20"));

        Assert.Contains("Showing lines 1 to 10", result);
        Assert.Contains("[line cut: 110 characters]", result);
    }

    [Fact]
    public async Task Grep_search_shows_whole_lines_by_default()
    {
        Directory.CreateDirectory(Workspace);
        await File.WriteAllTextAsync(Path.Combine(Workspace, "Unit3.pas"), "needle " + new string('y', 5000));
        await StartAsync();
        ITool grep = _app!.Services.GetRequiredService<ToolCatalog>().Select(["grep_search"]).Single();

        string result = await grep.ExecuteAsync("""{"SearchPath": "Unit3.pas", "Query": "needle"}""", new PipelineContext(), "step", NullLogger.Instance);

        Assert.Contains(new string('y', 5000), result);
    }

    [Theory]
    [InlineData(null, null, 500_000)]
    [InlineData("200000", null, 200_000)]
    [InlineData("0", null, null)]
    [InlineData(null, 60_000, 60_000)]
    public async Task The_claude_code_requests_ask_for_whole_tool_results(string? configured, int? ofTheRequest, int? expected)
    {
        await StartAsync(settings: configured is null ? [] : [("KitsDemo:ClaudeCode:MaxResultSizeChars", configured)]);
        var service = Assert.IsType<ClaudeCodeDemoDefaults>(_app!.Services.GetServices<ILlmService>().Single(s => s.Name == "claude-code"));
        LlmRequest request = new() { Conversation = new AITaskAgent.LLM.Conversation.Context.ConversationContext(), Model = "haiku" };
        if (ofTheRequest is not null)
        {
            request.Options["inProcessMaxResultSizeChars"] = ofTheRequest;
        }

        LlmRequest sent = service.With(request);

        Assert.Equal(expected, AITaskAgent.ClaudeCode.ClaudeCodeSettings.From(sent with { Tools = [new ToolDefinition { Name = "t", Description = "t", ParametersJsonSchema = "{}" }] }).InProcessMaxResultSizeChars is > 0 and var size ? size : null);
        Assert.Equal(ofTheRequest is null ? 0 : 1, request.Options.Count); // the step's own request is left as it was
    }

    [Fact]
    public async Task The_files_a_turn_read_stay_in_its_requests()
    {
        // Three files of some 15 000 estimated tokens each, far over the framework's default window of 8192. The window
        // keeps the first read (the head of the history) and the last one whatever their size: the one in between is what drops.
        string[] units = [WriteUnit("A.pas", 1000, 50), WriteUnit("B.pas", 1000, 50), WriteUnit("C.pas", 1000, 50)];
        int step = 0;
        ScriptedLlm llm = new((_, _) => Interlocked.Increment(ref step) is var n && n <= units.Length
            ? ("view_file", JsonSerializer.Serialize(new { AbsolutePath = units[n - 1] }))
            : null);
        HttpClient client = await StartAsync(llm);

        await ChatAsync(client, new JsonObject { ["tools"] = new JsonArray("view_file") });

        List<Message> last = llm.Sent[^1];
        Assert.Equal(3, last.Count(m => m.Role == "tool" && m.Content!.Contains("line01000 ", StringComparison.Ordinal)));
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
