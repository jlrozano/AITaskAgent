using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using System.Globalization;

namespace OddAgent.Sim;

/// <summary>
/// An <see cref="ILlmService"/> that has no model: every call is written to <c>requests/req-NNNN.json</c> (and a readable <c>.md</c>) with everything a real
/// model would receive, and the call waits for <c>responses/res-NNNN.json</c>, which an agent that plays the model writes. The engine above it is the real one:
/// it renders the templates, runs the tools the response asks for, validates the output against the step's schema and retries with the framework's own feedback.
/// </summary>
/// <remarks>
/// <para>Calls are served one at a time (a lane of a <c>ParallelStep</c> waits for the other), so requests come in a deterministic order and at most one is pending.</para>
/// <para>What the bridge rejects itself (a response file that is not JSON, a tool the step does not offer, nothing in the response) gets a <c>req-NNNN.error.md</c>
/// and the SAME request keeps waiting for a corrected file. A <c>content</c> that does not satisfy the step's JSON schema is handed to the framework: it rejects it
/// and asks again with its own error text in the conversation, which is a NEW request; the bridge only leaves <c>req-NNNN.error.md</c> as an early warning.</para>
/// <para>The cost of every call is 0 (there is no API); the token counts are the framework's own estimate (a quarter of the characters).</para>
/// </remarks>
public sealed class FileBridgeLlmService : ILlmService
{
    private readonly BridgePaths _paths;
    private readonly BridgeStatus _status;
    private readonly TraceLog _trace;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _poll;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _counter;
    private string? _schemaFailureOf;

    /// <summary>Creates the service over a bridge whose folders already exist.</summary>
    /// <param name="paths">The bridge.</param>
    /// <param name="status">The status file the agent polls.</param>
    /// <param name="trace">The trace.</param>
    /// <param name="timeout">How long a call waits for its response file.</param>
    /// <param name="pollInterval">How often the response file is looked for (default 250 ms).</param>
    public FileBridgeLlmService(BridgePaths paths, BridgeStatus status, TraceLog trace, TimeSpan timeout, TimeSpan? pollInterval = null)
    {
        _paths = paths;
        _status = status;
        _trace = trace;
        _timeout = timeout;
        _poll = pollInterval ?? TimeSpan.FromMilliseconds(250);
    }

    /// <summary>The turn the next requests belong to (set by the session).</summary>
    public int Turn { get; set; }

    /// <summary>How many requests have been written.</summary>
    public int RequestsWritten => Volatile.Read(ref _counter);

    /// <summary>Registered under the name the package's <c>config.json</c> already uses, so no provider needs to change.</summary>
    public string Name => "openai";

    /// <inheritdoc/>
    public async Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ServeAsync(request, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The simulation bridge does not stream (the ODD workflow does not use streaming).");

    /// <inheritdoc/>
    public int EstimateTokenCount(string text) => text.Length / 4;

    /// <inheritdoc/>
    public int GetMaxContextTokens(string? model = null) => 128_000;

    private async Task<LlmResult> ServeAsync(LlmRequest request, CancellationToken cancellationToken)
    {
        int number = Interlocked.Increment(ref _counter);
        string id = BridgePaths.RequestId(number);
        string responseFile = Path.Combine(_paths.Responses, BridgePaths.ResponseId(number) + ".json");
        string errorFile = Path.Combine(_paths.Requests, id + ".error.md");
        IReadOnlyList<string> stepPath = StepTraceMiddleware.Path;
        string stepName = stepPath.Count > 0 ? stepPath[^1] : "(sin step)";
        string joinedPath = string.Join(" > ", stepPath);

        BridgeRequest built = RequestWriter.Build(request, id, number, Turn, stepName, joinedPath, _schemaFailureOf);
        _schemaFailureOf = null;
        AtomicFile.Write(Path.Combine(_paths.Requests, id + ".md"), built.Markdown);
        AtomicFile.Write(Path.Combine(_paths.Requests, id + ".json"), built.Json.ToString(Formatting.Indented));
        _trace.Add(
            "request",
            ("id", id), ("turn", Turn), ("step", stepName), ("path", joinedPath), ("role", built.Role), ("model", request.Model),
            ("tools", new JArray(built.ToolNames)), ("promptTokens", built.EstimatedPromptTokens), ("hasSchema", built.Schema is not null),
            ("lastMessageRole", built.LastMessageRole));
        _status.Waiting(id, number, joinedPath);

        DateTime deadline = DateTime.UtcNow + _timeout;
        int rejections = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(_paths.Abort))
            {
                return Fail(id, $"La simulacion se aborto con el fichero {_paths.Abort} mientras esperaba la respuesta de {id}.");
            }

            if (File.Exists(responseFile))
            {
                ParseOutcome outcome = ReadResponse(responseFile, built);
                if (outcome.Pending)
                {
                    // The agent may still be writing the file (a non atomic write): look again soon.
                }
                else if (outcome.Problem is { } problem)
                {
                    rejections++;
                    string moved = Path.Combine(_paths.Responses, $"{BridgePaths.ResponseId(number)}.rejected-{rejections}.json");
                    File.Move(responseFile, moved, overwrite: true);
                    AtomicFile.Write(errorFile, ErrorMarkdown(id, number, "Respuesta rechazada por el puente", problem, retry: false, rejections));
                    _trace.Add("rejected", ("id", id), ("problem", TraceLog.Clip(problem)), ("attempt", rejections));
                    _status.Rejected(id, TraceLog.Clip(problem, 300));
                }
                else
                {
                    return Accept(request, built, outcome, id, number, errorFile);
                }
            }

            if (DateTime.UtcNow > deadline)
            {
                return Fail(id, $"Caduco la espera de {id}: no hubo {BridgePaths.ResponseId(number)}.json en {_timeout.TotalMinutes.ToString("0.##", CultureInfo.InvariantCulture)} minutos (paso '{stepName}'). El agente que hace de modelo no contesto a tiempo.");
            }

            await Task.Delay(_poll, cancellationToken);
        }
    }

