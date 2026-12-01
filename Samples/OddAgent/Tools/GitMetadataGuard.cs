using AITaskAgent.Core.Models;
using AITaskAgent.FileTools.Tools;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OddAgent;

/// <summary>Path comparison on real paths: every existing component that is a link (symlink, junction) is replaced by its target.</summary>
public static class PathReal
{
    /// <summary>The full path of <paramref name="path"/> with the links of its existing components resolved (the part that does not exist yet is kept as written).</summary>
    public static string Resolve(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        string[] parts = full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        string current = root;
        for (int i = 0; i < parts.Length; i++)
        {
            string next = Path.Combine(current, parts[i]);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (!info.Exists)
            {
                // The rest does not exist: nothing there can be a link.
                return Path.Combine([next, .. parts[(i + 1)..]]);
            }

            if (info.LinkTarget is not null)
            {
                try
                {
                    FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null)
                    {
                        next = target.FullName;
                    }
                }
                catch (IOException)
                {
                    // A broken or looping link: keep it as written (it points nowhere useful).
                }
            }

            current = next;
        }

        return current;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or inside it, comparing real paths (case-insensitive on Windows).</summary>
    public static bool IsUnder(string path, string root)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string full = Path.TrimEndingDirectorySeparator(Resolve(path));
        string top = Path.TrimEndingDirectorySeparator(Resolve(root));
        return full.Equals(top, comparison) || full.StartsWith(top + Path.DirectorySeparatorChar, comparison);
    }
}

/// <summary>
/// Wraps the file-writing tools of the framework (<c>write_to_file</c>, <c>replace_file_content</c>, <c>multi_replace_file_content</c>) so that they refuse to write into
/// git's own metadata: any <c>.git</c> directory (or file, as in a worktree) at any level, <c>.gitmodules</c> and <c>.gitattributes</c>.
/// </summary>
/// <remarks>
/// Why: <c>run_command</c> allows <c>git</c> by the user's decision, and git runs what its metadata says (<c>alias.x=!cmd</c>, <c>core.fsmonitor</c>, hooks,
/// <c>.gitattributes</c> filters, submodule URLs). A model that can write <c>.git/config</c> turns a harmless <c>git status</c> into arbitrary execution. The path is resolved
/// the way the tool resolves it and then to its real path (links followed), and each segment is normalised the way Windows does (trailing dots and spaces,
/// alternate data streams, 8.3 short names). <c>.gitignore</c> stays writable: it only affects what git tracks. The tools themselves are not touched (they belong
/// to the framework); this wrapper replaces them in the engine's service collection (<see cref="Guard"/>).
/// </remarks>
public sealed partial class GitMetadataGuard(ITool inner, string repoRoot) : ITool
{
    /// <summary>Names of the file tools that write.</summary>
    public static IReadOnlyList<string> GuardedTools { get; } = ["write_to_file", "replace_file_content", "multi_replace_file_content"];

    private static readonly string[] PathKeys = ["TargetFile", "path", "filepath", "file", "absolutepath"];

    /// <inheritdoc/>
    public string Name => inner.Name;

    /// <inheritdoc/>
    public string Description => inner.Description;

    /// <inheritdoc/>
    public string? UsageGuidelines => inner.UsageGuidelines;

    /// <inheritdoc/>
    public bool IsReadOnly => inner.IsReadOnly;

    /// <inheritdoc/>
    public ToolDefinition GetDefinition() => inner.GetDefinition();

    /// <inheritdoc/>
    public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken = default)
    {
        if (TargetsGitMetadata(argumentsJson, repoRoot) is { } target)
        {
            return Task.FromResult(
                $"Error: '{target}' está dentro de los metadatos de git (.git, .gitmodules, .gitattributes) y el agente no puede escribirlos: git ejecuta lo que ahí se configure (alias, hooks, filtros). "
                + "Si el cambio es legítimo, díselo al usuario para que lo haga él.");
        }

        return inner.ExecuteAsync(argumentsJson, context, stepName, logger, cancellationToken);
    }

    /// <summary>The path the call writes when it falls inside git metadata, as the model wrote it; null when it does not.</summary>
    public static string? TargetsGitMetadata(string argumentsJson, string repoRoot)
    {
        foreach (string written in PathsOf(argumentsJson))
        {
            if (IsGitMetadata(Resolve(written, repoRoot)))
            {
                return written;
            }
        }

        return null;
    }

    /// <summary>True when the (already resolved) path has a git-metadata segment once links are followed and Windows quirks are undone.</summary>
    public static bool IsGitMetadata(string resolvedPath)
    {
        string real = PathReal.Resolve(resolvedPath);
        foreach (string candidate in new[] { resolvedPath, real })
        {
            foreach (string raw in candidate.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                string segment = raw;
                int stream = segment.IndexOf(':');
                if (stream > 0)
                {
                    segment = segment[..stream];
                }

                segment = segment.TrimEnd('.', ' ');
                if (segment.Equals(".git", StringComparison.OrdinalIgnoreCase)
                    || segment.Equals(".gitmodules", StringComparison.OrdinalIgnoreCase)
                    || segment.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase)
                    || ShortGitName().IsMatch(segment))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Replaces the registrations of the writing file tools in <paramref name="services"/> with guarded ones.</summary>
    public static void Guard(IServiceCollection services, string repoRoot)
    {
        foreach (ServiceDescriptor descriptor in services.Where(d => d.ServiceType == typeof(ITool) && d.ImplementationType is { } t && IsWriter(t)).ToList())
        {
            Type implementation = descriptor.ImplementationType!;
            services.Remove(descriptor);
            services.Add(new ServiceDescriptor(
                typeof(ITool),
                sp => new GitMetadataGuard((ITool)ActivatorUtilities.CreateInstance(sp, implementation), repoRoot),
                descriptor.Lifetime));
        }
    }

    private static bool IsWriter(Type type)
        => type == typeof(WriteToFileTool) || type == typeof(ReplaceFileContentTool) || type == typeof(MultiReplaceFileContentTool);

    private static string Resolve(string written, string repoRoot)
    {
        // The same resolution the file tools make (BaseFileTool.ResolvePath): "/workspace/" prefix, leading slash relative to the root, relative to the root.
        string text = written;
        if ((text.StartsWith("/workspace/", StringComparison.OrdinalIgnoreCase) || text.StartsWith("\\workspace\\", StringComparison.OrdinalIgnoreCase))
            && !Directory.Exists(Path.Combine(repoRoot, "workspace")))
        {
            text = text[11..];
        }

        if (text.StartsWith('/') || text.StartsWith('\\'))
        {
            return Path.GetFullPath(Path.Combine(repoRoot, text.TrimStart('/', '\\')));
        }

        return Path.IsPathRooted(text) ? Path.GetFullPath(text) : Path.GetFullPath(Path.Combine(repoRoot, text));
    }

    private static List<string> PathsOf(string argumentsJson)
    {
        List<string> paths = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in doc.RootElement.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String && PathKeys.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        paths.Add(property.Value.GetString()!);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Unparseable arguments: the tool will reject them itself, but a path in them must not slip through, so look for the keys in the raw text.
            foreach (Match m in RawPath().Matches(argumentsJson))
            {
                paths.Add(m.Groups[2].Value.Replace("\\\\", "\\", StringComparison.Ordinal));
            }
        }

        return paths;
    }

    [GeneratedRegex("\"(TargetFile|path|filepath|file|absolutepath)\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex RawPath();

    [GeneratedRegex("^git~\\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex ShortGitName();
}
