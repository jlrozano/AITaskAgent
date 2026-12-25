using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// "claude" falso: lee los argumentos y el prompt (stdin), apunta lo que vio en FAKE_CLAUDE_LOG (una linea JSON por llamada) y
// responde segun la marca [[fake:escenario]] del prompt. Las formas del JSON y del stream-json son las de Claude Code 2.1.319.

// Con --input-format stream-json stdin queda abierto y lleva el protocolo de control: otro camino (Interactive.cs).
if (Array.IndexOf(args, "--input-format") is var inputFormat and >= 0 && inputFormat + 1 < args.Length && args[inputFormat + 1] == "stream-json")
    return FakeInteractive.Run(args);

var started = DateTimeOffset.UtcNow;
var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)).ReadToEnd();
var scenario = "success";
var marker = stdin.IndexOf("[[fake:", StringComparison.Ordinal);
if (marker >= 0)
{
    var end = stdin.IndexOf("]]", marker, StringComparison.Ordinal);
    if (end > marker)
        scenario = stdin[(marker + 7)..end];
}

// El marcador también puede ir en el system prompt (los pasos de plantilla ponen el texto del paso en el prompt, no siempre en el mismo sitio).
string? ArgValue(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

var systemFile = ArgValue("--system-prompt-file") ?? ArgValue("--append-system-prompt-file");
var systemText = systemFile != null && File.Exists(systemFile) ? File.ReadAllText(systemFile) : null;
if (marker < 0 && systemText?.IndexOf("[[fake:", StringComparison.Ordinal) is { } sm and >= 0)
{
    var end = systemText.IndexOf("]]", sm, StringComparison.Ordinal);
    if (end > sm)
        scenario = systemText[(sm + 7)..end];
}

// Las tandas y la llamada final del modo por apartados se reconocen por su prompt (son las plantillas reales de Core).
if (marker < 0 && !scenario.StartsWith("sections", StringComparison.Ordinal) && systemText?.Contains("[[fake:", StringComparison.Ordinal) != true)
{
    if (stdin.StartsWith("Eres el redactor de UNA PARTE", StringComparison.Ordinal))
        scenario = "sections-batch";
    else if (stdin.StartsWith("Eres el redactor de los APARTADOS GLOBALES", StringComparison.Ordinal))
        scenario = "sections-final";
}

var mcpFiles = new List<string>();
var mcpIndex = Array.IndexOf(args, "--mcp-config");
if (mcpIndex >= 0)
{
    for (var i = mcpIndex + 1; i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal); i++)
        mcpFiles.Add(args[i]);
}

// Los ficheros que hay en cada carpeta de --add-dir cuando arranca la llamada (los adjuntos del proveedor): nombre, tamaño, hash y contenido en base64.
var addDirFiles = new JsonArray();
var addDirIndex = Array.IndexOf(args, "--add-dir");
if (addDirIndex >= 0)
{
    for (var i = addDirIndex + 1; i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal); i++)
    {
        if (!Directory.Exists(args[i]))
            continue;
        foreach (var file in Directory.EnumerateFiles(args[i], "*", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(file);
            addDirFiles.Add(new JsonObject
            {
                ["path"] = file,
                ["size"] = bytes.Length,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)),
                ["base64"] = bytes.Length <= 4096 ? Convert.ToBase64String(bytes) : null
            });
        }
    }
}

var stream = ArgValue("--output-format") == "stream-json";
var logPath = Environment.GetEnvironmentVariable("FAKE_CLAUDE_LOG");
// --include-partial-messages: cada mensaje del asistente va además en líneas stream_event (forma de 2.1.325, captura del 2026-11-16): message_start,
// content_block_start/delta/stop por bloque (la línea assistant del bloque antes de su content_block_stop), message_delta con stop_reason y message_stop.
// El texto se trocea en piezas de FAKE_CLAUDE_DELTA_CHARS caracteres (7 por defecto) con FAKE_CLAUDE_DELTA_MS de pausa entre ellas (0 por defecto).
var partial = stream && args.Contains("--include-partial-messages");
var deltaChars = int.TryParse(Environment.GetEnvironmentVariable("FAKE_CLAUDE_DELTA_CHARS"), out var dc) && dc > 0 ? dc : 7;
var deltaMs = int.TryParse(Environment.GetEnvironmentVariable("FAKE_CLAUDE_DELTA_MS"), out var dm) && dm > 0 ? dm : 0;
var messageCounter = 0;

