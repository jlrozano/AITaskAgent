using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.FileSystemGlobbing.Abstractions;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.FileTools.Tools;

/// <summary>
/// Tool to search for files using glob patterns.
/// Replaces external 'fd' tool with .NET FileSystemGlobbing.
/// </summary>
public sealed class FindByNameTool : BaseFileTool
{
    /// <inheritdoc />
    public override string Name => "find_by_name";

    /// <inheritdoc/>
    public override bool IsReadOnly => true;
    /// <inheritdoc />
    public override string Description => "Search for ALL files and subdirectories RECURSIVELY within a directory using glob patterns. Use this when user asks for 'all files' or 'every file'. If no Pattern is specified, defaults to '**/*' which finds ALL files in ALL subdirectories. Results are paginated (default 50). Use Skip/Take arguments to paginate through large result sets.";
    /// <inheritdoc />
    public override string? UsageGuidelines => "When user asks for 'all files' or 'list everything', use Pattern='**/*' with the root directory. Results are paginated (default 50). If you need more, use the Skip argument to fetch subsequent pages. Do NOT repeat the same query without changing Skip.";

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
                    "Excludes": {
                        "type": "array",
                        "items": { "type": "string" },
                        "description": "Optional, exclude files/directories that match the given glob patterns"
                    },
                    "Extensions": {
                        "type": "array",
                        "items": { "type": "string" },
                        "description": "Optional, file extensions to include (without leading .). With Pattern, a file must match both."
                    },
                    "Pattern": {
                        "type": "string",
                        "description": "Optional glob pattern. Defaults to '**/*' (all files recursively). Examples: '**/*.cs' for C# files"
                    },
                    "Directory": {
                        "type": "string",
                        "description": "The directory to search. Can be absolute or relative to project root. The '/workspace/' prefix is handled automatically."
                    },
                    "Skip": {
                        "type": "integer",
                        "description": "Optional number of results to skip (pagination). Default: 0"
                    },
                    "Take": {
                        "type": "integer",
                        "description": "Optional number of results to take (pagination). Default: 50. Max: 100"
                    }
                }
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
            expectedSchemaHint: "...");

        if (!success || args is null) return parseError ?? "TOOL_CALL_ERROR: Arguments are null.";

        var searchDir = args.Directory;
        if (string.IsNullOrWhiteSpace(searchDir))
        {
            searchDir = ".";
        }
        var resolvedDirectory = ResolvePath(searchDir);
        ValidatePath(resolvedDirectory);

        // Pagination
        var skip = Math.Max(0, args.Skip ?? 0);
        var take = args.Take is > 0 and var asked ? asked : 50; // 0 is "not set" for models
        if (take > 100) take = 100; // Hard limit

        await NotifyProgressAsync($"🔍 Searching for '{args.Pattern ?? "**/*"}' in '{resolvedDirectory}' (Page: {skip}-{skip + take})", context, cancellationToken);

        if (!Directory.Exists(resolvedDirectory)) return $"TOOL_ERROR: Directory '{resolvedDirectory}' does not exist.";

        var matcher = new Matcher();

        // Includes
        if (!string.IsNullOrWhiteSpace(args.Pattern))
            matcher.AddInclude(args.Pattern);
        else if (args.Extensions != null && args.Extensions.Count > 0)
            foreach (var ext in args.Extensions) matcher.AddInclude($"**/*.{ext.Trim().TrimStart('.')}");
        else
            matcher.AddInclude("**/*");

        // Excludes
        if (args.Excludes != null)
            foreach (var exc in args.Excludes) matcher.AddExclude(exc);

        matcher.AddExclude("**/.git/**");
        matcher.AddExclude("**/obj/**");
        matcher.AddExclude("**/bin/**");

        var result = matcher.Execute(new DirectoryInfoWrapper(new DirectoryInfo(resolvedDirectory)));

        // The pattern comes from the model and the matcher follows "..": every hit is checked against the allowed
        // directories (any of them, so a pattern into another allowed root still works), as grep_search does.
        // With both Pattern and Extensions, a file must match both: the extensions used to be ignored when a pattern came.
        var extensions = args.Extensions is { Count: > 0 } && !string.IsNullOrWhiteSpace(args.Pattern)
            ? args.Extensions.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => "." + e.Trim().TrimStart('.')).ToList()
            : [];

        var allFiles = result.Files
            .Where(f => extensions.Count == 0 || extensions.Any(e => f.Path.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            .Select(f => (File: f, FullPath: Path.GetFullPath(Path.Combine(resolvedDirectory, f.Path))))
            .Where(f => FileToolsConfiguration.IsAllowed(f.FullPath) && !FileToolsConfiguration.IsHiddenFromDiscovery(f.FullPath))
            .Select(f => f.File)
            .OrderBy(f => f.Path).ToList(); // Stable sort
        var totalCount = allFiles.Count;

        var pagedFiles = allFiles.Skip(skip).Take(take).ToList();

        if (pagedFiles.Count == 0)
        {
            if (totalCount > 0)
                return $"No results in this page (Skip={skip}). Total matches: {totalCount}. Try reducing Skip.";
            return "No results found matching the pattern.";
        }

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Found {totalCount} total matches. Showing results {skip + 1} to {skip + pagedFiles.Count}:");

        foreach (var file in pagedFiles)
        {
            sb.AppendLine(file.Path);
        }

        if (skip + pagedFiles.Count < totalCount)
        {
            sb.AppendLine();
            sb.AppendLine($"WARNING: {totalCount - (skip + pagedFiles.Count)} more results available.");
            sb.AppendLine($"To view the next page, call find_by_name with Skip={skip + take} and the SAME arguments.");
        }

        return sb.ToString();
    }

    private record Arguments(
        string Directory,
        string Pattern,
        List<string>? Excludes,
        List<string>? Extensions,
        int? Skip,
        int? Take);
}
