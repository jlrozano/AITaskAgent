using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Support;
using NJsonSchema;

namespace AITaskAgent.LLM.AspNetCore.Tests;

public abstract class FakeServiceBase(string name) : ILlmService
{
    public string Name { get; } = name;

    public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public int EstimateTokenCount(string text) => text.Length / 4;

    public int GetMaxContextTokens(string? model = null) => 1000;

    public virtual LlmProviderDescription Describe() => LlmProviderDescription.Generic;
}

/// <summary>An API-key service: BaseUrl and ApiKey required, models listable, any model accepted.</summary>
public sealed class FakeKeyService(string name = "fake-key") : FakeServiceBase(name), ILlmService
{
    public LlmModelListRequest? LastRequest { get; private set; }

    public override LlmProviderDescription Describe() => new(
        LlmProviderSchema.Create("fake key service")
            .WithTitle("Fake key")
            .AddBaseUrl("Base URL.")
            .AddApiKey("API key.", required: true)
            .AddInference("MaxTokens"),
        CanListModels: true,
        AllowsCustomModel: true);

    public Task<LlmModelList> ListModelsAsync(LlmModelListRequest request, CancellationToken cancellationToken = default)
    {
        LastRequest = request;
        if (request.BaseUrl?.Contains("unauthorized", StringComparison.Ordinal) == true)
        {
            throw new LlmModelListException(LlmModelListException.Unauthorized, "The provider rejected the key.");
        }

        return Task.FromResult(new LlmModelList(
            [new LlmModelInfo("m-small", "Small", 8000, 1.5m, 3m), new LlmModelInfo("m-big")],
            LlmModelList.SourceApi));
    }
}

/// <summary>A program-style service: no BaseUrl, a secret option, a required role-level option, closed set of models, other options ignored.</summary>
public sealed class FakeCliService() : FakeServiceBase("fake-cli")
{
    public override LlmProviderDescription Describe()
    {
        JsonSchema schema = LlmProviderSchema.Create("fake cli service", additionalOptions: false)
            .AddBaseUrl("Path of the executable.", required: false, defaultValue: "fake.exe");
        schema.AddProperty("Inference.Options.Effort", JsonObjectType.String, "Effort.", LlmProviderSchema.ProviderAndProfile, required: true);
        schema.MarkReasoning("Effort", ["low", "high"]);
        schema.AddProperty("Inference.Options.Token", JsonObjectType.String, "Access token.", LlmProviderSchema.ProviderAndProfile, secret: true);
        return new LlmProviderDescription(schema, CanListModels: false, AllowsCustomModel: false);
    }
}

/// <summary>A service that says nothing about itself: the generic schema (BaseUrl required).</summary>
public sealed class FakeGenericService() : FakeServiceBase("fake-generic");