    private LlmResult Fail(string id, string message)
    {
        _trace.Add("bridge-failure", ("id", id), ("message", message));
        _status.Answered(id);
        return LlmResult.Failure(new LlmProviderException(message, null, isRetriable: false), isRetriable: false);
    }

    private LlmResult Accept(LlmRequest request, BridgeRequest built, ParseOutcome outcome, string id, int number, string errorFile)
    {
        // The schema of the step: validated here only to warn early. The framework validates it too and, if it rejects, asks again (a new request).
        if (outcome.ToolCalls.Count == 0 && built.Schema is { } schema)
        {
            IReadOnlyList<string> problems = SchemaProblems(schema, outcome.Content);
            if (problems.Count > 0)
            {
                string detail = string.Join(Environment.NewLine, problems.Select(p => "- " + p));
                AtomicFile.Write(errorFile, ErrorMarkdown(id, number, "El contenido no valida contra el schema del step", detail, retry: true, attempt: 0));
                _schemaFailureOf = id;
                _trace.Add("schema-invalid", ("id", id), ("problems", TraceLog.Clip(detail)));
            }
        }

        int completionTokens = EstimateTokenCount(outcome.Content + string.Join("", outcome.ToolCalls.Select(c => c.Arguments)));
        _trace.Add(
            "response",
            ("id", id), ("content", TraceLog.Clip(outcome.Content, 2500)),
            ("toolCalls", new JArray(outcome.ToolCalls.Select(c => new JObject { ["name"] = c.Name, ["arguments"] = TraceLog.Clip(c.Arguments, 600) }))),
            ("note", outcome.Note), ("warnings", new JArray(outcome.Warnings)));
        _status.Answered(id);

        LlmResponse response = new()
        {
            Content = outcome.Content,
            ToolCalls = outcome.ToolCalls.Count > 0 ? outcome.ToolCalls : null,
            FinishReason = outcome.ToolCalls.Count > 0 ? FinishReason.ToolCalls : FinishReason.Stop
        };
        return LlmResult.Success(
            [response], tokensUsed: built.EstimatedPromptTokens + completionTokens, promptTokens: built.EstimatedPromptTokens,
            completionTokens: completionTokens, costUsd: 0m, model: request.Model);
    }

    private static IReadOnlyList<string> SchemaProblems(JsonSchema schema, string content)
    {
        string clean = LlmHelpers.CleanJsonResponse(content);
        try
        {
            return [.. schema.Validate(clean).Select(e => $"{(string.IsNullOrEmpty(e.Path) ? "(raiz)" : e.Path)}: {e.Kind}")];
        }
        catch (JsonException e)
        {
            return [$"no es JSON valido: {e.Message}"];
        }
    }

