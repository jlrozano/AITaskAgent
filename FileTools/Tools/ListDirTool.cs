using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace AITaskAgent.FileTools.Tools;

/// <summary>
/// Tool to list directory contents.
/// </summary>
public sealed class ListDirTool : BaseFileTool
{
    /// <inheritdoc />
    public override string Name => "list_dir";

    /// <inheritdoc/>
    public override bool IsReadOnly => true;
    /// <inheritdoc />
    public override string Description => "List the contents of a directory, i.e. all files and subdirectories that are children of the directory. Directory path must be an absolute path to a directory that exists. For each child in the directory, output will have: relative path to the directory, whether it is a directory or file, size in bytes if file, and number of children (recursive) if directory. Number of children may be missing if the workspace is too large, since we are not able to track the entire workspace.";
    /// <inheritdoc />
    public override string? UsageGuidelines => "Use for exploring a specific directory's immediate contents. For recursive/deep searches, use find_by_name instead.";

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
                    "DirectoryPath": {
                        "type": "string",
                        "description": "Path to list contents of. Can be absolute or relative to project root. The '/workspace/' prefix is handled automatically."
                    }
                },
                "required": []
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
            expectedSchemaHint: """{"DirectoryPath": "string (absolute path)"}""",
            logger: logger);

        if (!success)
        {
            return parseError!;
        }

        logger.LogDebug("[ListDirTool] Parsed args - DirectoryPath: '{Path}'", args?.DirectoryPath ?? "(null)");

        // Use ResolvePath to handle relative/absolute/empty paths consistently
        var searchPath = ResolvePath(args?.DirectoryPath);

        logger.LogDebug("[ListDirTool] Resolved path: '{SearchPath}'", searchPath);

        await NotifyProgressAsync($"📂 Listing directory '{searchPath}'", context, cancellationToken);

        ValidatePath(searchPath);

        if (!Directory.Exists(searchPath))
        {
            return $"""
                TOOL_ERROR: Directory '{searchPath}' does not exist.
                Guidance: This path may be incorrect. Try using a valid directory path or check for typos.
                """;
        }

        var sb = new System.Text.StringBuilder();
        var dirInfo = new DirectoryInfo(searchPath);

        try
        {
            var visible = dirInfo.EnumerateFileSystemInfos()
                .Where(f => !FileToolsConfiguration.IsHiddenFromDiscovery(f.FullName))
                .ToList();
            foreach (var fsInfo in visible)
            {
                if (fsInfo is DirectoryInfo subDir)
                {
                    // Basic recursion check or skip count for speed
                    int childCount = 0;
                    try { childCount = subDir.EnumerateFileSystemInfos().Count(); } catch { }
                    // A file/directory name containing '"' used to inject arbitrary structure into
                    // this hand-built JSON; JsonSerializer.Serialize escapes it correctly.
                    sb.AppendLine(JsonSerializer.Serialize(new
                    {
                        name = subDir.Name,
                        isDir = true,
                        numChildren = childCount
                    }));
                }
                else if (fsInfo is FileInfo file)
                {
                    sb.AppendLine(JsonSerializer.Serialize(new
                    {
                        name = file.Name,
                        sizeBytes = file.Length.ToString()
                    }));
                }
            }

            // Add summary
            sb.AppendLine();
            sb.AppendLine($"Summary: This directory contains {visible.Count(f => f is DirectoryInfo)} subdirectories and {visible.Count(f => f is FileInfo)} files.");
        }
        catch (Exception ex)
        {
            return $"Error listing directory: {ex.Message}";
        }

        return sb.ToString();
    }

    private record Arguments(string? DirectoryPath);
}
