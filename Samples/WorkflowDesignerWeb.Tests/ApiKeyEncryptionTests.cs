using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// End to end over HTTP: an API key PUT in clear is stored in the package as <c>enc:v1:</c>, read back as <c>********</c>, and reaches
/// the provider (an LLM double that records the <c>ApiKey</c> it receives) only in memory, during a run.
/// </summary>
public sealed class ApiKeyEncryptionTests : IDisposable
{
    private const string Secret = "sk-web-e2e-0123456789-SECRET";

    private static readonly AesGcmSecretProtector TestProtector = new([.. Enumerable.Range(7, 32).Select(i => (byte)i)]);

    private readonly WebTestFactory _base = new();
    private readonly WebApplicationFactoryWithLogs _factory;
    private readonly HttpClient _client;
    private readonly RecordingLlm _llm = new();

    public ApiKeyEncryptionTests()
    {
        _factory = new WebApplicationFactoryWithLogs(_base, TestProtector);
        _client = _factory.Factory.CreateClient();
        var options = _factory.Factory.Services.GetRequiredService<WorkflowDesignerOptions>();
        options.ConfigureEngineServices = services =>
        {
            services.AddSingleton<ILlmService>(_llm);
            services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(_factory.Logs));
        };
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Factory.Dispose();
        _base.Dispose();
    }

    private static string Environment(string apiKey, string provider = "p") => new JsonObject
    {
        ["Providers"] = new JsonObject
        {
            [provider] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:1", ["ApiKey"] = apiKey },
            ["vars"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:2", ["ApiKey"] = "${SOME_VARIABLE}" }
        },
        ["Profiles"] = new JsonObject { ["default"] = new JsonObject { ["Provider"] = provider, ["Model"] = "m" } },
        ["DefaultProfile"] = "default"
    }.ToJsonString();

    private const string GreetDocument = """
        { "name": "greet", "steps": [
          { "id": "greet", "type": "LlmStep", "properties": { "userPrompt": "Say hi to {{input.name}}", "useConversationHistory": false } } ] }
        """;

    private const string GreetYaml = """
        name: greet
        steps:
          - id: greet
            type: LlmStep
            userPrompt: Say hi to {{input.name}}
            useConversationHistory: false
        """;

    private string ZipConfig(string name)
        => PackageArchive.Read(Pkg.ZipPath(_base.Workspace, name)).TryGetText("config.json")!;

    private string StoredKey(string name, string provider = "p")
        => JsonNode.Parse(ZipConfig(name))!["Providers"]![provider]!["ApiKey"]!.GetValue<string>();

    /// <summary>A package on disk with that configuration (as if copied from another machine or written by hand), opened.</summary>
    private async Task<string> HandMadeAsync(string name, string config)
    {
        var id = Pkg.WriteZip(_base.Workspace, name, GreetYaml, config);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/open", null)).StatusCode);
        return id;
    }

    [Fact]
    public async Task Put_encrypts_get_masks_and_a_run_uses_the_key_in_memory_only()
    {
        var id = await Pkg.CreateOpenAsync(_client, "enc-flow");
        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config", Environment(Secret)));
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/save", null)).StatusCode);

        Assert.DoesNotContain(Secret, ZipConfig("enc-flow"));
        var stored = StoredKey("enc-flow");
        Assert.StartsWith(ApiKeySecrets.Prefix, stored);
        Assert.Equal(Secret, ApiKeySecrets.Decrypt(TestProtector, "p", stored));

        var get = await (await _client.GetAsync($"/api/packages/{id}/config")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(Secret, get);
        Assert.DoesNotContain("enc:", get);
        var read = JsonNode.Parse(get)!;
        Assert.Equal("********", read["Providers"]!["p"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("${SOME_VARIABLE}", read["Providers"]!["vars"]!["ApiKey"]!.GetValue<string>());

        // The GET body sent back unchanged keeps the encrypted value.
        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config", get));
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/save", null)).StatusCode);
        Assert.Equal(stored, StoredKey("enc-flow"));

        var validation = await (await _client.PostJsonAsync($"/api/packages/{id}/validate", $$"""{ "document": {{GreetDocument}} }""")).Content.ReadAsStringAsync();
        Assert.True(JsonNode.Parse(validation)!["ok"]!.GetValue<bool>(), validation);

        var runId = await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "document": {{GreetDocument}}, "input": { "name": "Ana" } }""");
        var run = await Http.WaitRunAsync(_client, runId);
        Assert.Equal("completed", run["status"]!.GetValue<string>());
        Assert.Equal(Secret, Assert.Single(_llm.ApiKeys));

        var events = await Sse.ReadAllAsync(_client, runId);
        Assert.Contains(events, e => e.Type == "llm.response");
        var everything = string.Join("\n", events.Select(e => e.Data.ToJsonString())) + run.ToJsonString() + validation + _factory.Logs.Text;
        AssertClean(everything, stored);
    }

    [Fact]
    public async Task A_renamed_provider_with_the_mask_is_422_and_nothing_is_written()
    {
        var id = await Pkg.CreateOpenAsync(_client, "enc-renamed");
        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config", Environment(Secret)));
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/save", null)).StatusCode);
        var beforeZip = File.ReadAllBytes(Pkg.ZipPath(_base.Workspace, "enc-renamed"));

        var response = await _client.PutJsonAsync($"/api/packages/{id}/config", Environment("********", provider: "renamed"));

        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("renamed", body);
        Assert.Contains("enter its key again", body);
        // Nothing changed in the working copy: saving writes nothing.
        var save = await (await _client.PostAsync($"/api/packages/{id}/save", null)).ReadJsonAsync();
        Assert.False(save!["changed"]!.GetValue<bool>());
        Assert.Equal(beforeZip, File.ReadAllBytes(Pkg.ZipPath(_base.Workspace, "enc-renamed")));
        AssertClean(body, StoredKey("enc-renamed"));
    }

    [Fact]
    public async Task A_key_that_does_not_decrypt_is_a_clear_422_on_run_and_an_error_on_validation()
    {
        var foreign = ApiKeySecrets.Encrypt(new AesGcmSecretProtector([.. Enumerable.Range(200, 32).Select(i => (byte)i)]), Secret);
        var id = await Pkg.CreateOpenAsync(_client, "enc-foreign-put");
        var put = await _client.PutJsonAsync($"/api/packages/{id}/config", Environment(foreign));
        Assert.Equal((HttpStatusCode)422, put.StatusCode);
        AssertClean(await put.Content.ReadAsStringAsync(), foreign);

        // Put there by hand (copied from another machine): GET still masks it, run and validation explain.
        var copied = await HandMadeAsync("enc-foreign", Environment(foreign));
        var get = await (await _client.GetAsync($"/api/packages/{copied}/config")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("enc:", get);

        var run = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{copied}}", "document": {{GreetDocument}}, "input": {} }""");
        Assert.Equal((HttpStatusCode)422, run.StatusCode);
        var runBody = await run.Content.ReadAsStringAsync();
        Assert.Contains("Cannot decrypt the API key of provider 'p'", runBody);
        AssertClean(runBody, foreign);

        var validation = await (await _client.PostJsonAsync($"/api/packages/{copied}/validate", $$"""{ "document": {{GreetDocument}} }""")).Content.ReadAsStringAsync();
        Assert.False(JsonNode.Parse(validation)!["ok"]!.GetValue<bool>());
        Assert.Contains("Cannot decrypt", validation);
        AssertClean(validation + _factory.Logs.Text, foreign);
        Assert.Empty(_llm.ApiKeys);
    }

    [Fact]
    public async Task A_key_written_in_clear_by_hand_is_used_and_encrypted_on_the_next_save()
    {
        var id = await HandMadeAsync("enc-clear", Environment(Secret));

        var get = await (await _client.GetAsync($"/api/packages/{id}/config")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(Secret, get);

        var runId = await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "document": {{GreetDocument}}, "input": { "name": "Ana" } }""");
        Assert.Equal("completed", (await Http.WaitRunAsync(_client, runId))["status"]!.GetValue<string>());
        Assert.Equal(Secret, Assert.Single(_llm.ApiKeys));

        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config", get));
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/save", null)).StatusCode);
        Assert.DoesNotContain(Secret, ZipConfig("enc-clear"));
        Assert.Equal(Secret, ApiKeySecrets.Decrypt(TestProtector, "p", StoredKey("enc-clear")));
    }

    private static void AssertClean(string text, string encrypted)
    {
        Assert.DoesNotContain(Secret, text);
        Assert.DoesNotContain(encrypted, text);
        Assert.DoesNotContain(encrypted[ApiKeySecrets.Prefix.Length..][..16], text);
    }
}

/// <summary>A factory over <see cref="WebTestFactory"/> with a fixed protector and every log line captured.</summary>
internal sealed class WebApplicationFactoryWithLogs
{
    public WebApplicationFactoryWithLogs(WebTestFactory factory, ISecretProtector protector)
    {
        Factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services => services.AddSingleton(protector));
            builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
        });
    }

    public Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory { get; }

    public CapturingLoggerProvider Logs { get; } = new();
}

/// <summary>LLM double for <c>ServiceType: scripted</c>: answers "hello" and records the <c>ApiKey</c> of each call.</summary>
internal sealed class RecordingLlm : ILlmService
{
    public ConcurrentQueue<string?> ApiKeys { get; } = new();

    public string Name => "scripted";

    public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        ApiKeys.Enqueue(request.ApiKey);
        return Task.FromResult(LlmResult.Success([new LlmResponse { Content = "hello", FinishReason = FinishReason.Stop }]));
    }

    public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public int EstimateTokenCount(string text) => text.Length / 4;

    public int GetMaxContextTokens(string? model = null) => 8192;
}

/// <summary>Every log line written through it, with structured values and exceptions, as text.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _lines = new();

    public string Text => string.Join(System.Environment.NewLine, _lines);

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _lines);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            lines.Enqueue($"scope {category}: {state}");
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = $"{logLevel} {category}: {formatter(state, exception)}";
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                line += string.Concat(values.Select(kv => $" [{kv.Key}={kv.Value}]"));
            }

            lines.Enqueue(exception != null ? line + " " + exception : line);
        }
    }
}
