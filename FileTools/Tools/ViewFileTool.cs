using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.FileTools.Tools;

/// <summary>
/// Tool to view the contents of one or several files with line range support.
/// </summary>
/// <remarks>
/// The call names a file (<c>AbsolutePath</c>), a list of them (<c>AbsolutePaths</c>) or both; one of the two is required.
/// With a list, each file is answered under its own header, in the order asked and once, the line range and the limits of
/// <see cref="FileToolsConfiguration"/> apply to each file, and a file that is missing, refused by the sandbox or
/// unreadable reports its error in its place instead of failing the call.
/// </remarks>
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
        + "- To read several files in one call, give AbsolutePaths: each file comes after its own header, the line limits apply to each one and a file that cannot be read reports its own error. Read very large files one per call: the files of a call make one answer\n"
        + (FileToolsConfiguration.MaxViewLineChars is > 0 and var chars
            ? $"- Lines longer than {chars} characters are cut, and the cut is marked\n"
            : "- Lines are shown whole, however long\n")
        + "- Binary files (images, PDF, Office documents, archives, executables...) are not displayed";

    /// <inheritdoc />
    public override string? UsageGuidelines => (FileToolsConfiguration.MaxViewLines > 0
        ? "Use to read file contents. For file structure overview, use view_file_outline first."
        : "Use to read file contents. Read the whole file in one call, without StartLine or EndLine; do not call view_file_outline first.")
        + " When you need related files, such as a Delphi unit and its form (a .pas and its .dfm), read them in one call with AbsolutePaths.";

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
                        "description": "Path to file to view. Can be absolute or relative to project root. Using the '/workspace/' prefix is supported but not required as it will be handled automatically. Required unless AbsolutePaths is given."
                    },
                    "AbsolutePaths": {
                        "type": "array",
                        "items": { "type": "string" },
                        "description": "Paths of several files to view in one call, such as related files (a .pas and its .dfm). Same path rules as AbsolutePath. StartLine and EndLine apply to each file."
                    },
                    "EndLine": {
                        "type": "integer",
                        "description": "Optional. Endline to view, 1-indexed as usual, inclusive. Omitted or 0: to the end of the file. Otherwise it must be greater than or equal to StartLine."
                    },
                    "StartLine": {
                        "type": "integer",
                        "description": "Optional. Startline to view, 1-indexed as usual, inclusive. Omitted or 0: from the first line."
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
            expectedSchemaHint: """{"AbsolutePath": "string (absolute path to file)", "AbsolutePaths": ["string (instead of AbsolutePath, for several files)"]}""",
            logger: logger);

        if (!success) return parseError!;

        var several = args?.AbsolutePaths?.Where(p => !string.IsNullOrWhiteSpace(p)).ToList() ?? [];
        if (args is null || (string.IsNullOrWhiteSpace(args.AbsolutePath) && several.Count == 0))
        {
            return "Error: AbsolutePath or AbsolutePaths is required.";
        }

        // One file: its errors are the call's, a refused path included (it throws).
        if (several.Count == 0)
        {
            return await ViewAsync(args.AbsolutePath!, args, context, logger, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(args.AbsolutePath))
        {
            several.Insert(0, args.AbsolutePath);
        }

        var answer = new System.Text.StringBuilder();
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var requested in several)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string shown = requested, content;
            try
            {
                shown = ResolvePath(requested);
                if (!seen.Add(shown)) continue;
                content = await ViewAsync(requested, args, context, logger, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "[ViewFileTool] Could not view '{Path}'", shown);
                content = $"Error: {ex.Message}";
            }

            if (answer.Length > 0) answer.AppendLine();
            // What carries no header of its own (an error, a binary file) gets it here, so it is known whose it is.
            if (!content.StartsWith(PathHeader, StringComparison.Ordinal)) answer.AppendLine(Header(shown));
            answer.Append(content);
            if (!content.EndsWith('\n')) answer.AppendLine();
        }

        return answer.ToString();
    }

    private const string PathHeader = "File Path: ";

    private static string Header(string path) => $"{PathHeader}`file:///{path.Replace('\\', '/')}`";

    /// <summary>The answer for one file.</summary>
    private async Task<string> ViewAsync(
        string path,
        Arguments args,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // Resolve path in case it's relative (matches ViewFileOutlineTool behavior)
        var resolvedPath = ResolvePath(path);
        logger.LogDebug("[ViewFileTool] Resolved path: '{Path}'", resolvedPath);

        await NotifyProgressAsync($"📄 Reading file '{resolvedPath}'", context, cancellationToken);

        ValidatePath(resolvedPath);

        if (!File.Exists(resolvedPath))
        {
            return $"Error: File not found at {resolvedPath}";
        }

        // By content, not by extension: a PDF, an Office document or an archive decoded as Latin-1 is noise for the model.
        if (await TextFileEncoding.IsBinaryFileAsync(resolvedPath, cancellationToken))
        {
            return "Binary file content not displayed.";
        }

        // UTF-8 if the bytes are valid UTF-8, else FileToolsConfiguration.DefaultEncoding (Latin-1 by default).
        var lines = await TextFileEncoding.ReadAllLinesAsync(resolvedPath, cancellationToken);
        int totalLines = lines.Length;

        if (totalLines == 0)
        {
            // Not an error: an empty file is a valid answer, and no range was shown.
            return $"{Header(resolvedPath)}\nTotal Lines: 0\n(The file is empty.)\n";
        }

        // Default or specific range. Without EndLine (or with 0, which models send for "not set") the range runs to the end of the file, so a StartLine past it is
        // "End of file reached." below, not a StartLine > EndLine error.
        int start = Math.Max(1, args.StartLine ?? 1);
        int end = args.EndLine is > 0 ? args.EndLine.Value : Math.Max(totalLines, start);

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
        sb.AppendLine(Header(resolvedPath));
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

    private record Arguments(string? AbsolutePath, int? StartLine, int? EndLine, List<string>? AbsolutePaths);
}
