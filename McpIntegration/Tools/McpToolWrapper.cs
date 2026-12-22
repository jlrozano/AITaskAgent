using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using AITaskAgent.Support.Template;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.Text.Json;

namespace McpIntegration.Tools;

/// <summary>
/// Wraps an MCP tool to implement ITool interface.
/// Enables MCP tools to be used seamlessly in AITaskAgent pipelines.
/// </summary>
public sealed class McpToolWrapper(
    Tool mcpTool,
    McpClient client,
    string serverName) : ITool, IDisplayable
{
    private readonly Tool _mcpTool = mcpTool ?? throw new ArgumentNullException(nameof(mcpTool));
    private readonly McpClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly string _serverName = serverName;

    /// <inheritdoc/>
    public string Name => _mcpTool.Name;

    /// <summary>Template of <c>ToolStartedEvent.Display</c>; see <see cref="DisplayTextRenderer"/>. Null means none.</summary>
    public string? DisplayStart { get; set; }

    /// <summary>Template of <c>ToolCompletedEvent.Display</c>; see <see cref="DisplayTextRenderer"/>. Null means none.</summary>
    public string? DisplayEnd { get; set; }

    /// <summary>
    /// Limit of one call to this tool. <c>McpToolProvider</c> sets it from the server's
    /// <c>McpServerConfig.TimeoutSeconds</c>, on every transport. Null (the default), <see cref="Timeout.InfiniteTimeSpan"/>,
    /// zero or a negative value means no limit. When it fires the call is cancelled and fails with a
    /// <see cref="TimeoutException"/> naming the tool and the limit, which the step's tool loop returns to the model as the
    /// call's error; a cancellation of the caller still propagates as it is.
    /// </summary>
    public TimeSpan? CallTimeout { get; init; }

    /// <inheritdoc/>
    public string Description => _mcpTool.Description ?? string.Empty;

    /// <inheritdoc/>
    public ToolDefinition GetDefinition() => new()
    {
        Name = Name,
        Description = Description,
        ParametersJsonSchema = GetParametersSchema()
    };

    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        string stepName,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        // The arguments are content: the caller (ToolInvoker) logs them at trace level.
        logger.LogDebug("Executing MCP tool {ToolName} from server {ServerName}", Name, _serverName);

        // The span of this call, when something opened one for it.
        if (Activity.Current is { } span && span.OperationName == $"Tool.{Name}")
        {
            span.SetTag("mcp.server", _serverName);
        }

        var stopwatch = Stopwatch.StartNew();

        // Emit ToolStarted event. Surface the call arguments under "parameters"
        // so the orchestrator's EventMapper can forward them to the UI (it reads
        // AdditionalData["parameters"]). Empty/invalid argument payloads are omitted.
        var startedData = new Dictionary<string, object> { { "McpServer", _serverName } };
        if (TryParseJson(argumentsJson) is { } parameters)
        {
            startedData["parameters"] = parameters;
        }
        await context.SendEventAsync(new ToolStartedEvent
        {
            StepName = stepName,
            StepPath = context.CurrentStepPath,
            CorrelationId = context.CorrelationId,
            Timestamp = DateTimeOffset.UtcNow,
            ToolName = Name,
            AdditionalData = startedData,
            Display = DisplayTextRenderer.ToolStart(
                this, Name, argumentsJson, context, startedData.ToDictionary(kv => kv.Key, kv => (object?)kv.Value))
        }, cancellationToken);

        // The call's own limit, linked to the caller's token: when it fires only this call ends.
        var timeout = CallTimeout is { } limit && limit > TimeSpan.Zero && limit != Timeout.InfiniteTimeSpan ? limit : (TimeSpan?)null;
        using var timeoutCts = timeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        timeoutCts?.CancelAfter(timeout!.Value);

        try
        {
            // Parse arguments from JSON
            var arguments = ParseArguments(argumentsJson);

            // Call MCP tool
            var result = await _client.CallToolAsync(
                new CallToolRequestParams
                {
                    Name = Name,
                    Arguments = arguments
                },
                cancellationToken: timeoutCts?.Token ?? cancellationToken);

            if (result.IsError == true)
            {
                // The MCP server reported a tool-level failure via CallToolResult.IsError.
                // Throw so the catch block below emits ToolCompletedEvent with Success = false
                // and the error detail - mirrors LlmTool's exception-based failure contract -
                // instead of silently reporting success with the error text as the "result".
                var errorDetail = ExtractTextResult(result);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(errorDetail)
                        ? $"MCP tool '{Name}' from server '{_serverName}' reported an error " +
                          "(IsError=true) with no error detail."
                        : errorDetail);
            }

            // Extract and return text content
            var textResult = ExtractTextResult(result);

            stopwatch.Stop();

            logger.LogDebug(
                "MCP tool {ToolName} completed successfully. Result length: {Length}",
                Name, textResult.Length);

            // Emit ToolCompleted event (Success). Surface the tool's textual
            // output under "result" so the orchestrator's EventMapper (which reads
            // AdditionalData["result"]) can forward it to the UI. Parse it as JSON
            // when possible so it renders as structured data; otherwise keep the
            // raw text. Empty output is omitted.
            var completedData = new Dictionary<string, object> { { "McpServer", _serverName } };
            if (TryParseJson(textResult) is { } resultJson)
            {
                completedData["result"] = resultJson;
            }
            else if (!string.IsNullOrEmpty(textResult))
            {
                completedData["result"] = textResult;
            }
            await context.SendEventAsync(new ToolCompletedEvent
            {
                StepName = stepName,
                StepPath = context.CurrentStepPath,
                CorrelationId = context.CorrelationId,
                Timestamp = DateTimeOffset.UtcNow,
                ToolName = Name,
                Success = true,
                Duration = stopwatch.Elapsed,
                AdditionalData = completedData,
                Display = DisplayTextRenderer.ToolEnd(
                    this, Name, argumentsJson, textResult, context, true, null, stopwatch.Elapsed,
                    completedData.ToDictionary(kv => kv.Key, kv => (object?)kv.Value))
            }, cancellationToken);

            return textResult;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();

            // The call's limit, not the caller: a TimeoutException, which the tool loops return to the model as the call's
            // error while the step goes on. On the HTTP transports the same limit is also the HttpClient.Timeout, which
            // may fire first as a TaskCanceledException over a TimeoutException: it is reported the same way, so the
            // error does not depend on which of the two won. A cancellation of the caller propagates as it is.
            Exception failure = ex is OperationCanceledException && !cancellationToken.IsCancellationRequested && timeout.HasValue
                && (timeoutCts!.IsCancellationRequested || ex.InnerException is TimeoutException)
                ? new TimeoutException(
                    $"MCP tool '{Name}' from server '{_serverName}' did not finish within its limit of " +
                    $"{timeout.Value.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} s (TimeoutSeconds) and was cancelled.", ex)
                : ex;

            logger.LogError(failure,
                "MCP tool {ToolName} from server {ServerName} failed: {Error}",
                Name, _serverName, failure.Message);

            // Emit ToolCompleted event (Failure)
            await context.SendEventAsync(new ToolCompletedEvent
            {
                StepName = stepName,
                StepPath = context.CurrentStepPath,
                CorrelationId = context.CorrelationId,
                Timestamp = DateTimeOffset.UtcNow,
                ToolName = Name,
                Success = false,
                Duration = stopwatch.Elapsed,
                ErrorMessage = failure.Message,
                AdditionalData = new() { { "McpServer", _serverName } },
                Display = DisplayTextRenderer.ToolEnd(
                    this, Name, argumentsJson, null, context, false, failure.Message, stopwatch.Elapsed,
                    new Dictionary<string, object?> { ["McpServer"] = _serverName })
            }, cancellationToken);

            if (!ReferenceEquals(failure, ex))
            {
                throw failure;
            }

            throw;
        }
    }

    /// <summary>
    /// Parses a JSON string into a Newtonsoft <see cref="JToken"/> so it can be
    /// embedded into a progress event's AdditionalData and serialized as
    /// structured JSON by the SSE writer. Returns null for empty or non-JSON text.
    /// </summary>
    private static JToken? TryParseJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JToken.Parse(text);
        }
        catch (Newtonsoft.Json.JsonReaderException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses the JSON arguments string into a dictionary for MCP call. Null, empty or whitespace
    /// arguments mean a tool without parameters ({}); invalid JSON or a root that is not an object
    /// throws, so the call is not made with default values and the model sees the failure.
    /// </summary>
    private static Dictionary<string, JsonElement> ParseArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(argumentsJson) ?? [];
        }
        catch (JsonException ex)
        {
            throw new ArgumentException(
                $"Invalid arguments for MCP tool: the arguments must be a JSON object. {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Extracts text content from MCP call result.
    /// </summary>
    private static string ExtractTextResult(CallToolResult result)
    {
        if (result.Content is null || result.Content.Count == 0)
        {
            // MCP servers are expected to mirror StructuredContent as text in Content for
            // backward compatibility, but not all of them do. Fall back to the structured
            // payload so a well-formed, structured-only result (or error) isn't silently
            // reported as empty.
            return result.StructuredContent?.GetRawText() ?? string.Empty;
        }

        // Collect all text content blocks
        var textParts = new List<string>();

        foreach (var content in result.Content)
        {
            textParts.Add(content switch
            {
                TextContentBlock textBlock => textBlock.Text,
                EmbeddedResourceBlock { Resource: TextResourceContents text } => text.Text,
                // Binary payloads (base64) mean nothing to a text model and can be megabytes: the model is told what came back, not the bytes.
                ImageContentBlock image => Omitted("image", image.MimeType, image.Data),
                AudioContentBlock audio => Omitted("audio", audio.MimeType, audio.Data),
                EmbeddedResourceBlock { Resource: BlobResourceContents blob } => Omitted($"resource {blob.Uri}", blob.MimeType, blob.Blob),
                // Anything else (a resource link, say) is small: serialized to JSON as before.
                _ => JsonSerializer.Serialize(content)
            });
        }

        return string.Join("\n", textParts);
    }

    /// <summary>
    /// The text that stands for a binary content block: its kind, media type and decoded size. The SDK keeps the payload as
    /// the UTF-8 bytes of its base64 text; the size is computed from them without decoding.
    /// </summary>
    internal static string Omitted(string kind, string? mimeType, ReadOnlyMemory<byte> base64)
    {
        ReadOnlySpan<byte> text = base64.Span;
        long bytes = text.IsEmpty ? 0 : text.Length / 4L * 3 - (text.EndsWith("=="u8) ? 2 : text.EndsWith("="u8) ? 1 : 0);
        return $"[{kind} omitted: {mimeType ?? "unknown type"}, {bytes} bytes]";
    }

    /// <summary>
    /// Gets the JSON schema for tool parameters.
    /// </summary>
    private string GetParametersSchema()
    {
        // Tool.InputSchema is a non-nullable JsonElement, so there is no missing-schema case to default.
        return _mcpTool.InputSchema.GetRawText();
    }
}
