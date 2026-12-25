using System.Text;

namespace AITaskAgent.LLM.Skills;

/// <summary>
/// The files of a skill besides its <c>SKILL.md</c> (references, templates, scripts), by path relative to the skill's
/// folder with <c>/</c> as separator. Read-only.
/// </summary>
public interface ISkillResources
{
    /// <summary>The relative paths of the files, sorted.</summary>
    IReadOnlyList<string> List();

    /// <summary>The text of the file at <paramref name="relativePath"/>.</summary>
    /// <exception cref="SkillResourceException">The path leaves the skill's folder, the file does not exist or is too large.</exception>
    Task<string> ReadAsync(string relativePath, CancellationToken cancellationToken = default);
}

/// <summary>A file of a skill that cannot be read; the message is written to be shown to the model.</summary>
public sealed class SkillResourceException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>Limits applied when skills are read from disk.</summary>
public sealed class SkillLoadOptions
{
    /// <summary>Largest <c>SKILL.md</c> read, in bytes; a larger one is skipped with a warning. Default 256 KiB.</summary>
    public long MaxSkillFileBytes { get; init; } = 256 * 1024;

    /// <summary>Largest file of a skill that <see cref="ISkillResources.ReadAsync"/> returns, in bytes. Default 256 KiB.</summary>
    public long MaxResourceBytes { get; init; } = 256 * 1024;

    /// <summary>Most files listed per skill (the rest can still be read by path). Default 200.</summary>
    public int MaxListedResources { get; init; } = 200;

    /// <summary>Deepest folder level the listing goes down to (the skill's folder is 0). Default 6.</summary>
    public int MaxListedDepth { get; init; } = 6;

    /// <summary>Most entries (files and folders) the listing looks at before it stops. Default 2000.</summary>
    public int MaxScannedEntries { get; init; } = 2000;

