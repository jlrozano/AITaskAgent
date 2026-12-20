using AITaskAgent.Core.Commands;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;

namespace AITaskAgent.Agents;

/// <summary>
/// The persistent library of agents: what is kept here outlives the conversation and appears in every new one. It
/// stores specifications only; whether one can still be built is decided by the coordinator against its
/// <see cref="AgentCreationOptions"/> every time.
/// </summary>
public interface IAgentLibrary
{
    /// <summary>Every agent of the library, sorted by name. Entries that cannot be read are left out (with a warning).</summary>
    Task<IReadOnlyList<AgentSpecification>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>The agent called <paramref name="name"/>, or null.</summary>
    Task<AgentSpecification?> GetAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Adds <paramref name="agent"/>; false, and nothing changes, when the library already has an agent with that name.</summary>
    Task<bool> TryAddAsync(AgentSpecification agent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the agent with the name of <paramref name="agent"/> by it; false, and nothing changes, when the library has
    /// no agent with that name. Flows that already built the old one keep it until they end.
    /// </summary>
    Task<bool> TryUpdateAsync(AgentSpecification agent, CancellationToken cancellationToken = default);

    /// <summary>Removes the agent called <paramref name="name"/>; false when there was none.</summary>
    Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="IAgentLibrary"/> on a folder: one agent file per agent, <c>{name}.md</c> (Markdown with a YAML frontmatter,
/// <see cref="AgentSpecification.ToMarkdown"/>). It also reads the JSON files of the first format (<c>{name}.json</c>),
/// as version 2 specifications; the first update of one writes it as <c>.md</c> and removes the JSON. The name rule of
/// agents (lowercase letters, digits and single hyphens) keeps every file inside the folder. A file that cannot be read
/// is skipped with a warning. Adding never replaces a file: two processes adding the same name at once leave one of them.
/// Each file is written aside (a hidden <c>.tmp</c> file) and moved into place; a temporary file a crash left behind
/// is removed by a later add or update once it is an hour old.
/// </summary>
/// <remarks>
/// A new agent names a profile by default (<see cref="AgentSpecification.Profile"/>); with <see cref="PinModel"/> the
/// library fixes the provider and model the profile has at the moment it is added, so that a later change of the profile
/// does not change the agent.
/// </remarks>
public sealed class FileAgentLibrary : IAgentLibrary
{
    private readonly ILogger? _logger;

    /// <summary>A library in <paramref name="directory"/> (created when the first agent is added).</summary>
    public FileAgentLibrary(string directory, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = Path.GetFullPath(directory);
        _logger = logger;
    }

    /// <summary>The folder of the library.</summary>
    public string Directory { get; }

    /// <summary>
    /// Fixes the model of an agent that names a profile when it is added or updated: given the profile's name, the
    /// provider (its key in the LLM environment) and model to write instead, or null to keep the profile. Null (the
    /// default): agents keep their profile.
    /// </summary>
    public Func<string, AgentModelChoice?>? PinModel { get; init; }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<AgentSpecification>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return [];
        }

        Dictionary<string, AgentSpecification> agents = new(StringComparer.Ordinal);
        foreach (string file in System.IO.Directory.EnumerateFiles(Directory, "*.md").Concat(System.IO.Directory.EnumerateFiles(Directory, "*.json")))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (agents.ContainsKey(name))
            {
                // The .md of an agent wins over a JSON of the first format left beside it.
                continue;
            }

            if (await ReadAsync(file, cancellationToken) is { } agent)
            {
                agents[name] = agent;
            }
        }

        return [.. agents.Values.OrderBy(a => a.Name, StringComparer.Ordinal)];
    }

    /// <inheritdoc/>
    public async Task<AgentSpecification?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        if (!SlashInput.IsValidName(name))
        {
            return null;
        }

