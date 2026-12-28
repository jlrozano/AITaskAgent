using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.FileSystemGlobbing.Abstractions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System.Text.RegularExpressions;

namespace AITaskAgent.FileTools.Tools;

/// <summary>
/// Tool to search for text patterns within files (grep-like).
/// Replaces external 'ripgrep' with .NET Regex.
/// </summary>
/// <remarks>
/// Each file is decoded with <see cref="TextFileEncoding"/> before matching, so the pattern runs on the same text
/// view_file shows: an accented query also matches in an ISO-8859-1 file.
/// On a large repository a directory search walks every file under the path: files are visited in ordinal path order,
/// so a capped result is the same on every run; version-control, build-output and dependency folders
/// (<see cref="ExcludedDirectoryNames"/>) and the host's <see cref="FileToolsConfiguration.SearchExcludedDirectories"/>
/// are skipped; binary files are skipped; files over 1 MB are skipped too, except the file given as <c>SearchPath</c>;
/// and each line is cut to <see cref="FileToolsConfiguration.MaxSearchLineChars"/> characters. An answer is a page of
/// matches: <c>Take</c> of them (<see cref="MaxMatches"/> by default, at most <see cref="MaxTake"/>) after the first
/// <c>Skip</c>, each with the <c>ContextLines</c> lines before and after it (none by default, at most
/// <see cref="MaxContextLines"/>) in <c>Before</c> and <c>After</c>. Files skipped for size, files that could not be read
/// and a listing that stopped early are reported in elements with <c>Incomplete=true</c> and a <c>Note</c> (or in
/// <c>Note:</c> lines after "No results found"). When the page is full the last element of the array says so. None of
/// these elements carries a <c>Filename</c>.
/// </remarks>
public sealed class GrepSearchTool : BaseFileTool
{
    /// <inheritdoc />
    public override string Name => "grep_search";

    /// <inheritdoc/>
    public override bool IsReadOnly => true;
    /// <inheritdoc />
    public override string Description => "Use this tool to find exact pattern matches within files or directories. Results returned in JSON format including Filename, LineNumber, and LineContent. Results capped at 50 per call (Take changes it, up to 100); a last element with Truncated=true says the cap was reached, and Skip reads the following ones. ContextLines adds the lines before and after each match.";
    /// <inheritdoc />
    public override string? UsageGuidelines => "Use to find text patterns or code references across files. Supports regex. Narrow large searches with SearchPath or Includes globs (e.g. '**/*.java', '**/*.xml').";

    /// <summary>Upper bound on a single regex match, to defend against catastrophic backtracking.</summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Matches returned by one search when <c>Take</c> does not say otherwise.</summary>
    public const int MaxMatches = 50;

    /// <summary>Most matches <c>Take</c> can ask for in one search.</summary>
    public const int MaxTake = 100;

    /// <summary>Most lines <c>ContextLines</c> adds on each side of a match.</summary>
    public const int MaxContextLines = 20;

    /// <summary>
    /// Default of <see cref="FileToolsConfiguration.MaxSearchLineChars"/>, the characters kept of each line: a minified
    /// file has lines of hundreds of kilobytes.
    /// </summary>
    public const int MaxLineChars = 300;

    /// <summary>Files larger than this are not searched.</summary>
    private const long MaxFileBytes = 1024 * 1024;

    /// <summary>
    /// Folders never searched inside a directory search, wherever they sit: version control, .NET build output and
    /// npm dependencies. The same ones <see cref="FindByNameTool"/> leaves out, plus <c>node_modules</c>. A file path
    /// given as <c>SearchPath</c> is always searched.
    /// </summary>
    public static IReadOnlyCollection<string> ExcludedDirectoryNames { get; } = [".git", "bin", "obj", "node_modules"];

    /// <inheritdoc />
    public override ToolDefinition GetDefinition()
    {
        return new ToolDefinition
        {
            Name = Name,
            Description = Description,
            ParametersJsonSchema = """
            {
                "type": "object",
                "properties": {
                    "CaseInsensitive": {
                        "type": "boolean",
                        "description": "If true, performs a case-insensitive search."
                    },
                    "IsRegex": {
                        "type": "boolean",
                        "description": "If true, treats Query as a regular expression."
                    },
                    "Query": {
                        "type": "string",
                        "description": "The search term or pattern to look for."
                    },
                    "SearchPath": {
                        "type": "string",
                        "description": "The path to search. Can be a directory or a file. Can be absolute or relative to project root. The '/workspace/' prefix is handled automatically."
                    },
                    "Includes": {
                        "type": "array",
                        "items": { "type": "string" },
                        "description": "Glob patterns to filter files."
                    },
                    "ContextLines": {
                        "type": "integer",
                        "description": "Optional number of lines to show before and after each match. Default: 0. Max: 20"
                    },
                    "Skip": {
                        "type": "integer",
                        "description": "Optional number of matches to skip (pagination). Default: 0"
                    },
                    "Take": {
                        "type": "integer",
                        "description": "Optional number of matches to take (pagination). Default: 50. Max: 100"
                    }
                },
                "required": [
                    "SearchPath",
                    "Query"
                ]
            }
            """
        };
    }

