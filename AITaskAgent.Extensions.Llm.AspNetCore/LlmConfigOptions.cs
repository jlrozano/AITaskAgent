namespace AITaskAgent.LLM.AspNetCore;

/// <summary>Options of <c>AddLlmConfigEndpoints</c>.</summary>
public sealed class LlmConfigOptions
{
    /// <summary>
    /// JSON file that holds the section (usually <c>appsettings.json</c>). When set and the host registered no
    /// <see cref="ILlmEnvironmentStore"/>, a <see cref="JsonFileLlmEnvironmentStore"/> is used.
    /// </summary>
    public string? EnvironmentFile { get; set; }

    /// <summary>Colon-separated path of the section inside <see cref="EnvironmentFile"/>.</summary>
    public string SectionPath { get; set; } = JsonFileLlmEnvironmentStore.DefaultSectionPath;

    /// <summary>
    /// Folder of the prompt templates (<c>name.md</c>). When set and the host registered no <see cref="ILlmTemplateStore"/>, a
    /// <see cref="FolderLlmTemplateStore"/> is used. With neither, <c>features.templates</c> is false.
    /// </summary>
    public string? TemplatesFolder { get; set; }

    /// <summary>Limit of the HTTP calls that list the models of a provider.</summary>
    public TimeSpan ModelListTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Environment variables that <c>POST /providers/models</c> may expand in a provider that is not stored as sent. A
    /// <c>${NAME}</c> reference is otherwise expanded only when the value is identical to the stored one of the same provider,
    /// so the endpoint cannot be used to read arbitrary variables of the process. Empty by default.
    /// </summary>
    public ISet<string> ExpandableVariables { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Message handler of the model-listing calls (tests pass a fake). Null: the service's own shared handler.</summary>
    public HttpMessageHandler? ModelListHandler { get; set; }
}
