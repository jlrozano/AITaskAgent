using AITaskAgent.LLM.Tools.Abstractions;

namespace AITaskAgent.LLM.Tools.Implementation;

/// <summary>
/// Thread-safe registry for managing tools available to LLMs.
/// </summary>
public sealed class AvailableTools : ITools
{
    /// <summary>
    /// Shared registry, used by the steps that look tools up by name.
    /// </summary>
    public static AvailableTools Instance { get; } = new();

    private readonly Lock _lock = new();
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.InvariantCultureIgnoreCase);

    /// <summary>
    /// Creates an empty registry.
    /// </summary>
    public AvailableTools()
    {
    }

    /// <summary>
    /// Creates a registry with the given tools registered.
    /// </summary>
    /// <param name="tools">Tools to register.</param>
    public AvailableTools(IEnumerable<ITool> tools)
    {
        foreach (var tool in tools)
        {
            Register(tool);
        }
    }

    /// <inheritdoc />
    public void Register(ITool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);

        lock (_lock)
        {
            _tools[tool.Name] = tool;
        }
    }

    /// <inheritdoc />
    public ITool? GetTool(string name)
    {
        lock (_lock)
        {
            return _tools.TryGetValue(name, out var tool) ? tool : null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ITool> GetAllTools(string? moduleName = null)
    {
        lock (_lock)
        {
            return string.IsNullOrEmpty(moduleName)
                ? [.. _tools.Values]
                : _tools.Values.Where(t => string.Equals(t.GetType().Assembly.GetName().Name, moduleName, StringComparison.InvariantCultureIgnoreCase)).ToList();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ITool> GetTools(params string[] names)
    {
        lock (_lock)
        {
            List<ITool> res = [];
            foreach (var name in names)
            {
                if (_tools.TryGetValue(name, out var tool))
                {
                    res.Add(tool);
                }
            }
            return res;
        }
    }
}

