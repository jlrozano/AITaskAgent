using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.FileTools.Tools;

/// <summary>
/// Tool to view the contents of a file with line range support.
/// </summary>
public sealed class ViewFileTool : BaseFileTool
{
    /// <inheritdoc />
    public override string Name => "view_file";

    /// <inheritdoc/>
    public override bool IsReadOnly => true;
    /// <inheritdoc />
    /// <remarks>States the limits of <see cref="FileToolsConfiguration"/> in effect when it is read.</remarks>
    public override string Description => "View the contents of a text file from the local filesystem.\n- The lines of the file are 1-indexed\n- The output is the file contents from StartLine to EndLine (inclusive), after a header with the total number of lines and the range shown\n"
        + (FileToolsConfiguration.MaxViewLines is > 0 and var lines
            ? $"- You can view at most {lines} lines at a time; without StartLine or EndLine the tool shows the first {lines} lines\n"
            : "- There is no limit of lines per call: read the whole file in one call, without StartLine or EndLine; you do not need view_file_outline first\n")
        + (FileToolsConfiguration.MaxViewLineChars is > 0 and var chars
            ? $"- Lines longer than {chars} characters are cut, and the cut is marked\n"
            : "- Lines are shown whole, however long\n")
        + "- Binary files (images, videos, executables) are not displayed";

    /// <inheritdoc />
    public override string? UsageGuidelines => FileToolsConfiguration.MaxViewLines > 0
        ? "Use to read file contents. For file structure overview, use view_file_outline first."
        : "Use to read file contents. Read the whole file in one call, without StartLine or EndLine; do not call view_file_outline first.";

    /// <summary>
    /// Default of <see cref="FileToolsConfiguration.MaxViewLineChars"/>, the characters shown of each line: a minified file
    /// has lines of hundreds of kilobytes.
    /// </summary>
    public const int MaxLineChars = 2000;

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
                    "AbsolutePath": {
                        "type": "string",
                        "description": "Path to file to view. Can be absolute or relative to project root. Using the '/workspace/' prefix is supported but not required as it will be handled automatically."
                    },
                    "EndLine": {
                        "type": "integer",
                        "description": "Optional. Endline to view, 1-indexed as usual, inclusive. This value must be greater than or equal to StartLine."
                    },
                    "StartLine": {
                        "type": "integer",
                        "description": "Optional. Startline to view, 1-indexed as usual, inclusive. This value must be less than or equal to EndLine."
                    }
                },
                "required": [
                    "AbsolutePath"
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
            expectedSchemaHint: """{"AbsolutePath": "string (absolute path to file)"}""",
            logger: logger);

        if (!success) return parseError!;

        if (args is null || string.IsNullOrWhiteSpace(args.AbsolutePath))
        {
            return "Error: AbsolutePath is required.";
        }

        // Resolve path in case it's relative (matches ViewFileOutlineTool behavior)
        var resolvedPath = ResolvePath(args.AbsolutePath);
        logger.LogDebug("[ViewFileTool] Resolved path: '{Path}'", resolvedPath);

        await NotifyProgressAsync($"📄 Reading file '{resolvedPath}'", context, cancellationToken);

        ValidatePath(resolvedPath);

        if (!File.Exists(resolvedPath))
        {
            return $"Error: File not found at {resolvedPath}";
        }

        // Check for binary files (simplistic check)
        if (IsBinaryFile(resolvedPath))
        {
            return "Binary file content not displayed.";
        }

        // UTF-8 if the bytes are valid UTF-8, else FileToolsConfiguration.DefaultEncoding (Latin-1 by default).
        var lines = await TextFileEncoding.ReadAllLinesAsync(resolvedPath, cancellationToken);
        int totalLines = lines.Length;

        if (totalLines == 0)
        {
            // Not an error: an empty file is a valid answer, and no range was shown.
            return $"File Path: `file:///{resolvedPath.Replace('\\', '/')}`\nTotal Lines: 0\n(The file is empty.)\n";
        }

        // Default or specific range. Without EndLine the range runs to the end of the file, so a StartLine past it is
        // "End of file reached." below, not a StartLine > EndLine error.
        int start = Math.Max(1, args.StartLine ?? 1);
        int end = args.EndLine ?? Math.Max(totalLines, start);

        if (start > end) return "Error: StartLine cannot be greater than EndLine.";

        // Enforce the configured limits (0: none). Read once, so a change meanwhile does not mix two of them in one answer.
        var maxLines = FileToolsConfiguration.MaxViewLines;
        var maxChars = FileToolsConfiguration.MaxViewLineChars;
        if (maxLines > 0 && end - start + 1 > maxLines)
        {
            end = start + maxLines - 1;
        }

        // 0-based index for array
        int arrayStart = start - 1;
        int arrayEnd = Math.Min(end - 1, totalLines - 1);

        if (arrayStart >= totalLines) return "End of file reached.";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"File Path: `file:///{resolvedPath.Replace('\\', '/')}`");
        sb.AppendLine($"Total Lines: {totalLines}");
        sb.AppendLine($"Showing lines {start} to {arrayEnd + 1}");

        for (int i = arrayStart; i <= arrayEnd; i++)
        {
            var line = lines[i];
            sb.AppendLine(maxChars > 0 && line.Length > maxChars
                ? $"{i + 1}: {line[..maxChars]}… [line cut: {line.Length} characters]"
                : $"{i + 1}: {line}");
        }

        return sb.ToString();
    }

    private static bool IsBinaryFile(string path)
    {
        // Simple extension check for demo
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".mp4" or ".avi" or ".exe" or ".dll";
    }

    private record Arguments(string AbsolutePath, int? StartLine, int? EndLine);
}
