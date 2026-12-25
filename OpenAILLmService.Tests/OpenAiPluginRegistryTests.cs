using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using OpenAILLmService.Normalization;

namespace OpenAILLmService.Tests;

/// <summary>
/// The registry is process-wide: what a test registers stays for the rest of the run. The normalizers registered here only
/// act on a step name no other test uses, so they are invisible elsewhere.
/// </summary>
public class OpenAiPluginRegistryTests
{
    private const string StepName = "registry-order-test";

    private sealed class AppendNormalizer(string mark) : IResponseNormalizer
    {
        public LlmResponse Normalize(LlmResponse response, NormalizationContext ctx) =>
            ctx.StepName == StepName ? response with { Content = response.Content + mark } : response;
    }

    [Fact]
    public void Normalizers_run_in_registration_order()
    {
        // A ConcurrentBag enumerated the last registered first: a normalizer that relied on another one's output saw its input.
        foreach (var mark in new[] { "a", "b", "c", "d" })
        {
            OpenAiPluginRegistry.RegisterNormalizer(new AppendNormalizer(mark));
        }

        var result = OpenAiPluginRegistry.ApplyNormalizers(
            new LlmResponse { Content = ">", FinishReason = FinishReason.Stop },
            new NormalizationContext(StepName, null));

        Assert.Equal(">abcd", result.Content);
    }
}