void Log(DateTimeOffset finished)
{
    if (string.IsNullOrEmpty(logPath))
        return;
    var record = new JsonObject
    {
        ["args"] = new JsonArray(args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
        ["stdinChars"] = stdin.Length,
        ["stdinSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stdin))),
        ["stdinHead"] = stdin.Length > 300 ? stdin[..300] : stdin,
        ["stdin"] = stdin,
        ["addDirFiles"] = addDirFiles.DeepClone(),
        ["stdinHasBom"] = false,
        ["systemFile"] = systemFile,
        ["systemText"] = systemText,
        ["mcpConfigs"] = new JsonArray(mcpFiles.Select(f => (JsonNode?)JsonValue.Create(File.Exists(f) ? File.ReadAllText(f) : null)).ToArray()),
        ["cwd"] = Directory.GetCurrentDirectory(),
        ["envNames"] = new JsonArray(Environment.GetEnvironmentVariables().Keys.Cast<string>().Order(StringComparer.OrdinalIgnoreCase).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
        ["hasAnthropicKey"] = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") != null,
        ["maxOutputTokensEnv"] = Environment.GetEnvironmentVariable("CLAUDE_CODE_MAX_OUTPUT_TOKENS"),
        ["scenario"] = scenario,
        ["start"] = started.ToString("O"),
        ["end"] = finished.ToString("O"),
        ["pid"] = Environment.ProcessId
    };
    // Several calls at once write the same file: an exclusive open (an advisory lock on Linux, where FileMode.Append seeks
    // to the end without O_APPEND and two writers overwrite each other) and a short retry instead of waiting.
    for (var attempt = 0; attempt < 200; attempt++)
    {
        try
        {
            using var log = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.None);
            log.Write(System.Text.Encoding.UTF8.GetBytes(record.ToJsonString() + "\n"));
            return;
        }
        catch (IOException)
        {
            Thread.Sleep(25);
        }
    }
}

JsonObject Result(string text, bool isError = false, string subtype = "success", int? apiStatus = null, int turns = 1, double cost = 0.0123)
{
    var usage = new JsonObject
    {
        ["input_tokens"] = 2,
        ["cache_creation_input_tokens"] = 792,
        ["cache_read_input_tokens"] = 1000,
        ["output_tokens"] = 40
    };
    return new JsonObject
    {
        ["type"] = "result",
        ["subtype"] = subtype,
        ["is_error"] = isError,
        ["api_error_status"] = apiStatus,
        ["duration_ms"] = 1602,
        ["duration_api_ms"] = 1220,
        ["num_turns"] = turns,
        ["result"] = text,
        ["stop_reason"] = "end_turn",
        ["session_id"] = Guid.NewGuid().ToString(),
        ["total_cost_usd"] = cost,
        ["usage"] = usage.DeepClone(),
        ["modelUsage"] = new JsonObject
        {
            ["claude-sonnet-5-5"] = new JsonObject
            {
                ["inputTokens"] = 2, ["outputTokens"] = 40, ["cacheReadInputTokens"] = 1000, ["cacheCreationInputTokens"] = 792,
                ["costUSD"] = cost, ["contextWindow"] = 1000000, ["maxOutputTokens"] = 128000, ["costBasis"] = "list"
            }
        },
        ["permission_denials"] = new JsonArray(),
        ["terminal_reason"] = "completed"
    };
}

void Emit(JsonObject message)
{
    Console.Out.Write(message.ToJsonString());
    Console.Out.Write('\n');
    Console.Out.Flush();
}

JsonObject Init(params (string Name, string Status)[] servers) => new()
{
    ["type"] = "system",
    ["subtype"] = "init",
    ["tools"] = new JsonArray("Read", "Grep", "Glob"),
    ["mcp_servers"] = new JsonArray(servers.Select(s => (JsonNode?)new JsonObject { ["name"] = s.Name, ["status"] = s.Status, ["source"] = "dynamic" }).ToArray()),
    ["model"] = "claude-sonnet-5-5",
    ["permissionMode"] = "dontAsk"
};

JsonObject ToolUse(string name) => new()
{
    ["type"] = "assistant",
    ["message"] = new JsonObject
    {
        ["role"] = "assistant",
        ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["name"] = name, ["input"] = new JsonObject() })
    }
};

