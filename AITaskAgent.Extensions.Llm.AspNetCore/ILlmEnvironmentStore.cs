using System.Text.Json.Nodes;

namespace AITaskAgent.LLM.AspNetCore;

/// <summary>Where the <c>AITaskAgent:LlmProviders</c> section lives. The server never keeps a copy: every request reads it again.</summary>
public interface ILlmEnvironmentStore
{
    /// <summary>The section object as stored (secrets included, unknown keys included), or null when it does not exist yet.</summary>
    Task<JsonObject?> ReadAsync(CancellationToken cancellationToken = default);

    /// <summary>Replaces the section by <paramref name="section"/>, keeping whatever else the storage holds.</summary>
    Task WriteAsync(JsonObject section, CancellationToken cancellationToken = default);
}