    /// <summary>
    /// Folders the listing does not enter (compared ignoring case): dependency and build output that is not part of a
    /// skill. Their files can still be read by path.
    /// </summary>
    public IReadOnlySet<string> SkippedFolders { get; init; } =
        new HashSet<string>(["node_modules", "bin", "obj", "__pycache__", "venv", "dist", "target"], StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// The files of a skill in a folder on disk. Every read stays inside the folder: rooted paths, <c>..</c> that climbs out
/// of it, links (symbolic links, junctions) and hidden entries (a name that starts with a dot, or the hidden or system
/// attribute) along the way are refused, as are files larger than <see cref="SkillLoadOptions.MaxResourceBytes"/>.
/// <c>SKILL.md</c> itself is left out of the listing (<c>ReadAsync</c> still reads it by path). The listing follows the same rule and is bounded: it goes down at
/// most <see cref="SkillLoadOptions.MaxListedDepth"/> levels, looks at most at <see cref="SkillLoadOptions.MaxScannedEntries"/>
/// entries and skips <see cref="SkillLoadOptions.SkippedFolders"/>.
/// </summary>
public sealed class DirectorySkillResources : ISkillResources
{
    private const string SkillFileName = "SKILL.md";

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly string _root;
    private readonly SkillLoadOptions _options;

    /// <summary>The files under <paramref name="directory"/>.</summary>
    public DirectorySkillResources(string directory, SkillLoadOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        _options = options ?? new SkillLoadOptions();
    }

    /// <summary>The skill's folder (absolute, ending with a separator).</summary>
    public string Directory => _root;

    /// <inheritdoc/>
    public IReadOnlyList<string> List()
    {
        if (!System.IO.Directory.Exists(_root))
        {
            return [];
        }

        EnumerationOptions enumeration = new()
        {
            IgnoreInaccessible = true,
            // A link would lead out of the folder: neither listed nor followed.
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };

        List<string> files = [];
        int scanned = 0;
        int budget = Math.Max(0, _options.MaxScannedEntries);
        Queue<(string Path, int Depth)> pending = new([(_root, 0)]);

        // Breadth first, so the files near the top are the ones listed when a limit cuts the walk.
        while (pending.Count > 0 && scanned < budget)
        {
            (string folder, int depth) = pending.Dequeue();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", enumeration).OrderBy(e => e.Name, StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (FileSystemInfo entry in entries)
            {
                if (++scanned > budget)
                {
                    break;
                }

                if (IsHidden(entry))
                {
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    if (depth < _options.MaxListedDepth && !_options.SkippedFolders.Contains(entry.Name))
                    {
                        pending.Enqueue((entry.FullName, depth + 1));
                    }

                    continue;
                }

                string relative = Path.GetRelativePath(_root, entry.FullName).Replace('\\', '/');
                if (!relative.Equals(SkillFileName, PathComparison))
                {
                    files.Add(relative);
                }
            }
        }

        return [.. files.Order(StringComparer.Ordinal).Take(Math.Max(0, _options.MaxListedResources))];
    }

    /// <summary>A hidden entry: a name that starts with a dot, or the hidden or system attribute.</summary>
    private static bool IsHidden(FileSystemInfo entry) =>
        entry.Name.StartsWith('.') || (entry.Exists && (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0);

    /// <inheritdoc/>
    public async Task<string> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        string full = Resolve(relativePath);

        FileInfo file = new(full);
        if (!file.Exists)
        {
            throw new SkillResourceException($"The skill has no file '{relativePath}'.");
        }

        if (file.Length > _options.MaxResourceBytes)
        {
            throw new SkillResourceException(
                $"The file '{relativePath}' has {file.Length} bytes; files of more than {_options.MaxResourceBytes} bytes are not read.");
        }

        return await File.ReadAllTextAsync(full, Encoding.UTF8, cancellationToken);
    }

    /// <summary>The absolute path of <paramref name="relativePath"/>, checked to stay inside the folder without crossing a link.</summary>
    private string Resolve(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)
            || Path.IsPathRooted(relativePath)
            || relativePath.Contains(':')
            || relativePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            throw new SkillResourceException($"'{relativePath}' is not a path inside the skill: give it relative to the skill's folder.");
        }

        // "\" separates folders on every platform, as in the in-memory skills: a path the model writes Windows-style must
        // reach the same file on Linux, and a "..\" that climbs out is caught below as any "../".
        string full = Path.GetFullPath(Path.Combine(_root, relativePath.Replace('\\', '/')));
        if (!full.StartsWith(_root, PathComparison))
        {
            throw new SkillResourceException($"'{relativePath}' leads out of the skill's folder.");
        }

        // Every segment from the folder down must be a real, visible entry, not a link that points elsewhere: the same
        // link and hidden-entry rule as the listing (the listing's depth, size and skipped-folder limits do not apply here).
        string current = _root.TrimEnd(Path.DirectorySeparatorChar);
        foreach (string segment in Path.GetRelativePath(_root, full).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo entry = System.IO.Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new SkillResourceException($"'{relativePath}' goes through a link; skills only read their own files.");
            }

            if (IsHidden(entry))
            {
                throw new SkillResourceException($"'{relativePath}' is a hidden file or folder; skills only read their visible files.");
            }
        }

        return full;
    }
}

/// <summary>The files of a skill held in memory (a skill built in code, or read from embedded resources by the host).</summary>
public sealed class InMemorySkillResources : ISkillResources
{
    private readonly Dictionary<string, string> _files;
    private readonly long _maxBytes;

    /// <summary>Files by relative path (<c>/</c> or <c>\</c> as separator).</summary>
    public InMemorySkillResources(IReadOnlyDictionary<string, string> files, long maxResourceBytes = 256 * 1024)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = files.ToDictionary(f => Normalize(f.Key), f => f.Value, StringComparer.Ordinal);
        _maxBytes = maxResourceBytes;
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> List() => [.. _files.Keys.Order(StringComparer.Ordinal)];

    /// <inheritdoc/>
    public Task<string> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || !_files.TryGetValue(Normalize(relativePath), out string? text))
        {
            throw new SkillResourceException($"The skill has no file '{relativePath}'.");
        }

        long bytes = Encoding.UTF8.GetByteCount(text);
        return bytes > _maxBytes
            ? throw new SkillResourceException($"The file '{relativePath}' has {bytes} bytes; files of more than {_maxBytes} bytes are not read.")
            : Task.FromResult(text);
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
}