JsonObject Text(string text) => new()
{
    ["type"] = "assistant",
    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) }
};

JsonObject RateLimit(double utilization, string status = "allowed_warning") => new()
{
    ["type"] = "rate_limit_event",
    ["rate_limit_info"] = new JsonObject
    {
        ["status"] = status,
        ["resetsAt"] = 1794067200,
        ["rateLimitType"] = "seven_day",
        ["utilization"] = utilization,
        ["unifiedWindows"] = new JsonObject
        {
            ["five_hour"] = new JsonObject { ["utilization"] = 0.2, ["resetsAt"] = 1794003600, ["status"] = "allowed" },
            ["seven_day"] = new JsonObject { ["utilization"] = utilization, ["resetsAt"] = 1794067200, ["status"] = status }
        }
    }
};

JsonObject StreamEvent(JsonObject @event) => new()
{
    ["type"] = "stream_event",
    ["event"] = @event,
    ["session_id"] = "fake-session",
    ["parent_tool_use_id"] = null,
    ["uuid"] = Guid.NewGuid().ToString()
};

IEnumerable<string> Pieces(string text)
{
    for (var i = 0; i < text.Length; i += deltaChars)
        yield return text.Substring(i, Math.Min(deltaChars, text.Length - i));
}

// Un mensaje del asistente completo: con --include-partial-messages, sus stream_event; siempre, una línea assistant por bloque (como el real).
void EmitMessage(string? text, string? toolName, string stopReason, Action? beforeStop = null)
{
    var id = $"msg_fake_{++messageCounter}";
    var usage = new JsonObject { ["input_tokens"] = 2, ["cache_creation_input_tokens"] = 0, ["cache_read_input_tokens"] = 0, ["output_tokens"] = 10 };
    JsonObject Line(JsonObject block) => new()
    {
        ["type"] = "assistant",
        ["message"] = new JsonObject { ["id"] = id, ["model"] = "claude-sonnet-5-5", ["role"] = "assistant", ["content"] = new JsonArray(block), ["usage"] = usage.DeepClone() },
        ["parent_tool_use_id"] = null
    };

    if (partial)
        Emit(StreamEvent(new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = id, ["role"] = "assistant", ["content"] = new JsonArray() } }));
    var index = 0;
    if (!string.IsNullOrEmpty(text))
    {
        if (partial)
        {
            Emit(StreamEvent(new JsonObject { ["type"] = "content_block_start", ["index"] = index, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } }));
            foreach (var piece in Pieces(text))
            {
                Emit(StreamEvent(new JsonObject { ["type"] = "content_block_delta", ["index"] = index, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = piece } }));
                if (deltaMs > 0)
                    Thread.Sleep(deltaMs);
            }
        }

        Emit(Line(new JsonObject { ["type"] = "text", ["text"] = text }));
        if (partial)
            Emit(StreamEvent(new JsonObject { ["type"] = "content_block_stop", ["index"] = index }));
        index++;
    }

    if (toolName != null)
    {
        var block = new JsonObject { ["type"] = "tool_use", ["id"] = $"toolu_fake_{messageCounter}", ["name"] = toolName, ["input"] = new JsonObject() };
        if (partial)
            Emit(StreamEvent(new JsonObject { ["type"] = "content_block_start", ["index"] = index, ["content_block"] = block.DeepClone() }));
        Emit(Line(block));
        if (partial)
            Emit(StreamEvent(new JsonObject { ["type"] = "content_block_stop", ["index"] = index }));
    }

    beforeStop?.Invoke();
    if (partial)
    {
        Emit(StreamEvent(new JsonObject { ["type"] = "message_delta", ["delta"] = new JsonObject { ["stop_reason"] = stopReason }, ["usage"] = usage.DeepClone() }));
        Emit(StreamEvent(new JsonObject { ["type"] = "message_stop" }));
    }
}

