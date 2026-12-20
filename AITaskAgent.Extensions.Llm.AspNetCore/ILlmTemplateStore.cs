namespace AITaskAgent.LLM.AspNetCore;

/// <summary>Where the prompt templates are kept (steps name them; a legacy <c>Roles</c> entry could name one as its <c>SystemPrompt</c>). Names are already validated by the server.</summary>
public interface ILlmTemplateStore
{
    /// <summary>The templates (name and size in bytes), in any order.</summary>
    Task<IReadOnlyList<LlmTemplateInfo>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>The text of a template, or null when it does not exist.</summary>
    Task<string?> ReadAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a template and returns its size in bytes.</summary>
    Task<long> WriteAsync(string name, string text, CancellationToken cancellationToken = default);

    /// <summary>Deletes a template; false when it did not exist.</summary>
    Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>A template in a listing.</summary>
public sealed record LlmTemplateInfo(string Name, long Size);
