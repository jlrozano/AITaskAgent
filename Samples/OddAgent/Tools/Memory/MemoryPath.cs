using System.Text;

namespace OddAgent;

/// <summary>Thrown for input the memory refuses (bad path, too long, escape attempt); the tools turn it into an <c>Error:</c> answer.</summary>
public sealed class MemoryInputException(string message) : Exception(message);

/// <summary>
/// A document path of the memory: 2 to 4 levels (<c>project/area/feature/task</c>; the last level is the file, so a project-level document is
/// <c>project/name</c>). Segments are lowercase and sanitized (letters, digits, <c>-</c>, <c>_</c>); <c>..</c>, separators, drive letters and
/// absolute paths are refused, not "repaired".
/// </summary>
public sealed class MemoryPath
{
    /// <summary>Maximum levels.</summary>
    public const int MaxLevels = 4;

    private const int MaxSegmentLength = 64;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "con", "prn", "aux", "nul", "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9", "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9"
    };

    private MemoryPath(IReadOnlyList<string> segments) => Segments = segments;

    /// <summary>The sanitized levels.</summary>
    public IReadOnlyList<string> Segments { get; }

    /// <summary>Project (first level).</summary>
    public string Project => Segments[0];

    /// <summary>Canonical key, <c>a/b/c</c> (no extension).</summary>
    public string Key => string.Join('/', Segments);

    /// <summary>Parses <c>a/b/c</c>.</summary>
    /// <exception cref="MemoryInputException">Escape attempts, bad levels or more than 4 levels.</exception>
    public static MemoryPath Parse(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new MemoryInputException("path is required (project/area/feature/task, 2 to 4 levels).");
        }

        if (path.Contains('\\') || path.Contains(':') || path.StartsWith('/') || path.Contains('\0'))
        {
            throw new MemoryInputException("path must be relative, with '/' separators only (no drive, no absolute path, no backslashes).");
        }

        string[] raw = path.Trim().TrimEnd('/').Split('/');
        if (raw.Length is < 2 or > MaxLevels)
        {
            throw new MemoryInputException($"path has {raw.Length} level(s); it must have 2 to {MaxLevels} (project/area/feature/task; the last one is the document).");
        }

        List<string> segments = [];
        for (int i = 0; i < raw.Length; i++)
        {
            string segment = raw[i].Trim();
            if (i == raw.Length - 1 && segment.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                segment = segment[..^3];
            }

            segments.Add(SanitizeSegment(segment));
        }

        return new MemoryPath(segments);
    }

    /// <summary>Builds from already sanitized levels (an index row).</summary>
    internal static MemoryPath FromKey(string key) => new([.. key.Split('/')]);

    /// <summary>Sanitizes one level: lowercase, anything that is not a letter, digit, <c>-</c> or <c>_</c> becomes <c>-</c>.</summary>
    public static string SanitizeSegment(string segment)
    {
        if (segment is "" or "." || segment.Contains("..", StringComparison.Ordinal))
        {
            throw new MemoryInputException("empty, '.' and '..' levels are not allowed.");
        }

        StringBuilder sb = new();
        bool lastDash = false;
        foreach (char c in segment.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(c);
                lastDash = false;
            }
            else if (!lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }

        string clean = sb.ToString().Trim('-');
        if (clean.Length == 0)
        {
            throw new MemoryInputException($"level '{segment}' has no usable characters.");
        }

        if (clean.Length > MaxSegmentLength)
        {
            clean = clean[..MaxSegmentLength].TrimEnd('-');
        }

        return Reserved.Contains(clean) ? "_" + clean : clean;
    }

    /// <summary>Absolute path of the file under <paramref name="root"/>, proven to be inside it.</summary>
    internal string ToFile(string root)
    {
        string full = Path.GetFullPath(Path.Combine([root, .. Segments.Take(Segments.Count - 1), Segments[^1] + ".md"]));
        string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new MemoryInputException("path escapes the memory folder.");
        }

        return full;
    }
}