        foreach (string file in new[] { PathOf(name), LegacyPathOf(name) }.Where(File.Exists))
        {
            if (await ReadAsync(file, cancellationToken) is { } agent)
            {
                return agent;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public async Task<bool> TryAddAsync(AgentSpecification agent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (!SlashInput.IsValidName(agent.Name))
        {
            throw new ArgumentException($"'{agent.Name}' is not a valid agent name.", nameof(agent));
        }

        System.IO.Directory.CreateDirectory(Directory);
        RemoveStaleTemporaries();
        string path = PathOf(agent.Name);
        if (File.Exists(path) || File.Exists(LegacyPathOf(agent.Name)))
        {
            return false;
        }

        // Written aside and moved without overwriting: a reader never sees half a file, and the second of two adds loses.
        string temp = TempPathOf(agent.Name);
        try
        {
            await File.WriteAllTextAsync(temp, ToFile(agent), new UTF8Encoding(false), cancellationToken);
            File.Move(temp, path, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    /// <inheritdoc/>
    public async Task<bool> TryUpdateAsync(AgentSpecification agent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (!SlashInput.IsValidName(agent.Name))
        {
            throw new ArgumentException($"'{agent.Name}' is not a valid agent name.", nameof(agent));
        }

        string path = PathOf(agent.Name);
        string legacy = LegacyPathOf(agent.Name);
        if (!File.Exists(path) && !File.Exists(legacy))
        {
            return false;
        }

        RemoveStaleTemporaries();
        string temp = TempPathOf(agent.Name);
        try
        {
            await File.WriteAllTextAsync(temp, ToFile(agent), new UTF8Encoding(false), cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            DeleteQuietly(temp);
        }

        // Migrated: the JSON of the first format is no longer read.
        DeleteQuietly(legacy);
        return true;
    }

    /// <inheritdoc/>
    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        if (!SlashInput.IsValidName(name))
        {
            return Task.FromResult(false);
        }

        bool deleted = false;
        foreach (string file in new[] { PathOf(name), LegacyPathOf(name) }.Where(File.Exists))
        {
            File.Delete(file);
            deleted = true;
        }

        return Task.FromResult(deleted);
    }

    /// <summary>The agent file of <paramref name="agent"/> as the library keeps it (origin library, model pinned when asked).</summary>
    private string ToFile(AgentSpecification agent)
    {
        AgentSpecification kept = agent.WithOrigin(AgentOrigin.Library);
        if (PinModel != null && !string.IsNullOrWhiteSpace(kept.Profile) && PinModel(kept.Profile) is { } pinned)
        {
            kept = kept with { Profile = null, Provider = pinned.Provider, Model = pinned.Model };
        }

        return kept.ToMarkdown();
    }

    private string PathOf(string name) => Path.Combine(Directory, name + ".md");

    private string LegacyPathOf(string name) => Path.Combine(Directory, name + ".json");

    private string TempPathOf(string name) => Path.Combine(Directory, $".{name}.{Guid.NewGuid():N}.tmp");

    private static void DeleteQuietly(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for a later add or update to remove.
        }
    }

    /// <summary>Temporary files of writes a crash interrupted, once they are an hour old (no write takes that long).</summary>
    private void RemoveStaleTemporaries()
    {
        try
        {
            DateTime limit = DateTime.UtcNow.AddHours(-1);
            foreach (string file in System.IO.Directory.EnumerateFiles(Directory, ".*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(file) < limit)
                {
                    DeleteQuietly(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug(ex, "Agent library {Directory}: old temporary files could not be listed.", Directory);
        }
    }

    private async Task<AgentSpecification?> ReadAsync(string file, CancellationToken cancellationToken)
    {
        string? problem;
        try
        {
            string text = await File.ReadAllTextAsync(file, cancellationToken);
            AgentSpecification? agent;
            if (string.Equals(Path.GetExtension(file), ".json", StringComparison.OrdinalIgnoreCase))
            {
                AgentSpecification.TryFromJson(JObject.Parse(text), out agent, out problem);
            }
            else
            {
                AgentSpecification.TryParseMarkdown(text, AgentOrigin.Library, null, out agent, out problem);
            }

            if (agent != null)
            {
                if (string.Equals(agent.Name, Path.GetFileNameWithoutExtension(file), StringComparison.Ordinal))
                {
                    return agent.WithOrigin(AgentOrigin.Library);
                }

                problem = $"its name '{agent.Name}' does not match the file name";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever the file holds (bad JSON or YAML, a field of another type, a file locked or gone), it is skipped.
            problem = ex.Message;
        }

        _logger?.LogWarning("Agent library {Directory}: {File} is skipped: {Problem}.", Directory, Path.GetFileName(file), problem);
        return null;
    }
}
