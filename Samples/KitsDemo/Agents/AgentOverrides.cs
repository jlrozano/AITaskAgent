using System.Text;
using AITaskAgent.Agents;
using AITaskAgent.Core.Commands;

namespace KitsDemo.Agents;

/// <summary>
/// What the Configuration tab changed of the instructions of a shipped agent (the catalog's and the two of the system,
/// the principal and the creator): one agent file per agent in <c>App_Data/agent-overrides/&lt;name&gt;.md</c>
/// (<c>KitsDemo:Agents:AgentOverridesDirectory</c>), the same format as an agent of the library. Only its
/// <c>description</c>, its body (the system prompt) and its <c>profile</c> are laid over the shipped file, every time a
/// flow or the tab reads the agent; the rest (mode, tools, skills, flags) stays as the shipped file and the invocation
/// overrides say. The shipped files are never written.
/// </summary>
/// <remarks>
/// A file that cannot be read, or that does not parse, is logged and ignored (the shipped agent is used). The name rule of
/// agents (<see cref="SlashInput.IsValidName"/>) keeps every file inside the folder.
/// </remarks>
public sealed class AgentOverrides
{
    private readonly ILogger? _logger;

    /// <param name="directory">The folder (created on the first save).</param>
    /// <param name="logger">For a file that cannot be read.</param>
    public AgentOverrides(string directory, ILogger<AgentOverrides>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = Path.GetFullPath(directory);
        _logger = logger;
    }

    /// <summary>The folder.</summary>
    public string Directory { get; }

    /// <summary>The override of <paramref name="name"/>, or null when there is none or it cannot be read.</summary>
    public AgentSpecification? Get(string name)
    {
        if (!SlashInput.IsValidName(name))
        {
            return null;
        }

        string path = PathOf(name);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            if (AgentSpecification.TryParseMarkdown(File.ReadAllText(path), AgentOrigin.Catalog, path, out AgentSpecification? agent, out string? problem)
                && string.Equals(agent!.Name, name, StringComparison.Ordinal))
            {
                return agent;
            }

            _logger?.LogWarning("The agent override {Path} is ignored: {Problem}", path, problem ?? $"it names the agent '{agent?.Name}'");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(e, "The agent override {Path} cannot be read; the shipped agent is used.", path);
        }

        return null;
    }

    /// <summary>Whether <paramref name="name"/> has an override file (even one that does not read: restoring removes it).</summary>
    public bool Has(string name) => SlashInput.IsValidName(name) && File.Exists(PathOf(name));

    /// <summary>The shipped agent with the description, system prompt and profile of its override, when it has one.</summary>
    public AgentSpecification Apply(AgentSpecification shipped)
    {
        ArgumentNullException.ThrowIfNull(shipped);
        return Get(shipped.Name) is not { } over
            ? shipped
            : shipped with
            {
                Description = over.Description,
                SystemPrompt = over.SystemPrompt,
                Profile = over.Profile ?? shipped.Profile,
                Provider = over.Profile is null ? shipped.Provider : null,
                Model = over.Profile is null ? shipped.Model : null,
            };
    }

    /// <summary>
    /// Writes the override of <paramref name="agent"/> (as an agent file, aside and moved into place). The caller has
    /// validated it; it must read back with the framework's parser.
    /// </summary>
    /// <exception cref="ArgumentException">An invalid name.</exception>
    /// <exception cref="AgentFormatException">The file would not read back.</exception>
    public async Task SaveAsync(AgentSpecification agent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (!SlashInput.IsValidName(agent.Name))
        {
            throw new ArgumentException($"'{agent.Name}' is not a valid agent name.", nameof(agent));
        }

        string text = agent.ToMarkdown();
        AgentSpecification.ParseMarkdown(text, AgentOrigin.Catalog, PathOf(agent.Name));
        System.IO.Directory.CreateDirectory(Directory);
        string path = PathOf(agent.Name);
        string temp = Path.Combine(Directory, $".{agent.Name}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, text, new UTF8Encoding(false), cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>Removes the override of <paramref name="name"/> (restore the original); false when there was none.</summary>
    public bool Remove(string name)
    {
        if (!SlashInput.IsValidName(name) || !File.Exists(PathOf(name)))
        {
            return false;
        }

        File.Delete(PathOf(name));
        return true;
    }

    private string PathOf(string name) => Path.Combine(Directory, name + ".md");
}
