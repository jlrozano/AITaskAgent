using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;

namespace OpenAILLmService.Normalization;

/// <summary>
/// Turns tool calls that the model wrote as XML in its answer into structured tool calls.
/// Leaves the response as it is when it already has native tool calls or when no tools were offered.
/// </summary>
public sealed class XmlToolCallNormalizer : IResponseNormalizer
{

    /// <inheritdoc />
    public LlmResponse Normalize(LlmResponse response, NormalizationContext ctx)
    {
        // 1. If it already has native tool calls, do nothing
        if (response.ToolCalls != null && response.ToolCalls.Count > 0)
            return response;

        // 2. If no tools are available, XML cannot be parsed into tool calls
        if (ctx.AvailableToolNames == null || ctx.AvailableToolNames.Count == 0)
            return response;

        var toolNamesHashSet = ctx.AvailableToolNames.ToHashSet();
        var toolCalls = ToolCallXmlParser.ParseToolCalls(response.Content, toolNamesHashSet);

        if (toolCalls.Count == 0)
            return response;

        var cleanContent = ToolCallXmlParser.RemoveToolCallTags(response.Content, toolNamesHashSet).Trim();

        return response with
        {
            Content = cleanContent,
            ToolCalls = toolCalls
        };
    }
}
