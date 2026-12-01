using System.Text.Json;

namespace OddAgent;

/// <summary>
/// The allow list of executable <b>names</b> (never of commands with arguments: allowing <c>dotnet</c> allows whatever <c>dotnet</c> does,
/// an explicit decision of the user). One instance is shared by <see cref="AllowListExecPolicy"/> (the workflow's <c>ExecStep</c>) and by
/// <c>run_command</c>, so a name granted live is valid for both. Persistent when given a file (JSON, written atomically); in memory otherwise.
/// Names are compared without regard to case; there are no duplicates. Shell interpreters (<see cref="CommandNames.Blocked"/>) cannot be added.
/// </summary>
/// <remarks>Only the host adds names (<see cref="OddPermissions.Grant"/>); no tool does.</remarks>
public sealed class AllowListStore
{
    /// <summary>The names <c>dotnet</c> and <c>git</c> the package's workflow needs.</summary>
    public static IReadOnlyList<string> DefaultNames { get; } = ["dotnet", "git"];

    private readonly Lock _lock = new();
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the store. With a <paramref name="path"/> that exists the list is loaded from it (the initial names are ignored).</summary>
    /// <param name="path">JSON file (<c>{"names":["dotnet","git"]}</c>) or null to keep the list in memory.</param>
    /// <param name="initialNames">Names when there is no file yet (defaults to <see cref="DefaultNames"/>); written on the first change.</param>
    /// <exception cref="InvalidDataException">The file exists but is not a valid list (it is never overwritten silently).</exception>
    public AllowListStore(string? path = null, IEnumerable<string>? initialNames = null)
    {
        Path = path is null ? null : System.IO.Path.GetFullPath(path);
        if (Path is not null && File.Exists(Path))
        {
            foreach (string name in Read(Path))
            {
                _names.Add(name);
            }

            return;
        }

        foreach (string name in initialNames ?? DefaultNames)
        {
            string? problem = CommandNames.Problem(name);
            if (problem is not null)
            {
                throw new ArgumentException(problem, nameof(initialNames));
            }

            _names.Add(name);
        }
    }

    /// <summary>The file the list is persisted to; null when it lives in memory.</summary>
    public string? Path { get; }

    /// <summary>The names allowed now, sorted.</summary>
    public IReadOnlyList<string> Names
    {
        get
        {
            lock (_lock)
            {
                return [.. _names.Order(StringComparer.OrdinalIgnoreCase)];
            }
        }
    }

    /// <summary>True when <paramref name="name"/> is in the list (case-insensitive). It says nothing about <see cref="CommandNames.IsBlocked"/>: the callers check that too.</summary>
    public bool Contains(string name)
    {
        lock (_lock)
        {
            return _names.Contains(name);
        }
    }

    /// <summary>Adds a name and persists. Returns false if it was already there.</summary>
    /// <exception cref="ArgumentException">Not a bare name, or a shell interpreter.</exception>
    public bool Allow(string name)
    {
        string? problem = CommandNames.Problem(name);
        if (problem is not null)
        {
            throw new ArgumentException(problem, nameof(name));
        }

        lock (_lock)
        {
            if (!_names.Add(name))
            {
                return false;
            }

            try
            {
                Save();
            }
            catch
            {
                _names.Remove(name);
                throw;
            }

            return true;
        }
    }

    /// <summary>Removes a name and persists. Returns false if it was not there.</summary>
    public bool Remove(string name)
    {
        lock (_lock)
        {
            if (!_names.Remove(name))
            {
                return false;
            }

            try
            {
                Save();
            }
            catch
            {
                // Memory and file must not disagree: a name that could not be removed from the file stays allowed here too.
                _names.Add(name);
                throw;
            }

            return true;
        }
    }

    private void Save()
    {
        if (Path is null)
        {
            return;
        }

        string? dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(new { names = _names.Order(StringComparer.OrdinalIgnoreCase).ToArray() }, new JsonSerializerOptions { WriteIndented = true });
        string temp = Path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllText(temp, json);
            File.Move(temp, Path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static List<string> Read(string path)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement list = doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.GetProperty("names") : doc.RootElement;
            List<string> names = [];
            foreach (JsonElement item in list.EnumerateArray())
            {
                string name = item.GetString() ?? throw new InvalidDataException("null name");
                if (!CommandNames.IsBare(name))
                {
                    throw new InvalidDataException($"'{name}' is not a bare executable name");
                }

                names.Add(name);
            }

            return names;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
        {
            throw new InvalidDataException($"The allow list file '{path}' is not valid ({e.Message}); fix or delete it.", e);
        }
    }
}
