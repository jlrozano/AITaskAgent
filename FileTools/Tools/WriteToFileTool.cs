using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.FileTools.Tools;

/// <summary>
/// Tool to create a file, or to replace a whole existing file when <c>Overwrite</c> is true.
/// </summary>
public sealed class WriteToFileTool : BaseFileTool
{
    /// <inheritdoc />
    public override string Name => "write_to_file";
    /// <inheritdoc />
    public override string Description => "Use this tool to create a file, or to replace a whole existing file when Overwrite is true.\n" +
        "Provide the content in 'CodeContent' as a single string (recommended), or as a list of lines in 'CodeLines'.\n" +
        "An existing file keeps its encoding; a new one is written as UTF-8.\n" +
        "Example:\n" +
        "{\n" +
        "  \"TargetFile\": \"path/to/file.md\",\n" +
        "  \"Overwrite\": true,\n" +
        "  \"CodeContent\": \"# Title\\n\\nRefer to [link](file.cs)\\n\"\n" +
        "}";
    /// <inheritdoc />
    public override string? UsageGuidelines => "Use to create new files. Provide the content in CodeContent (or as lines in CodeLines).";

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
                    "TargetFile": {
                        "type": "string",
                        "description": "The target file to create. Specify this FIRST."
                    },
                    "Overwrite": {
                        "type": "boolean",
                        "description": "Set to true to overwrite existing files."
                    },
                    "CodeLines": {
                        "type": "array",
                        "items": { "type": "string" },
                        "description": "The content of the file as an array of strings. Each item is a line. Use for small files."
                    },
                    "CodeContent": {
                        "type": "string",
                        "description": "The full content of the file as a single string. RECOMMENDED for large files to avoid JSON errors."
                    }
                },
                "required": [
                    "TargetFile",
                    "Overwrite"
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
            expectedSchemaHint: """{"TargetFile": "string", "Overwrite": true, "CodeContent": "string"}""",
            logger: logger);

        if (!success) return parseError!;

        if (args is null || string.IsNullOrWhiteSpace(args.TargetFile))
        {
            return "Error: TargetFile is required.";
        }

        // Resolve path in case it's relative
        var resolvedTargetFile = ResolvePath(args.TargetFile);

        await NotifyProgressAsync($"💾 Writing to file '{resolvedTargetFile}'", context, cancellationToken);

        ValidatePath(resolvedTargetFile);

        // Neither key present is a malformed call (often "Content" instead of "CodeContent"), not a request for an empty
        // file: writing "" would wipe an existing file and still report success. An empty file is asked for with "".
        if (args.CodeContent is null && args.CodeLines is null)
        {
            return "Error: CodeContent is required (use \"\" for an empty file). Nothing was written.";
        }

        if (File.Exists(resolvedTargetFile) && !args.Overwrite)
        {
            return $"Error: File {resolvedTargetFile} already exists and Overwrite is false.";
        }

        var directory = Path.GetDirectoryName(resolvedTargetFile);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Support both CodeContent (preferred) and CodeLines (legacy/fallback)
        string content = args.CodeContent ??
                        (args.CodeLines != null ? string.Join("\n", args.CodeLines) : string.Empty);

        // An overwritten file keeps its encoding (ISO-8859-1 stays ISO-8859-1, a BOM stays), as the replace tools do;
        // a new file is UTF-8 without BOM. Written through a temp file, so a failure never leaves it half written.
        var encoding = await FileToolsHelper.EncodingForWriteAsync(resolvedTargetFile, cancellationToken);
        if (FileToolsHelper.DescribeUnencodable(resolvedTargetFile, content, encoding) is { } encodingError)
        {
            return encodingError;
        }

        await FileToolsHelper.WriteAtomicAsync(resolvedTargetFile, content, encoding, cancellationToken);

        logger.LogInformation("Written file {File}", resolvedTargetFile);

        return $"Created file {resolvedTargetFile} with requested content.";
    }

    private record Arguments(
        string TargetFile,
        bool Overwrite,
        string? CodeContent,
        List<string>? CodeLines);
}
