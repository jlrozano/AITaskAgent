namespace AITaskAgent.FileTools;

/// <summary>
/// Process-wide root and allowed directories for all file tools.
/// </summary>
/// <remarks>
/// Directories can be added at runtime (a chat command widening the sandbox, for instance), so
/// reads and writes here are safe to interleave with tools resolving paths on other threads.
/// </remarks>
public static class FileToolsConfiguration
{
    private static readonly object Gate = new();
    private static string? _rootDirectory;
    private static IReadOnlyList<string> _additionalAllowed = [];

    /// <summary>
    /// Primary root directory: relative paths resolve against it and it is always allowed.
    /// </summary>
    /// <remarks>
    /// Defaults to a "workspace" subdirectory of the process's current working directory when
    /// nothing is configured explicitly - never <see cref="AppContext.BaseDirectory"/>, the
    /// executable's own directory, which would let the file tools overwrite the app's own
    /// binaries/config for any caller that forgets to set a root. Callers that need the old
    /// behavior must opt in explicitly by setting this property.
    /// </remarks>
    public static string RootDirectory
    {
        get
        {
            var root = Volatile.Read(ref _rootDirectory);
            return string.IsNullOrWhiteSpace(root) ? DefaultRootDirectory : root;
        }
        set => Volatile.Write(
            ref _rootDirectory,
            string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value));
    }

    private static string DefaultRootDirectory =>
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "workspace"));

    private static System.Text.Encoding? _defaultEncoding;

    /// <summary>
    /// Encoding for the files that are not valid UTF-8 and carry no BOM (<see cref="TextFileEncoding"/>). ISO-8859-1
    /// (Latin-1) unless the host sets another one, such as the source encoding a project declares; setting null restores
    /// Latin-1.
    /// </summary>
    /// <remarks>
    /// Not UTF-8: these are, by definition, bytes that do not decode as UTF-8, so a UTF-8 fallback would replace every
    /// non-ASCII character with U+FFFD, and an edit tool would write those replacements back. Latin-1 maps every byte to
    /// a character, so nothing is lost and a file edited through the tools keeps its bytes.
    /// </remarks>
    public static System.Text.Encoding DefaultEncoding
    {
        get => Volatile.Read(ref _defaultEncoding) ?? System.Text.Encoding.Latin1;
        set => Volatile.Write(ref _defaultEncoding, value);
    }

    private static int _maxViewLines = 800;
    private static int _maxViewLineChars = Tools.ViewFileTool.MaxLineChars;
    private static int _maxSearchLineChars = Tools.GrepSearchTool.MaxLineChars;

    /// <summary>
    /// Most lines one <c>view_file</c> call returns; 0 means no limit, so a whole file is read in one call. 800 by default.
    /// The tool states the limit in effect in its description.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public static int MaxViewLines
    {
        get => Volatile.Read(ref _maxViewLines);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Volatile.Write(ref _maxViewLines, value);
        }
    }

    /// <summary>
    /// Characters <c>view_file</c> shows of each line before cutting it (the cut is marked); 0 means no limit.
    /// <see cref="Tools.ViewFileTool.MaxLineChars"/> (2000) by default. It does not change what <c>grep_search</c> shows
    /// (<see cref="MaxSearchLineChars"/>).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public static int MaxViewLineChars
    {
        get => Volatile.Read(ref _maxViewLineChars);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Volatile.Write(ref _maxViewLineChars, value);
        }
    }

    /// <summary>
    /// Characters <c>grep_search</c> shows of each line, matching or of context, before cutting it (the cut ends in
    /// <c>…</c>); 0 means no limit. <see cref="Tools.GrepSearchTool.MaxLineChars"/> (300) by default.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public static int MaxSearchLineChars
    {
        get => Volatile.Read(ref _maxSearchLineChars);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Volatile.Write(ref _maxSearchLineChars, value);
        }
    }

    private static IReadOnlyList<string> _searchExcluded = [];

    /// <summary>
    /// Directories a directory search (<c>grep_search</c>) does not enter although they are allowed, such as the host's
    /// own working data or generated output inside the root. Full paths; empty unless the host sets them, and setting
    /// null clears them. Reading a file there by its path is still allowed.
    /// </summary>
    public static IReadOnlyList<string> SearchExcludedDirectories
    {
        get => Volatile.Read(ref _searchExcluded);
        set => Volatile.Write(ref _searchExcluded,
            value is null ? [] : [.. value.Where(d => !string.IsNullOrWhiteSpace(d)).Select(Path.GetFullPath)]);
    }

    private static Func<string, bool>? _hiddenFromDiscovery;

    /// <summary>
    /// Predicate (full path) the host sets to hide files and folders from directory-level discovery: <c>grep_search</c> over a
    /// directory, <c>find_by_name</c> and <c>list_dir</c> skip every path for which it returns true, so the host's exclusions
    /// neither show up in listings nor use up the result cap. It does not stop a tool from being given such a path
    /// explicitly; a host that wants that wraps the tool. Null (the default) hides nothing; it must be cheap and must not
    /// throw.
    /// </summary>
    public static Func<string, bool>? HiddenFromDiscovery
    {
        get => Volatile.Read(ref _hiddenFromDiscovery);
        set => Volatile.Write(ref _hiddenFromDiscovery, value);
    }

    /// <summary>True when <see cref="HiddenFromDiscovery"/> is set and says <paramref name="fullPath"/> is hidden.</summary>
    public static bool IsHiddenFromDiscovery(string fullPath)
    {
        var predicate = Volatile.Read(ref _hiddenFromDiscovery);
        if (predicate is null)
        {
            return false;
        }

        try
        {
            return predicate(fullPath);
        }
        catch
        {
            // A broken host predicate must not break discovery: fail open.
            return false;
        }
    }

    /// <summary>
    /// Every directory the tools may touch: <see cref="RootDirectory"/> first, then the ones
    /// added afterwards.
    /// </summary>
    public static IReadOnlyList<string> AllowedDirectories
    {
        get
        {
            var additional = Volatile.Read(ref _additionalAllowed);
            var all = new List<string>(additional.Count + 1)
            {
                Path.GetFullPath(RootDirectory)
            };
            all.AddRange(additional);
            return all;
        }
    }

    /// <summary>
    /// Grants the tools access to another directory, on top of <see cref="RootDirectory"/>.
    /// Relative paths still resolve against the primary root only.
    /// </summary>
    /// <returns>
    /// <c>true</c> when the directory was added, <c>false</c> when it was already allowed.
    /// </returns>
    public static bool AddAllowedDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Directory must not be empty.", nameof(path));
        }

        var full = Path.GetFullPath(path);

        lock (Gate)
        {
            if (IsAlreadyAllowed(full))
            {
                return false;
            }

            _additionalAllowed = [.. _additionalAllowed, full];
            return true;
        }
    }

    /// <summary>
    /// Drops every directory added through <see cref="AddAllowedDirectory"/>, leaving only
    /// <see cref="RootDirectory"/>.
    /// </summary>
    public static void ClearAdditionalAllowedDirectories() =>
        Volatile.Write(ref _additionalAllowed, []);

    /// <summary>
    /// Makes <paramref name="path"/> the primary root, granting access to it in the same step:
    /// the primary root is always allowed, so this needs no prior
    /// <see cref="AddAllowedDirectory"/>. If it had already been added, the duplicate entry is
    /// dropped. The previous root stays accessible unless the new one already covers it, so
    /// changing focus never silently revokes access.
    /// </summary>
    /// <returns>The previous root, when it was kept as an additional allowed directory.</returns>
    public static string? SetRootDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Directory must not be empty.", nameof(path));
        }

        var newRoot = Path.GetFullPath(path);

        lock (Gate)
        {
            var previousRoot = Path.GetFullPath(RootDirectory);
            RootDirectory = newRoot;

            // The new root is allowed by virtue of being the root: drop any entry added earlier
            // so it is not listed twice.
            var remaining = _additionalAllowed
                .Where(d => !string.Equals(d, newRoot, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var keepPrevious = !IsWithin(previousRoot, newRoot)
                && !remaining.Any(d => string.Equals(d, previousRoot, StringComparison.OrdinalIgnoreCase));

            if (keepPrevious)
            {
                remaining.Add(previousRoot);
            }

            _additionalAllowed = remaining;
            return keepPrevious ? previousRoot : null;
        }
    }

    /// <summary>
    /// True when the path sits inside any allowed directory. Single source of truth for the
    /// sandbox check, so tools and callers cannot disagree about what is reachable.
    /// </summary>
    /// <remarks>
    /// This is the main security boundary, so a malformed or otherwise unresolvable
    /// <paramref name="path"/> (invalid characters, unsupported format, path too long, ...) must
    /// fail closed - return <c>false</c> - rather than let an exception escape and risk being
    /// swallowed by a caller's permissive <c>catch</c>.
    /// </remarks>
    public static bool IsAllowed(string path)
    {
        try
        {
            foreach (var root in AllowedDirectories)
            {
                if (IsWithin(path, root))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (
            ex is ArgumentException
            or NotSupportedException
            or PathTooLongException
            or IOException
            or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="path"/> is <paramref name="root"/> itself or sits under it, once
    /// both are resolved to their real filesystem location.
    /// </summary>
    /// <remarks>
    /// A plain <see cref="Path.GetFullPath(string)"/> comparison only normalizes the textual
    /// path - it does not know that a directory anywhere along it is a symlink or NTFS junction
    /// pointing outside the sandbox. <see cref="ResolveRealPath"/> walks the path and follows any
    /// reparse point it finds before the prefix comparison happens.
    /// </remarks>
    private static bool IsWithin(string path, string root)
    {
        var fullPath = ResolveRealPath(path);
        var rootPath = ResolveRealPath(root);

        // Compare with a trailing separator so a root named "root" does not match "root2".
        var sep = Path.DirectorySeparatorChar.ToString();
        var altSep = Path.AltDirectorySeparatorChar.ToString();

        var normalizedPath = fullPath.Replace(altSep, sep);
        var normalizedRoot = rootPath.Replace(altSep, sep);

        if (!normalizedPath.EndsWith(sep)) normalizedPath += sep;
        if (!normalizedRoot.EndsWith(sep)) normalizedRoot += sep;

        return normalizedPath.Equals(normalizedRoot, PathComparison)
            || normalizedPath.StartsWith(normalizedRoot, PathComparison);
    }

    /// <summary>
    /// Case rule of the containment check: ordinal on Linux, whose filesystems tell "Workspace"
    /// from "workspace", so a directory differing from the root only in case is not inside it;
    /// case-insensitive on Windows and macOS, whose default filesystems do not.
    /// </summary>
    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// Resolves <paramref name="path"/> to an absolute path and follows any symlink/junction
    /// (reparse point) found at any level along it, so containment checks compare real locations
    /// instead of the textual path a reparse point can make point anywhere.
    /// </summary>
    /// <remarks>
    /// Walks from the root down instead of calling
    /// <see cref="FileSystemInfo.ResolveLinkTarget"/> once on the leaf: that API only resolves the
    /// leaf itself when it is a reparse point, and would miss a reparse point on an intermediate
    /// directory (e.g. an allowed directory later replaced by a junction). At the first segment
    /// that does not exist yet (a file about to be created) the walk stops and the remaining
    /// segments are appended unresolved: nothing past that point can be a reparse point, and
    /// dropping them would make two different paths under a missing folder look equal. The
    /// filesystem root ("/" or "C:\") is kept as is, so the walk never probes a segment relative
    /// to the current directory.
    /// </remarks>
    private static string ResolveRealPath(string path)
    {
        var full = Path.GetFullPath(path);

        var root = Path.GetPathRoot(full) ?? string.Empty;
        var segments = full[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = root;

        for (var i = 0; i < segments.Length; i++)
        {
            current = current.Length == 0 ? segments[i] : Path.Combine(current, segments[i]);

            FileSystemInfo? info =
                Directory.Exists(current) ? new DirectoryInfo(current) :
                File.Exists(current) ? new FileInfo(current) :
                null;

            if (info is null)
            {
                // Nothing on disk at this point yet (or access is denied probing it) - the rest
                // of the path cannot be a reparse point either: keep it as written.
                return Path.Combine([current, .. segments[(i + 1)..]]);
            }

            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
            {
                current = target.FullName;
            }
        }

        return current;
    }

    private static bool IsAlreadyAllowed(string fullPath) =>
        string.Equals(Path.GetFullPath(RootDirectory), fullPath, StringComparison.OrdinalIgnoreCase)
        || _additionalAllowed.Any(d => string.Equals(d, fullPath, StringComparison.OrdinalIgnoreCase));
}
