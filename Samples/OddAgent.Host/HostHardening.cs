using System.Text.Json;

namespace OddAgent.Host;

/// <summary>
/// Checks of the process the host runs in. <c>ExecStep</c> of the framework starts <c>dotnet</c> and <c>git</c> by bare name, and on Windows
/// <c>CreateProcess</c> looks in the application folder and in the parent's current directory before <c>PATH</c>: a <c>dotnet.exe</c> planted there (the
/// agent writes inside the repository) would run instead of the real one. The host moves its current directory away from the repository and refuses to
/// start when such a file is already in the places that are searched.
/// </summary>
public static class ProcessHardening
{
    private static readonly string[] Shadowable = ["dotnet", "git"];

    /// <summary>The problems found: a <c>dotnet.exe</c>/<c>git.exe</c> in the repository root, the host's folder or the current directory.</summary>
    public static IReadOnlyList<string> Check(string repoRoot, string appBaseDirectory, string currentDirectory)
    {
        List<string> problems = [];
        if (!OperatingSystem.IsWindows())
        {
            return problems;
        }

        foreach ((string label, string dir) in new[] { ("RepoRoot", repoRoot), ("the host's folder", appBaseDirectory), ("the current directory", currentDirectory) })
        {
            foreach (string name in Shadowable)
            {
                string file = Path.Combine(dir, name + ".exe");
                if (File.Exists(file))
                {
                    problems.Add($"'{file}' exists in {label}: Windows would start it instead of the real {name} (bare-name lookup). Remove it.");
                }
            }
        }

        return problems;
    }

    /// <summary>Fails with <see cref="OddConfigurationException"/> when <see cref="Check"/> finds something.</summary>
    public static void Enforce(string repoRoot, string appBaseDirectory, string currentDirectory)
    {
        IReadOnlyList<string> problems = Check(repoRoot, appBaseDirectory, currentDirectory);
        if (problems.Count > 0)
        {
            throw new OddConfigurationException("Unsafe process environment:" + Environment.NewLine + " - " + string.Join(Environment.NewLine + " - ", problems));
        }
    }

    /// <summary>
    /// Moves the process's current directory to <paramref name="safeDirectory"/> (outside the repository) so that the bare-name lookup of
    /// <c>dotnet</c> and <c>git</c> never starts in a folder the agent writes to. Returns the directory it ended in.
    /// </summary>
    public static string MoveCurrentDirectoryOutside(string repoRoot, string safeDirectory)
    {
        if (PathReal.IsUnder(Environment.CurrentDirectory, repoRoot))
        {
            Directory.SetCurrentDirectory(safeDirectory);
        }

        return Environment.CurrentDirectory;
    }
}

/// <summary>
/// Whole-host spending per UTC day (<see cref="OddHostOptions.MaxGlobalCostUsd"/>): the sum of every conversation's turns, persisted next to the conversations
/// when there is a persistence folder so that a restart does not reset it.
/// </summary>
public sealed class GlobalBudget
{
    private readonly Lock _lock = new();
    private readonly TimeProvider _clock;
    private readonly string? _file;
    private DateOnly _day;
    private decimal _spent;

    /// <summary>Creates the budget; loads today's total from <paramref name="persistenceDir"/> when it has one.</summary>
    public GlobalBudget(decimal capUsd, string? persistenceDir, TimeProvider clock)
    {
        Cap = capUsd;
        _clock = clock;
        _day = Today();
        _file = persistenceDir is null ? null : Path.Combine(persistenceDir, "budget.json");
        if (_file is not null && File.Exists(_file))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(_file));
                if (DateOnly.TryParse(doc.RootElement.GetProperty("day").GetString(), System.Globalization.CultureInfo.InvariantCulture, out DateOnly day) && day == _day)
                {
                    _spent = doc.RootElement.GetProperty("usd").GetDecimal();
                }
            }
            catch (Exception e) when (e is JsonException or IOException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                // Unreadable: start the day from zero rather than refusing to start (the cap per conversation and per turn still hold).
            }
        }
    }

    /// <summary>The cap per UTC day in USD; 0 means none.</summary>
    public decimal Cap { get; }

    /// <summary>What the host has spent today (UTC).</summary>
    public decimal SpentToday
    {
        get
        {
            lock (_lock)
            {
                Roll();
                return _spent;
            }
        }
    }

    /// <summary>USD left today; null when there is no cap.</summary>
    public decimal? Remaining => Cap > 0 ? Cap - SpentToday : null;

    /// <summary>Adds a turn's cost to today's total (and persists it).</summary>
    public void Add(decimal usd)
    {
        if (usd <= 0)
        {
            return;
        }

        lock (_lock)
        {
            Roll();
            _spent += usd;
            Save();
        }
    }

    private DateOnly Today() => DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);

    private void Roll()
    {
        DateOnly today = Today();
        if (today != _day)
        {
            _day = today;
            _spent = 0;
        }
    }

    private void Save()
    {
        if (_file is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            string json = JsonSerializer.Serialize(new { day = _day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), usd = _spent });
            string temp = _file + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
            File.WriteAllText(temp, json);
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The turn already happened; the in-memory total still holds until a restart.
        }
    }
}