// Cada escenario devuelve el código de salida; el resultado se escribe como json o como stream según --output-format.
int Reply(JsonObject result, int exitCode = 0, params JsonObject[] before)
{
    if (stream)
    {
        Emit(Init());
        foreach (var message in before)
            Emit(message);
        // Con mensajes parciales, el texto del result llega antes como el último mensaje del asistente (sin ellos, como hasta ahora: solo el result).
        if (partial && !(result["is_error"]?.GetValue<bool>() ?? false) && result["result"]?.GetValue<string>() is { Length: > 0 } answer)
            EmitMessage(answer, null, "end_turn");
        Emit(result);
    }
    else
    {
        Console.Out.Write(result.ToJsonString());
        Console.Out.Flush();
    }

    return exitCode;
}

int Run()
{
    var name = scenario.Split(':')[0];
    var argument = scenario.Contains(':') ? scenario[(scenario.IndexOf(':') + 1)..] : "";
    switch (name)
    {
        case "success":
            return Reply(Result("FAKE-OK: " + (stdin.Length > 40 ? stdin[..40] : stdin).ReplaceLineEndings(" ")));
        case "echo":
            return Reply(Result($"LEN={stdin.Length};SHA={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stdin)))}"));
        case "text":
            return Reply(Result(argument));
        case "quota":
            return Reply(Result("Claude AI usage limit reached|1794067200", isError: true, subtype: "success"), exitCode: 1);
        case "transient":
            return Reply(Result("API Error: 529 Overloaded. Please try again.", isError: true, apiStatus: 529, subtype: "success"), exitCode: 1);
        case "transient-once":
            {
                // Falla la primera vez y acierta la segunda (marca en un fichero junto al log).
                var flag = (logPath ?? Path.GetTempFileName()) + ".once";
                if (!File.Exists(flag))
                {
                    File.WriteAllText(flag, "x");
                    return Reply(Result("API Error: 529 Overloaded. Please try again.", isError: true, apiStatus: 529, subtype: "success"), exitCode: 1);
                }

                return Reply(Result("FAKE-OK-AFTER-RETRY"));
            }
        case "auth":
            return Reply(Result("Invalid API key · Please run /login", isError: true, apiStatus: 401, subtype: "success"), exitCode: 1);
        case "maxturns":
            return Reply(Result("", isError: true, subtype: "error_max_turns", turns: 11), exitCode: 1);
        case "budget":
            return Reply(Result("", isError: true, subtype: "error_max_budget_usd"), exitCode: 1);
        case "bad-then-text":
            {
                // La primera llamada devuelve una etiqueta de herramienta mal formada y las siguientes el texto del argumento (marca junto al log).
                var flag = (logPath ?? Path.GetTempFileName()) + ".badthen";
                if (!File.Exists(flag))
                {
                    File.WriteAllText(flag, "x");
                    return Reply(Result("Voy a leerlo.\n<tool name=\"read_file\">{path: a.txt}</tool>"));
                }

                return Reply(Result(argument));
            }
        case "toolloop":
            {
                // Modo de etiquetas: sin resultado de herramienta en la conversación pide la herramienta; con él, responde con lo que le devolvieron.
                var marker2 = "[tool result: echo]\n";
                var at = stdin.IndexOf(marker2, StringComparison.Ordinal);
                if (at < 0)
                    return Reply(Result("Voy a llamar a la herramienta.\n<tool name=\"echo\">{\"text\": \"hola\"}</tool>"));
                var after = stdin[(at + marker2.Length)..];
                return Reply(Result("TOOL-LOOP-DONE " + after.Split('\n')[0].Trim()));
            }
        case "narrate":
            {
                // Herramienta propia de Claude Code: un mensaje con narración y un Read (stop_reason tool_use), su resultado y el mensaje final.
                Emit(Init());
                EmitMessage("Voy a mirar el fichero.", "Read", "tool_use");
                Emit(new JsonObject
                {
                    ["type"] = "user",
                    ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = $"toolu_fake_{messageCounter}", ["content"] = "contenido", ["is_error"] = false }) },
                    ["parent_tool_use_id"] = null
                });
                var answer = argument.Length > 0 ? argument : "FAKE-NARRATED";
                EmitMessage(answer, null, "end_turn");
                Emit(Result(answer, turns: 2));
                return 0;
            }
        case "partial-fail":
            {
                // Empieza a escribir y el proceso cae sin result: un fallo transitorio DESPUÉS de haber emitido texto (sin parciales, antes de emitir nada).
                Emit(Init());
                if (partial)
                {
                    Emit(StreamEvent(new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = "msg_fake_cut", ["role"] = "assistant", ["content"] = new JsonArray() } }));
                    Emit(StreamEvent(new JsonObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } }));
                    foreach (var piece in Pieces("Texto que empieza bien y "))
                        Emit(StreamEvent(new JsonObject { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = piece } }));
                }

                Console.Error.Write("API Error: 529 Overloaded. Please try again.");
                return 1;
            }
        case "drip":
            {
                // Texto largo y lento (n piezas de una palabra, ms entre ellas) para cancelar a mitad; el pid va al fichero de procesos del log.
                if (!string.IsNullOrEmpty(logPath))
                    File.AppendAllText(logPath + ".pids", Environment.ProcessId + "\n");
                var parts = argument.Split(':');
                var count = int.TryParse(parts[0], out var n) ? n : 50;
                var pause = parts.Length > 1 && int.TryParse(parts[1], out var ms2) ? ms2 : 200;
                var text = string.Concat(Enumerable.Range(0, count).Select(i => $"palabra{i} "));
                deltaChars = "palabra0 ".Length;
                deltaMs = pause;
                return Reply(Result(text));
            }
        case "empty":
            return Reply(Result(""));
        case "invalid":
            Console.Out.Write("this is not json");
            return 0;
        case "crash":
            Console.Error.Write("boom: something broke in claude");
            return 3;
        case "timeout":
            Thread.Sleep(TimeSpan.FromSeconds(120));
            return Reply(Result("late"));
        case "slow":
            Thread.Sleep(int.TryParse(argument, out var ms) ? ms : 500);
            return Reply(Result("FAKE-SLOW"));
        case "turns":
            {
                // n mensajes del asistente con una tool cada uno y luego el resultado; sin pausa larga: el monitor debe cortar al pasarse.
                var count = int.TryParse(argument, out var n) ? n : 3;
                var messages = Enumerable.Range(0, count).Select(i => ToolUse(i % 2 == 0 ? "Read" : "mcp__graph__graph_search")).ToArray();
                Emit(Init());
                foreach (var message in messages)
                {
                    Emit(message);
                    Thread.Sleep(30);
                }

                Thread.Sleep(2000);
                Emit(Text("done"));
                Emit(Result("FAKE-TURNS-DONE", turns: count + 1));
                return 0;
            }
        case "tools":
            return Reply(Result("FAKE-TOOLS", turns: 4), 0, ToolUse("Read"), ToolUse("mcp__graph__graph_search"), ToolUse("Read"), Text("fin"));
        case "mcpmissing":
            Emit(new JsonObject { ["type"] = "system", ["subtype"] = "init", ["mcp_servers"] = new JsonArray(), ["tools"] = new JsonArray("Read") });
            Thread.Sleep(2000);
            Emit(Result("should not be reached"));
            return 0;
        case "mcpfailed":
            Emit(Init(("graph", "failed")));
            Thread.Sleep(2000);
            Emit(Result("should not be reached"));
            return 0;
        case "mcpok":
            Emit(Init(("graph", "connected")));
            Emit(ToolUse("mcp__graph__graph_search"));
            Emit(Result("FAKE-MCP-OK", turns: 2));
            return 0;
        case "ratelimit":
            {
                var utilization = double.TryParse(argument, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var u) ? u : 0.5;
                Emit(Init());
                Emit(RateLimit(utilization));
                Thread.Sleep(2000);
                Emit(Text("ok"));
                Emit(Result("FAKE-RATELIMIT-PASSED"));
                return 0;
            }
        case "resume":
            {
                // OnMaxTurns ResumeForAnswer: con --session-id guarda una sesión falsa y hace n idas y vueltas con herramientas (cada mensaje en dos
                // líneas con el mismo id y el mismo usage, como el stream real) hasta que el monitor lo mata; con --resume responde con texto si la sesión existe.
                var configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
                var resumeId = ArgValue("--resume");
                var sessionId = resumeId ?? ArgValue("--session-id");
                var sessionFile = sessionId == null ? null : Path.Combine(configDir, "projects", "fake-project", sessionId + ".jsonl");
                if (resumeId != null)
                {
                    if (sessionFile == null || !File.Exists(sessionFile))
                        return Reply(Result($"No conversation found with session ID: {resumeId}", isError: true, subtype: "error_during_execution"), exitCode: 1);
                    return Reply(Result("FAKE-RESUMED"), 0, Text("respuesta final"));
                }

                if (sessionFile != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(sessionFile)!);
                    File.WriteAllText(sessionFile, "{}\n");
                }

                // «resume:N:cli»: tras N idas y vueltas corta el propio CLI (result error_max_turns) en vez de esperar a que lo mate el monitor.
                var parts = argument.Split(':');
                var count = int.TryParse(parts[0], out var rounds) ? rounds : 8;
                var cliCut = parts.Length > 1 && parts[1] == "cli";
                Emit(Init());
                for (var i = 0; i < count; i++)
                {
                    var usage = new JsonObject { ["input_tokens"] = 2, ["cache_creation_input_tokens"] = 100, ["cache_read_input_tokens"] = 1000, ["output_tokens"] = 10 };
                    foreach (var block in new JsonNode[]
                    {
                        new JsonObject { ["type"] = "thinking", ["thinking"] = "", ["signature"] = "x" },
                        new JsonObject { ["type"] = "tool_use", ["id"] = $"toolu_{i}", ["name"] = "Read", ["input"] = new JsonObject { ["file_path"] = $"f{i}.txt" } }
                    })
                    {
                        Emit(new JsonObject
                        {
                            ["type"] = "assistant",
                            ["message"] = new JsonObject { ["id"] = $"msg_{i}", ["model"] = "claude-sonnet-5-5", ["role"] = "assistant", ["content"] = new JsonArray(block), ["usage"] = usage.DeepClone() }
                        });
                    }

                    Emit(new JsonObject
                    {
                        ["type"] = "user",
                        ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = $"toolu_{i}", ["content"] = $"contenido {i}", ["is_error"] = false }) }
                    });
                    Thread.Sleep(30);
                }

                if (cliCut)
                {
                    Emit(Result("", isError: true, subtype: "error_max_turns", turns: count));
                    return 1;
                }

                Thread.Sleep(5000);
                Emit(Result("should not be reached"));
                return 0;
            }
        case "session":
            {
                // SessionMode Conversation: --session-id guarda una sesión falsa (un contador de ejecuciones); --resume exige que exista y, como el CLI real,
                // devuelve un total_cost_usd ACUMULADO de la sesión (0,01 por ejecución). El resto de lo visto (argumentos, stdin) va al log como siempre.
                var configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
                var resumeId = ArgValue("--resume");
                var sessionId = resumeId ?? ArgValue("--session-id");
                if (sessionId == null)
                    return Reply(Result("session scenario without a session id", isError: true, subtype: "error_during_execution"), exitCode: 1);
                var sessionFile = Path.Combine(configDir, "projects", "fake-project", sessionId + ".jsonl");
                var runs = 0;
                if (resumeId != null)
                {
                    if (!File.Exists(sessionFile))
                        return Reply(Result($"No conversation found with session ID: {resumeId}", isError: true, subtype: "error_during_execution"), exitCode: 1);
                    runs = File.ReadAllLines(sessionFile).Length;
                }

                runs++;
                Directory.CreateDirectory(Path.GetDirectoryName(sessionFile)!);
                File.AppendAllText(sessionFile, "{}\n");
                return Reply(Result($"SESSION-OK run {runs}", cost: 0.01 * runs));
            }
        case "ask":
            {
                // Suspensión genérica + SessionMode Conversation: la ejecución nueva (--session-id) guarda la sesión y pregunta con la etiqueta
                // <request_user_input>; la reanudación (--resume) exige la sesión y responde con lo que llegó por stdin (solo la respuesta).
                var configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
                var resumeId = ArgValue("--resume");
                var sessionId = resumeId ?? ArgValue("--session-id");
                if (sessionId == null)
                    return Reply(Result("ask scenario without a session id", isError: true, subtype: "error_during_execution"), exitCode: 1);
                var sessionFile = Path.Combine(configDir, "projects", "fake-project", sessionId + ".jsonl");
                if (resumeId != null)
                {
                    if (!File.Exists(sessionFile))
                        return Reply(Result($"No conversation found with session ID: {resumeId}", isError: true, subtype: "error_during_execution"), exitCode: 1);
                    return Reply(Result("FINAL: " + stdin.Trim()));
                }

                Directory.CreateDirectory(Path.GetDirectoryName(sessionFile)!);
                File.AppendAllText(sessionFile, "{}\n");
                return Reply(Result("<request_user_input>{\"question\": \"¿Qué módulo?\", \"options\": [\"Billing\", \"Orders\"]}</request_user_input>"));
            }
        case "sections-batch":
            return Reply(Result(SectionsBatch(stdin)));
        case "sections-final":
            return Reply(Result(SectionsFinal(stdin)));
        default:
            return Reply(Result("unknown scenario " + scenario));
    }
}