    /// <inheritdoc />
    protected override async Task<string> ExecuteInternalAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var (success, args, parseError) = TryParseArguments<Arguments>(
            argumentsJson,
            expectedSchemaHint: """{"SearchPath": "string", "Query": "string"}""",
            logger: logger);

        if (!success) return parseError!;

        if (args is null || string.IsNullOrWhiteSpace(args.SearchPath) || string.IsNullOrWhiteSpace(args.Query))
        {
            return "Error: SearchPath and Query are required.";
        }

        var results = new List<object>();
        int matchCount = 0;
        int skipped = 0;
        var skip = Math.Max(0, args.Skip ?? 0);
        var take = args.Take is > 0 and var asked ? Math.Min(asked, MaxTake) : MaxMatches;
        var contextLines = Math.Clamp(args.ContextLines ?? 0, 0, MaxContextLines);
        // Read once, so a change meanwhile does not mix two limits in one answer.
        var maxChars = FileToolsConfiguration.MaxSearchLineChars;
        string Cut(string text) => maxChars > 0 && text.Length > maxChars ? text[..maxChars] + "…" : text;

        Regex regex;
        try
        {
            var options = RegexOptions.Compiled;
            if (args.CaseInsensitive) options |= RegexOptions.IgnoreCase;

            string pattern = args.IsRegex ? args.Query : Regex.Escape(args.Query);

            // The pattern can come straight from the LLM, so it is untrusted input: a match
            // timeout bounds the cost of a catastrophic-backtracking pattern (ReDoS) instead of
            // hanging the request indefinitely and uncancellably.
            regex = new Regex(pattern, options, MatchTimeout);
        }
        catch (Exception ex)
        {
            return $"Error: Invalid regex. {ex.Message}";
        }

        // Resolve path — must use resolved path for all subsequent operations
        var resolvedSearchPath = ResolvePath(args.SearchPath);
        ValidatePath(resolvedSearchPath);

        await NotifyProgressAsync($"🔎 Grep searching for '{args.Query}' in '{resolvedSearchPath}'", context, cancellationToken);

