using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Base;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace AITaskAgent.FileTools.Tools;

/// <summary>
/// Abstract base class for file system tools providing common JSON parsing, observability and error handling.
/// </summary>
public abstract class BaseFileTool : LlmTool
{
    // These must be implemented by concrete tools but are handled by LlmTool for parameters if not overridden.
    // However, existing tools override GetDefinition, so we keep these abstract to force implementation
    // or rely on GetDefinition override.
    // LlmTool defines abstract Name/Description.

    // Abstract ExecuteInternalAsync matching the signature we expect derived classes to implement
    /// <summary>Runs the tool on its JSON arguments. Each concrete tool implements it.</summary>
    /// <param name="argumentsJson">Arguments of the call, as JSON.</param>
    /// <param name="context">Pipeline context.</param>
    /// <param name="logger">Logger of the tool.</param>
    /// <param name="cancellationToken">Token that cancels the call.</param>
    /// <returns>The text returned to the model.</returns>
    protected abstract Task<string> ExecuteInternalAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken);

    // Override LlmTool's InternalExecuteAsync to bridge to our ExecuteInternalAsync
    /// <inheritdoc />
    protected override async Task<string> InternalExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // Bridge method: LlmTool calls this, we call the derived class's implementation
        return await ExecuteInternalAsync(argumentsJson, context, logger, cancellationToken);
    }

    // Helper for derived tools to send messages (Enrichment feature)
    /// <summary>Sends a tool-progress event for this tool to the pipeline's event channel.</summary>
    /// <param name="message">Progress message.</param>
    /// <param name="context">Pipeline context.</param>
    /// <param name="cancellationToken">Token that cancels the call.</param>
    protected async Task NotifyProgressAsync(
        string message,
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        await context.SendEventAsync(new StepProgressEvent
        {
            StepName = this.Name,
            EventType = "ToolProgress",
            Message = message,
            CorrelationId = context.CorrelationId
        }, cancellationToken);
    }

    /// <summary>
    /// Case-insensitive JSON serializer settings for parsing LLM tool arguments.
    /// LLMs may send property names in different casings (path vs Path vs DirectoryPath).
    /// </summary>
    private static readonly JsonSerializerSettings CaseInsensitiveSettings = new()
    {
        // Custom contract resolver that ignores case when matching properties
        ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver
        {
            NamingStrategy = null // No specific naming strategy - accept any casing
        }
    };

    /// <summary>
    /// Attempts to parse JSON arguments into the specified type with case-insensitive property matching.
    /// Returns a tuple of (success, result, errorMessage).
    /// On failure, errorMessage contains structured error with retry guidance.
    /// </summary>
    protected static (bool Success, T? Result, string? Error) TryParseArguments<T>(string json, string? expectedSchemaHint = null, ILogger? logger = null)
    {
        logger?.LogTrace("[FileTool] TryParseArguments input: {Json}, ExpectedType: {Type}", json, typeof(T).Name);

        if (string.IsNullOrWhiteSpace(json))
        {
            logger?.LogTrace("[FileTool] Empty JSON, returning default");
            return (true, default, null);
        }

        try
        {
            var jObj = Newtonsoft.Json.Linq.JObject.Parse(json);
            return ParseInternal<T>(jObj, logger);
        }
        catch (JsonException ex)
        {
            // Try to repair a common LLM mistake (GLM-4.7, for instance): a path value without quotes.
            var sanitizedJson = SanitizeLlmJson(json);

            // Retry only when the sanitization changed something.
            if (!string.Equals(json, sanitizedJson, StringComparison.Ordinal))
            {
                try
                {
                    logger?.LogWarning("[FileTool] JSON parse error: {Error}. Retrying with sanitized JSON: {SanitizedJson}", ex.Message, sanitizedJson);
                    // Parsing first makes a still-invalid sanitized JSON fall through to the original error below.
                    var jObj = Newtonsoft.Json.Linq.JObject.Parse(sanitizedJson);
                    var retried = TryParseArguments<T>(sanitizedJson, expectedSchemaHint, logger, isRetry: true);
                    return retried.Success
                        ? retried
                        : (false, default, InvalidArgumentsError(retried.Error ?? ex.Message, json, expectedSchemaHint));
                }
                catch (Exception retryEx)
                {
                    logger?.LogWarning("[FileTool] Sanitized JSON retry failed: {Error}", retryEx.Message);
                    // Fall through to original error reporting
                }
            }

            logger?.LogWarning("[FileTool] JSON parse error: {Error}, Input: {Json}", ex.Message, json);
            return (false, default, InvalidArgumentsError(ex.Message, json, expectedSchemaHint));
        }
    }

    /// <summary>The error the model gets for arguments it has to send again, with what it sent and the retry guidance.</summary>
    private static string InvalidArgumentsError(string error, string received, string? expectedSchemaHint) => $"""
        TOOL_CALL_ERROR: Invalid arguments format.
        Error: {error}
        Received: {received}
        {(expectedSchemaHint != null ? $"Expected format: {expectedSchemaHint}" : "")}
        
        Guidance: You must retry this tool call with correct JSON arguments. Do not apologize - just call the tool again with fixed arguments.
        """;

    /// <summary>
    /// Private overload for the retry with the sanitized JSON: with <paramref name="isRetry"/> it does not sanitize again,
    /// so there is no endless recursion.
    /// </summary>
    private static (bool Success, T? Result, string? Error) TryParseArguments<T>(string json, string? expectedSchemaHint, ILogger? logger, bool isRetry)
    {
        if (isRetry)
        {
            // The retry runs the same mapping (ParseInternal) without the catch that sanitizes again; the caller wraps a
            // failure here in the same TOOL_CALL_ERROR text, with the retry guidance, as the first attempt.
            try
            {
                var jObj = Newtonsoft.Json.Linq.JObject.Parse(json);
                return ParseInternal<T>(jObj, logger);
            }
            catch (Exception ex)
            {
                return (false, default, ex.Message);
            }
        }
        return TryParseArguments<T>(json, expectedSchemaHint, logger);
    }

    private static (bool Success, T? Result, string? Error) ParseInternal<T>(Newtonsoft.Json.Linq.JObject jObj, ILogger? logger)
    {
        // Log all received properties for debugging
        logger?.LogDebug("[FileTool] Received properties: {Properties}",
            string.Join(", ", jObj.Properties().Select(p => $"{p.Name}={p.Value}")));

        // Create a case-insensitive dictionary from the JSON
        var caseInsensitiveDict = new Dictionary<string, Newtonsoft.Json.Linq.JToken?>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in jObj.Properties())
        {
            caseInsensitiveDict[prop.Name] = prop.Value;
        }

        // Map to expected record properties using reflection
        var targetType = typeof(T);
        var constructor = targetType.GetConstructors().FirstOrDefault();
        if (constructor != null)
        {
            var parameters = constructor.GetParameters();
            var args = new object?[parameters.Length];

            for (var i = 0; i < parameters.Length; i++)
            {
                var paramName = parameters[i].Name!;

                // Try to find a matching property (case-insensitive)
                if (caseInsensitiveDict.TryGetValue(paramName, out var value) && value != null)
                {
                    args[i] = value.ToObject(parameters[i].ParameterType);
                    logger?.LogTrace("[FileTool] Mapped parameter '{Param}' = '{Value}'", paramName, args[i]);
                }
                else
                {
                    // Check for common aliases: path -> DirectoryPath, Directory, etc.
                    var aliases = GetParameterAliases(paramName);
                    foreach (var alias in aliases)
                    {
                        if (caseInsensitiveDict.TryGetValue(alias, out value) && value != null)
                        {
                            args[i] = value.ToObject(parameters[i].ParameterType);
                            logger?.LogTrace("[FileTool] Mapped alias '{Alias}' -> '{Param}' = '{Value}'", alias, paramName, args[i]);
                            break;
                        }
                    }
                }
            }

            var result = (T)constructor.Invoke(args);
            logger?.LogTrace("[FileTool] Successfully parsed arguments: {Result}", result);
            return (true, result, null);
        }

        // Fallback: standard deserialization
        // Note: Since we parsed to JObject successfully, converting to T via standard way is trivial
        var serializer = JsonSerializer.Create(JsonConvert.DefaultSettings?.Invoke() ?? new JsonSerializerSettings());
        var fallbackResult = jObj.ToObject<T>(serializer);
        logger?.LogDebug("[FileTool] Fallback parse result: {Result}", fallbackResult);
        return (true, fallbackResult, null);
    }

    /// <summary>
    /// Sanitizes JSON strings from LLMs that might be malformed.
    /// e.g. unquoted paths: {"Path": C:\User\Ops} -> {"Path": "C:\User\Ops"}
    /// </summary>
    private static string SanitizeLlmJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return json;

        // Regex explanation:
        // (?<=""[\w\d_]+""\s*:\s*)  -> Lookbehind for "key": (with optional spaces)
        // (?![""{\[\d]|true|false|null) -> Negative lookahead to ensure value DOES NOT start with quote, {, [, digit, or bool/null keywords
        // ([^,}\]]+)                -> Match the value content until a separator (, or } or ])
        // (?=\s*[,}\]])             -> Lookahead for the separator

        var pattern = @"(?<=""[\w\d_]+""\s*:\s*)(?![""{\[\d]|true|false|null)([^,}\]]+)(?=\s*[,}\]])";

        return System.Text.RegularExpressions.Regex.Replace(json, pattern, match =>
        {
            var val = match.Value.Trim();
            // Escape backslashes if they aren't already escaped? 
            // Users might send C:\Path (single backslash). JSON requires double.
            // If we just quote it "C:\Path", the parser might choke on \P if it treats \ as escape.
            // But C# strings in JSON... "C:\\Path" is standard.
            // If input is raw C:\Path, and we make it "C:\Path", valid JSON parsers expect escaped backslashes.
            // So we should also escape backslashes.
            val = val.Replace("\\", "\\\\");
            return $"\"{val}\"";
        });
    }

    /// <summary>
    /// Returns common aliases for parameter names that LLMs might use.
    /// </summary>
    private static string[] GetParameterAliases(string paramName) => paramName.ToLowerInvariant() switch
    {
        "directorypath" => ["path", "directory", "dir", "folder"],
        "directory" => ["path", "directorypath", "dir", "folder"],
        "filepath" => ["path", "file", "absolutepath", "targetfile"],
        "absolutepath" => ["path", "filepath", "file", "targetfile"],  // LLM often sends TargetFile
        "absolutepaths" => ["paths", "filepaths", "files"],
        "targetfile" => ["path", "filepath", "file", "absolutepath"],
        "searchpath" => ["path", "directory", "dir"],
        "searchdirectory" => ["path", "directory", "dir", "searchpath"],
        _ => []
    };

    /// <summary>
    /// Simple parse without error handling. Use TryParseArguments for better error messages.
    /// </summary>
    protected static T? ParseArguments<T>(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        return JsonConvert.DeserializeObject<T>(json);
    }

    /// <summary>
    /// Validates that the path sits inside one of the allowed directories.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">Thrown when it sits outside all of them.</exception>
    protected static void ValidatePath(string path)
    {
        if (FileToolsConfiguration.IsAllowed(path))
        {
            return;
        }

        throw new UnauthorizedAccessException(
            $"Access denied: Path '{path}' is outside the authorized directories: "
            + string.Join(", ", FileToolsConfiguration.AllowedDirectories) + ".");
    }

    /// <summary>
    /// Resolves a path against the primary root directory.
    /// If path is null/empty, returns the root.
    /// If path is absolute, returns it as-is (callers validate it separately).
    /// If path is relative, combines it with the root.
    /// A path that starts with <c>/</c> or <c>\</c> but has no drive is relative to the root, as models often write
    /// <c>/src/Program.cs</c> for a file of the project. On Linux and macOS, where every absolute path has that form, it is
    /// taken as absolute when it lies in an allowed directory, or when it names nothing under the root and its first folder
    /// exists at the filesystem root (<c>/home</c>, <c>/tmp</c>...): then it is validated like any absolute path, and refused
    /// when it is outside.
    /// </summary>
    /// <remarks>
    /// Only the primary root takes part here: directories added via
    /// <see cref="FileToolsConfiguration.AddAllowedDirectory"/> widen what is permitted, not what
    /// a relative path can point at, so a relative path always means the same location.
    /// </remarks>
    protected static string ResolvePath(string? path)
    {
        var root = FileToolsConfiguration.RootDirectory;

        if (string.IsNullOrWhiteSpace(path))
        {
            return root;
        }

        // Intelligent prefix handling:
        // Only strip '/workspace/' if a directory named 'workspace' doesn't actually exist in the root.
        var normalizedPath = path;
        if (path.StartsWith("/workspace/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("\\workspace\\", StringComparison.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(Path.Combine(root, "workspace")))
            {
                normalizedPath = path.Substring(11); // Strips the 11 characters of "/workspace/" or "\workspace\"
            }
        }

        if (Path.IsPathRooted(normalizedPath))
        {
            // If it starts with / or \ but NOT a drive letter (like C:), treat it as relative to root
            if (normalizedPath.StartsWith("/") || normalizedPath.StartsWith("\\"))
            {
                if (!OperatingSystem.IsWindows() && NamesAnAbsoluteLocation(normalizedPath))
                {
                    return Path.GetFullPath(normalizedPath);
                }

                var relativePath = normalizedPath.TrimStart('/', '\\');
                return Path.GetFullPath(Path.Combine(root, relativePath));
            }

            // It's a real absolute path (e.g. C:\...) or similar
            return normalizedPath;
        }

        // It's relative, combine with root
        return Path.GetFullPath(Path.Combine(root, normalizedPath));
    }

    /// <summary>
    /// On Linux and macOS, whether a <c>/</c> path means the absolute location rather than one under the root: it is inside an
    /// allowed directory, or nothing of that name exists under the root and its first folder exists at the filesystem root.
    /// <c>/src/x.cs</c> with no <c>/src</c> on the machine, or with <c>&lt;root&gt;/src/x.cs</c> present, keeps meaning
    /// <c>&lt;root&gt;/src/x.cs</c>.
    /// </summary>
    private static bool NamesAnAbsoluteLocation(string path)
    {
        var full = Path.GetFullPath(path);
        if (FileToolsConfiguration.IsAllowed(full))
        {
            return true;
        }

        if (Path.Exists(Path.Combine(FileToolsConfiguration.RootDirectory, path.TrimStart('/'))))
        {
            return false;
        }

        var first = full.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first != null && Path.Exists("/" + first);
    }

    // We don't implement ParametersSchema here because derived classes (like ListDirTool)
    // override GetDefinition() manually, so they don't use LlmTool's default GetDefinition.
    // To satisfy LlmTool abstract requirement, we can implement it as null or throw, 
    // BUT we must implement it.
    // A clean way is to return empty BinaryData since it won't be used if GetDefinition is overridden.
    /// <inheritdoc />
    protected override BinaryData ParametersSchema => new BinaryData("{}");
}
