using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AITaskAgent.LLM.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AITaskAgent.LLM.AspNetCore.Tests;

/// <summary>A server with the llm-config endpoints, a temporary appsettings file and a templates folder.</summary>
public sealed class TestHostKit : IAsyncDisposable
{
    public const string Initial = """
        {
          "Logging": { "Level": "Information" },
          "AITaskAgent": {
            "LlmProviders": {
              "Providers": {
                "Main": { "ServiceType": "fake-key", "BaseUrl": "http://main.test", "ApiKey": "sk-real-main" },
                "FromEnv": { "ServiceType": "fake-key", "BaseUrl": "http://env.test", "ApiKey": "${LLM_TEST_KEY}" },
                "Cli": { "ServiceType": "fake-cli", "Inference": { "Options": { "Token": "tok-real", "Effort": "high" } } }
              },
              "Profiles": {
                "default": { "Provider": "Main", "Model": "m-small" },
                "cli": { "Provider": "Cli", "Model": "c1", "Inference": { "Options": { "Token": "role-tok" } } }
              },
              "DefaultProfile": "default",
              "Custom": { "keep": true }
            }
          }
        }
        """;

    private readonly WebApplication _app;

    private TestHostKit(WebApplication app, string dir, FakeKeyService key)
    {
        _app = app;
        Dir = dir;
        Key = key;
        Client = app.GetTestClient();
    }

    public string Dir { get; }

    public string ConfigFile => Path.Combine(Dir, "appsettings.json");

    public string TemplatesDir => Path.Combine(Dir, "templates");

    public FakeKeyService Key { get; }

    public HttpClient Client { get; }

    public static async Task<TestHostKit> StartAsync(
        string? initial = Initial,
        bool templates = true,
        Action<IServiceCollection>? services = null,
        Action<LlmConfigOptions>? options = null,
        Func<TestHostKit, string>? prefix = null)
    {
        string dir = Path.Combine(Path.GetTempPath(), "llmcfg-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "appsettings.json");
        if (initial != null)
        {
            await File.WriteAllTextAsync(file, initial);
        }

        FakeKeyService key = new();
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test", ContentRootPath = dir });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<ILlmService>(key);
        builder.Services.AddSingleton<ILlmService>(new FakeKeyService("FAKE-KEY")); // same name, other case: must collapse
        builder.Services.AddSingleton<ILlmService>(new FakeCliService());
        builder.Services.AddSingleton<ILlmService>(new FakeGenericService());
        services?.Invoke(builder.Services);
        builder.Services.AddLlmConfigEndpoints(o =>
        {
            o.EnvironmentFile = file;
            o.TemplatesFolder = templates ? Path.Combine(dir, "templates") : null;
            options?.Invoke(o);
        });

        WebApplication app = builder.Build();
        app.MapLlmConfigEndpoints();
        await app.StartAsync();
        return new TestHostKit(app, dir, key);
    }

    public async Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> SendAsync(HttpMethod method, string url, string? json = null, string? ifMatch = null)
    {
        using HttpRequestMessage request = new(method, "/api/llm-config" + url);
        if (json != null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        if (ifMatch != null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        HttpResponseMessage response = await Client.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text), response);
    }

    public Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> GetAsync(string url) => SendAsync(HttpMethod.Get, url);

    public Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> PutAsync(string url, JsonNode body, string? ifMatch = null)
        => SendAsync(HttpMethod.Put, url, body.ToJsonString(), ifMatch);

    public Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> PostAsync(string url, JsonNode body)
        => SendAsync(HttpMethod.Post, url, body.ToJsonString());

    /// <summary>The stored section, straight from the file.</summary>
    public JsonObject StoredSection() => (JsonObject)JsonNode.Parse(File.ReadAllText(ConfigFile))!["AITaskAgent"]!["LlmProviders"]!;

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    public static string EtagOf(HttpResponseMessage response) => response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("no ETag");
}
