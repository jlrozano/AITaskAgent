using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.YAML.Configuration;
using AITaskAgent.YAML.Execution;
using AITaskAgent.YAML.Schemas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.CopilotCli.Tests;

/// <summary>Framework host (core + YAML) and helpers shared by the Copilot provider tests.</summary>
internal static class ProbeKit
{
    public const string Llm = "AITaskAgent:LlmProviders";

    public static ServiceProvider Build(IDictionary<string, string?> settings, Action<IServiceCollection>? extra = null)
    {
        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddAITaskAgent();
        services.AddAITaskAgentYaml();
        extra?.Invoke(services);
        ServiceProvider provider = services.BuildServiceProvider();
        provider.UseAITaskAgent();
        return provider;
    }

    public static Task RegisterSchemaAsync(ServiceProvider provider, string name, string json) =>
        provider.GetRequiredService<SchemaRegistry>().AddAsync(name, json);

    public static async Task<IStepResult> RunYamlAsync(ServiceProvider provider, string yaml, object input, CancellationToken ct = default)
    {
        YamlPipeline pipeline = provider.GetRequiredService<YamlPipelineFactory>().CreateFromYaml(yaml);
        PipelineContext context = provider.GetRequiredService<PipelineContextFactory>().NewContext();
        JToken token = input as JToken ?? JToken.FromObject(input);
        return await pipeline.ExecuteAsync(token, context, ct);
    }
}
