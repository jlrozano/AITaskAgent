
namespace AITaskAgent.LLM.Tools.Abstractions;

/// <summary>
/// Registry of the tools available to LLM steps.
/// </summary>
public interface ITools
{
    /// <summary>
    /// Returns all registered tools, or only those of one module when <paramref name="moduleName"/> is set.
    /// </summary>
    /// <param name="moduleName">Assembly name of the module, or null for all tools.</param>
    /// <returns>The matching tools.</returns>
    IReadOnlyList<ITool> GetAllTools(string? moduleName = null);
    /// <summary>
    /// Returns the tool with that name, or null.
    /// </summary>
    /// <param name="name">Name of the tool.</param>
    /// <returns>The tool, or null when it is not registered.</returns>
    ITool? GetTool(string name);
    /// <summary>
    /// Returns the tools with those names. Names that are not registered are skipped.
    /// </summary>
    /// <param name="names">Names of the tools.</param>
    /// <returns>The registered tools found.</returns>
    IReadOnlyList<ITool> GetTools(params string[] names);
    /// <summary>
    /// Registers a tool. A tool with the same name is replaced.
    /// </summary>
    /// <param name="tool">The tool to register.</param>
    void Register(ITool tool);
}