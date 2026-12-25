namespace AITaskAgent.Support.Template;

/// <summary>
/// Provides templates by name.
/// </summary>
public interface ITemplateProvider
{
    /// <summary>
    /// Gets a template by name. Returns null if not found.
    /// </summary>
    /// <param name="name">Template name (without extension)</param>
    /// <returns>Template content or null if not found</returns>
    string? GetTemplate(string name);
    /// <summary>Renders the named template against the model.</summary>
    /// <param name="name">Template name (without extension).</param>
    /// <param name="model">Model the template is rendered with.</param>
    /// <returns>The rendered text, or null when the template is not found (an implementation may throw instead).</returns>
    string? Render(string name, object model);
}