    /// <summary>Reads and checks a response file; <see cref="ParseOutcome.Pending"/> when it may still be being written.</summary>
    private ParseOutcome ReadResponse(string file, BridgeRequest built)
    {
        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (IOException)
        {
            return ParseOutcome.Wait;
        }

        JObject root;
        try
        {
            root = JObject.Parse(text);
        }
        catch (JsonException e)
        {
            // A file written a moment ago may be incomplete: give the writer two seconds before calling it malformed.
            return DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromSeconds(2)
                ? ParseOutcome.Wait
                : ParseOutcome.Invalid("el fichero no es JSON valido: " + e.Message);
        }

        List<string> warnings = [];
        string content = "";
        if (root["content"] is { } contentToken && contentToken.Type != JTokenType.Null)
        {
            if (contentToken.Type == JTokenType.String)
            {
                content = (string?)contentToken ?? "";
            }
            else if (contentToken.Type is JTokenType.Object or JTokenType.Array)
            {
                // Lenient: the agent wrote the JSON itself instead of a string that contains it. A real model returns text.
                content = contentToken.ToString(Formatting.None);
                warnings.Add("'content' era un objeto o una lista y no un texto: se serializo; un modelo real devuelve texto");
            }
            else
            {
                return ParseOutcome.Invalid($"'content' debe ser un texto (o un objeto JSON), no {contentToken.Type}.");
            }
        }

        List<ToolCall> calls = [];
        if (root["toolCalls"] is { } callsToken && callsToken.Type != JTokenType.Null)
        {
            if (callsToken is not JArray array)
            {
                return ParseOutcome.Invalid("'toolCalls' debe ser una lista de { \"name\": ..., \"arguments\": { ... } }.");
            }

            int index = 0;
            foreach (JToken item in array)
            {
                index++;
                if (item is not JObject call || call["name"] is not { Type: JTokenType.String } nameToken)
                {
                    return ParseOutcome.Invalid($"toolCalls[{index - 1}] debe ser un objeto con 'name' (texto) y 'arguments' (objeto).");
                }

                string name = (string)nameToken!;
                if (!built.ToolNames.Contains(name, StringComparer.Ordinal))
                {
                    return ParseOutcome.Invalid(
                        $"toolCalls[{index - 1}]: la tool '{name}' no existe en esta peticion. Tools disponibles: {(built.ToolNames.Count == 0 ? "(ninguna: este step no ofrece tools)" : string.Join(", ", built.ToolNames))}.");
                }

                JToken arguments = call["arguments"] ?? new JObject();
                if (arguments.Type == JTokenType.String)
                {
                    try
                    {
                        arguments = JToken.Parse((string)arguments!);
                    }
                    catch (JsonException)
                    {
                        return ParseOutcome.Invalid($"toolCalls[{index - 1}].arguments es un texto que no es JSON.");
                    }
                }

                if (arguments is not JObject)
                {
                    return ParseOutcome.Invalid($"toolCalls[{index - 1}].arguments debe ser un objeto JSON.");
                }

                string argumentsText = arguments.ToString(Formatting.None);
                if (built.ToolSchemas.TryGetValue(name, out JsonSchema? toolSchema) && toolSchema is not null)
                {
                    ICollection<NJsonSchema.Validation.ValidationError> bad = toolSchema.Validate(argumentsText);
                    if (bad.Count > 0)
                    {
                        // The tool itself will answer the model with its error, as it would for a real one: only noted.
                        warnings.Add($"toolCalls[{index - 1}] ({name}): los argumentos no cumplen el schema de la tool: {string.Join("; ", bad.Select(b => $"{b.Path}: {b.Kind}"))}");
                    }
                }

                calls.Add(new ToolCall { Id = $"call_{built.Number:0000}_{index}", Name = name, Arguments = argumentsText });
            }
        }

        if (calls.Count == 0 && string.IsNullOrWhiteSpace(content))
        {
            return ParseOutcome.Invalid("la respuesta no trae ni 'content' ni 'toolCalls'.");
        }

        string? note = root["note"] is { Type: JTokenType.String } n ? (string?)n : null;
        return ParseOutcome.Ok(content, calls, note, warnings);
    }

    private static string ErrorMarkdown(string id, int number, string title, string detail, bool retry, int attempt)
    {
        string how = retry
            ? "El simulador entrega la respuesta al motor tal cual. El motor la validara y, si la rechaza, abrira una peticion nueva (la siguiente `req-NNNN`) con su texto de error en los mensajes, igual que haria con un modelo real. No hace falta reescribir `res-"
              + number.ToString("0000", CultureInfo.InvariantCulture) + ".json`."
            : $"La peticion `{id}` SIGUE esperando. Escribe de nuevo `responses/{BridgePaths.ResponseId(number)}.json` corregido (el fichero rechazado se guardo como `{BridgePaths.ResponseId(number)}.rejected-{attempt}.json`).";
        return $"# {id}: {title}\n\n{detail}\n\n{how}\n";
    }

    private sealed record ParseOutcome(bool Pending, string? Problem, string Content, List<ToolCall> ToolCalls, string? Note, List<string> Warnings)
    {
        public static ParseOutcome Wait { get; } = new(true, null, "", [], null, []);

        public static ParseOutcome Invalid(string problem) => new(false, problem, "", [], null, []);

        public static ParseOutcome Ok(string content, List<ToolCall> calls, string? note, List<string> warnings) => new(false, null, content, calls, note, warnings);
    }
}