        // Identify files to search
        var files = new List<string>();
        var searchingOneFile = File.Exists(resolvedSearchPath);
        string? listingProblem = null;
        var tooLarge = new List<string>();
        var unreadable = new List<string>();
        if (searchingOneFile)
        {
            files.Add(resolvedSearchPath);
        }
        else if (Directory.Exists(resolvedSearchPath))
        {
            try
            {
                if (args.Includes != null && args.Includes.Count > 0)
                {
                    // Apply glob include patterns using FileSystemGlobbing
                    var matcher = new Matcher();
                    foreach (var include in args.Includes)
                        matcher.AddInclude(include);

                    var matchResult = matcher.Execute(new DirectoryInfoWrapper(new DirectoryInfo(resolvedSearchPath)));
                    files.AddRange(matchResult.Files
                        .Select(f => Path.GetFullPath(Path.Combine(resolvedSearchPath, f.Path)))
                        .Where(f => !IsInExcludedDirectory(resolvedSearchPath, f))
                        .Where(f => !FileToolsConfiguration.IsHiddenFromDiscovery(f))
                        .Where(FileToolsConfiguration.IsAllowed));
                }
                else
                {
                    // EnumerateFiles(..., AllDirectories) walks through symlinks/junctions with no
                    // control of its own, so a link anywhere under the search path could lead
                    // outside the sandbox. FileToolsConfiguration.IsAllowed resolves reparse
                    // points before checking containment - reuse it here instead of trusting the
                    // enumerated path's text.
                    // IgnoreInaccessible: a folder without read permission is passed over instead of ending the whole
                    // listing there. AttributesToSkip = 0 keeps hidden and system files, as SearchOption.AllDirectories did.
                    var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
                    files.AddRange(Directory
                        .EnumerateFiles(resolvedSearchPath, "*", options)
                        .Where(f => !IsInExcludedDirectory(resolvedSearchPath, f))
                        .Where(f => !FileToolsConfiguration.IsHiddenFromDiscovery(f))
                        .Where(FileToolsConfiguration.IsAllowed));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // What was listed before the failure is still searched; the answer says the listing is incomplete.
                logger.LogWarning(ex, "[GrepSearchTool] Listing '{Path}' stopped early", resolvedSearchPath);
                listingProblem = $"The file listing of '{resolvedSearchPath}' stopped early ({ex.Message}); files after that point were not searched.";
            }

            // Same order on every run, so a search that hits the cap returns the same matches.
            files.Sort(StringComparer.Ordinal);
        }
        else
        {
            return $"Error: Path {resolvedSearchPath} not found.";
        }

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (matchCount >= take) break;

            try
            {
                // Skip huge files in a directory search, and say so; a file given as SearchPath is always searched.
                // Binaries (TextFileEncoding.LooksBinary: a PDF header or a NUL byte) are skipped.
                if (!searchingOneFile && new FileInfo(file).Length > MaxFileBytes)
                {
                    tooLarge.Add(Path.GetRelativePath(resolvedSearchPath, file));
                    continue;
                }

                if (await TextFileEncoding.IsBinaryFileAsync(file, cancellationToken)) continue;

                // Same decoding rule as view_file, so an accented query also matches in a Latin-1 file.
                var lines = await TextFileEncoding.ReadAllLinesAsync(file, cancellationToken);
                if (lines.Any(l => l.Contains('\0'))) continue;

                for (int i = 0; i < lines.Length; i++)
                {
                    if (matchCount >= take) break;

                    if (regex.IsMatch(lines[i]))
                    {
                        if (skipped < skip)
                        {
                            skipped++;
                            continue;
                        }

                        // Use resolvedSearchPath so relative→absolute comparison works correctly
                        var relativePath = File.Exists(resolvedSearchPath)
                            ? Path.GetFileName(file)
                            : Path.GetRelativePath(resolvedSearchPath, file);

                        var content = Cut(lines[i].Trim());
                        if (contextLines == 0)
                        {
                            results.Add(new { Filename = relativePath, LineNumber = i + 1, LineContent = content });
                        }
                        else
                        {
                            // Context keeps its indentation, and each line says its number.
                            var from = Math.Max(0, i - contextLines);
                            var to = Math.Min(lines.Length - 1, i + contextLines);
                            results.Add(new
                            {
                                Filename = relativePath,
                                LineNumber = i + 1,
                                LineContent = content,
                                Before = Enumerable.Range(from, i - from).Select(n => $"{n + 1}: {Cut(lines[n].TrimEnd())}").ToList(),
                                After = Enumerable.Range(i + 1, to - i).Select(n => $"{n + 1}: {Cut(lines[n].TrimEnd())}").ToList()
                            });
                        }

                        matchCount++;
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Surface as a normal tool error instead of an unhandled exception: the pattern is
                // untrusted LLM input, and a timeout on one file means it will time out on every
                // other one too, so abort the search rather than silently skip results.
                return $"Error: The regex pattern timed out while matching '{args.Query}' against " +
                       $"'{file}'. Simplify the pattern (it may be triggering catastrophic backtracking).";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A file deleted, locked or unreadable since it was listed: the rest are still searched, and the answer says
                // which ones were not, so a partial search is not presented as a complete one.
                logger.LogDebug(ex, "[GrepSearchTool] Could not read '{File}'", file);
                unreadable.Add(searchingOneFile ? Path.GetFileName(file) : Path.GetRelativePath(resolvedSearchPath, file));
            }
        }

        var notes = new List<string>();
        if (listingProblem != null)
            notes.Add(listingProblem);
        if (tooLarge.Count > 0)
            notes.Add($"{tooLarge.Count} file(s) over 1 MB were not searched ({ListSome(tooLarge)}); give one as SearchPath to search it.");
        if (unreadable.Count > 0)
            notes.Add($"{unreadable.Count} file(s) could not be read ({ListSome(unreadable)}).");

        if (results.Count == 0)
        {
            // Every file was walked, so the matches passed over are all there are.
            var none = skipped > 0
                ? $"No results in this page (Skip={skip}). Total matches: {skipped}. Try reducing Skip."
                : "No results found";
            return notes.Count == 0 ? none : none + "\nNote: " + string.Join("\nNote: ", notes);
        }

        // Elements without Filename: readers that take the matches (ClaimAuditor) skip them.
        foreach (var note in notes)
            results.Add(new { Incomplete = true, Note = note });

        if (matchCount >= take)
        {
            // An element without Filename: readers that take the matches (ClaimAuditor) skip it.
            results.Add(new
            {
                Truncated = true,
                Note = $"Results capped at {take}; there may be more matches. Call again with Skip={skip + take} and the same arguments to see the rest, or narrow SearchPath or Includes."
            });
        }
        return JsonConvert.SerializeObject(results, Formatting.Indented);
    }

    /// <summary>The first few names of <paramref name="names"/>, and how many more there are.</summary>
    private static string ListSome(List<string> names) =>
        string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" and {names.Count - 5} more" : "");

    /// <summary>
    /// True when <paramref name="file"/> sits, below <paramref name="searchRoot"/>, in one of the
    /// <see cref="ExcludedDirectoryNames"/> or inside one of <see cref="FileToolsConfiguration.SearchExcludedDirectories"/>.
    /// Only the part below the search root counts: searching inside a folder called <c>bin</c> on purpose still works.
    /// </summary>
    private static bool IsInExcludedDirectory(string searchRoot, string file)
    {
        var relative = Path.GetRelativePath(searchRoot, file);
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (ExcludedDirectoryNames.Contains(segments[i], StringComparer.OrdinalIgnoreCase))
                return true;
        }

        foreach (var excluded in FileToolsConfiguration.SearchExcludedDirectories)
        {
            var prefix = Path.TrimEndingDirectorySeparator(excluded) + Path.DirectorySeparatorChar;
            if (file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private record Arguments(
        string SearchPath,
        string Query,
        bool CaseInsensitive,
        bool IsRegex,
        List<string>? Includes,
        int? ContextLines,
        int? Skip,
        int? Take);
}