static string SectionsBatch(string user)
{
    var code = System.Text.RegularExpressions.Regex.Match(user, @"tanda T(?<c>\d\d)").Groups["c"].Value;
    var ids = System.Text.RegularExpressions.Regex.Matches(user, @"=== SUBSISTEMA: (?<n>.+?) \(id: (?<id>[^,)]+)")
        .Select(m => (Name: m.Groups["n"].Value, Id: m.Groups["id"].Value)).ToList();
    var text = new StringBuilder("## CASOS\n");
    for (var i = 0; i < ids.Count; i++)
    {
        text.Append($"### T{code}-FUN-{i + 1:000} · Gestionar {ids[i].Name}\n- **Actor**: Usuario\n- **Objetivo/beneficio**: Gestionar {ids[i].Name}\n");
        text.Append($"- **Reglas**:\n  - Si hay {ids[i].Id} entonces se muestra (1).\n  - Si falta {ids[i].Id} entonces falla (2).\n  - Si es nuevo entonces se avisa (3). Ver RN-001.\n");
        text.Append($"- **Efectos**: ninguno\n- **Evidencia**: `src/{ids[i].Id}.cs:1`\n\n");
    }

    text.Append($"## REGLAS\n- **T{code}-RN-001** · Si x entonces y · 5 `r.cs:1`\n");
    text.Append($"## DATOS\n### Datos del tema {code}\n- Entidad {code}\n## DIAGRAMAS\n<!-- diagrama seccion=4 -->\n");
    text.Append($"```excalidraw\n{{\"title\":\"Proceso {code}\",\"direction\":\"LR\",\"nodes\":[{{\"id\":\"a\",\"label\":\"Inicio\"}},{{\"id\":\"b\",\"label\":\"Fin\"}}],\"edges\":[{{\"from\":\"a\",\"to\":\"b\"}}]}}\n```\n");
    text.Append($"## DEFECTOS\n- **T{code}-SEG-001 · P1** [funcional] defecto de la parte {code}, `a.cs:1`\n");
    return text.ToString();
}

