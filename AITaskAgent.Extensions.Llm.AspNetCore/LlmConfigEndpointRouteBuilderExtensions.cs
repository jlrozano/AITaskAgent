using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace AITaskAgent.LLM.AspNetCore;

/// <summary>
/// Maps the LLM configuration endpoints of the host.
/// </summary>
public static class LlmConfigEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps the llm-config-protocol/2 endpoints under <paramref name="prefix"/>. The returned group takes conventions
    /// (<c>RequireAuthorization()</c>, CORS, rate limits): the endpoints read and write secrets, so the host decides who may call them.
    /// </summary>
    public static RouteGroupBuilder MapLlmConfigEndpoints(this IEndpointRouteBuilder app, string prefix = "/api/llm-config")
    {
        ArgumentNullException.ThrowIfNull(app);
        RouteGroupBuilder group = app.MapGroup(prefix);
        LlmConfigApi.Map(group);
        return group;
    }
}