static string SectionsFinal(string user)
{
    var text = new StringBuilder("## 1. Resumen del sistema y alcance\nResumen.\n## 2. Actores y roles\nActores.\n## 3. Mapa de capacidades\nMapa.\n");
    text.Append("## 5. Reglas de negocio transversales\n- **G-RN-001** · Si g entonces h · 3 `g.cs:1`\n");
    text.Append("## 7. Pantallas, listados y comunicaciones\nPantallas.\n## 8. Integraciones y procesos\nIntegraciones.\n## 9. Condiciones y límites operativos\nLímites.\n");
    text.Append("## 10. Comportamientos no deseados\n- **G-SEG-001 · P1** Efecto de negocio, `a.cs:1` (ver T01-SEG-001)\n## 11. Glosario\nGlosario.\n## 12. Cobertura\n");
    text.Append(user.Contains("Partes cuya redacción falló", StringComparison.Ordinal) ? "Hay capacidades sin explicar.\n" : "Todo explicado.\n");
    text.Append("## DIAGRAMAS\n<!-- diagrama seccion=6 -->\n```excalidraw\n{\"title\":\"Datos\",\"direction\":\"TB\",\"nodes\":[{\"id\":\"x\",\"label\":\"Cliente\"},{\"id\":\"y\",\"label\":\"Pedido\"}],\"edges\":[{\"from\":\"x\",\"to\":\"y\"}]}\n```\n");
    text.Append("## DUPLICADOS\n```json\n{\"casos\":[{\"conservar\":\"T01-FUN-001\",\"absorber\":[\"T02-FUN-001\"]}],\"reglas\":[]}\n```\n<!-- analysis-meta: health=Amber -->\n");
    return text.ToString();
}

var code = Run();
Log(DateTimeOffset.UtcNow);
return code;
