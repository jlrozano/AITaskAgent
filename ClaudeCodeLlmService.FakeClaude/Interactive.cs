using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// "claude" falso, modo --input-format stream-json con un servidor MCP en proceso (type "sdk"): habla el protocolo de control como el CLI real
// 2.1.325 (sonda del 2026-11-16) lo justo para probar el proveedor. Handshake MCP al arrancar (initialize, notifications/initialized, tools/list),
// system/init con las herramientas mcp__<servidor>__<tool>, lee el mensaje de usuario, emite las tools/call y las líneas assistant/user del stream,
// el result y session_state_changed idle (si CLAUDE_CODE_SDK_READS_SESSION_STATE=1), y sale cuando se le cierra stdin.
// Escenarios (marca [[fake:...]] en el system prompt o en el mensaje):
//   ip-call[:tool][:empty]  una llamada (por defecto la primera herramienta) con {"key":"alfa"}; ":empty" deja vacía la respuesta final.
//   ip-parallel[:force]      dos llamadas (alfa, beta) de la primera herramienta: a la vez si es de solo lectura (readOnlyHint) o con ":force"; si no, en serie.
//   ip-hang                  hace el handshake y no responde nunca (para el timeout).
//   ip-naming                como un modelo que sigue las instrucciones al pie de la letra: si el system prompt nombra la primera herramienta con su
//                            prefijo (`mcp__<servidor>__<tool>`) la llama así; si no, la llama primero por el nombre sin prefijo, recibe el error de
//                            herramienta inexistente del CLI (sin tools/call) y reintenta con el prefijo.
//   ip-runaway[:n]           llama n veces (12 por defecto) a la primera herramienta, una tras otra, sin hacer caso de lo que conteste.
//   ip-rounds[:n]            lo mismo con 2 por defecto (una ronda del framework por llamada); la respuesta final lista lo que vio en cada una.
//   ip-mixed:<ruta>          primero un Read de serie de <ruta> (lo ejecuta el falso, con hooks) y después una llamada a la primera herramienta.
// Cada tanda de llamadas va precedida de un bloque de texto del asistente («PRE <claves>») en el mismo mensaje; cada mensaje del asistente tiene su id
// y su uso, y el result suma el uso de todos los mensajes (como el real). El texto de un resultado es la unión de todos sus bloques de texto.
// Con request_user_input los argumentos llevan además "question".
//   hk-read:<ruta>           una llamada a Read con {"file_path": <ruta>} (sin servidor en proceso): lee el fichero de verdad y devuelve
//                            "HK-OK | <lo que vio el modelo>" (con " | context=<texto>" si un hook añadió contexto).
// Hooks (sonda del 2026-11-16): si llega un control_request "initialize" con "hooks", contesta success con hooks_applied (false si
// FAKE_CLAUDE_HOOKS_APPLIED=false; error si FAKE_CLAUDE_INIT_ERROR tiene texto) y un campo "account" falso; antes y después de cada herramienta
// (Read de hk-read y las del servidor en proceso) envía un hook_callback por cada matcher que case (misma regla que el CLI: vacío/"*" = todas,
// solo letras/dígitos/_/-/espacio/,/| = nombres exactos, si no expresión regular) y obedece: permissionDecision "deny" (no ejecuta; error
// "PreToolUse:<tool> hook error: <motivo>"), updatedInput, updatedToolOutput y additionalContext. Una respuesta de error cuenta como vacía.
// Con --session-id guarda una sesión falsa en CLAUDE_CONFIG_DIR; con --resume exige que exista (si no, result de error y código 1).
// Con --include-partial-messages cada mensaje del asistente va además en líneas stream_event (message_start, bloques con sus deltas de texto en piezas de
// FAKE_CLAUDE_DELTA_CHARS caracteres, message_delta con stop_reason, message_stop), como 2.1.325.
internal static class FakeInteractive
{
    private static bool _partial;
    private static int _deltaChars = 7;

    private static readonly Lock WriteLock = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> Waiting = new();
    private static readonly BlockingCollection<JsonObject> UserMessages = new();
    private static readonly TaskCompletionSource StdinEof = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int _rpcId;
    private static JsonObject? _hookConfig;
    private static readonly JsonArray HookLog = new();
    private static long _initializedAtMs = -1;
    private static int _messages;
    private static readonly HashSet<string> MessageIds = [];

    public static int Run(string[] args)
    {
        var started = DateTimeOffset.UtcNow;
        _partial = args.Contains("--include-partial-messages");
        if (int.TryParse(Environment.GetEnvironmentVariable("FAKE_CLAUDE_DELTA_CHARS"), out var deltaChars) && deltaChars > 0)
            _deltaChars = deltaChars;
        string? Arg(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var logPath = Environment.GetEnvironmentVariable("FAKE_CLAUDE_LOG");
        if (!string.IsNullOrEmpty(logPath))
            Append(logPath + ".pids", Environment.ProcessId + "\n");

        var systemFile = Arg("--system-prompt-file") ?? Arg("--append-system-prompt-file");
        var systemText = systemFile != null && File.Exists(systemFile) ? File.ReadAllText(systemFile) : null;

        // --mcp-config: ficheros o JSON en línea; el servidor sdk es el que hay que servir por el protocolo de control.
        var mcpValues = new List<string>();
        var mcpIndex = Array.IndexOf(args, "--mcp-config");
        if (mcpIndex >= 0)
            for (var i = mcpIndex + 1; i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal); i++)
                mcpValues.Add(args[i]);
        string? server = null;
        foreach (var value in mcpValues)
        {
            var text = value.TrimStart().StartsWith('{') ? value : File.Exists(value) ? File.ReadAllText(value) : null;
            if (text == null || JsonNode.Parse(text)?["mcpServers"] is not JsonObject servers)
                continue;
            foreach (var (name, entry) in servers)
                if (entry?["type"]?.GetValue<string>() == "sdk")
                    server = name;
        }

        var reader = new Thread(ReadStdin) { IsBackground = true };
        reader.Start();

        var record = new JsonObject
        {
            ["mode"] = "in-process",
            ["args"] = new JsonArray(args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
            ["systemFile"] = systemFile,
            ["systemText"] = systemText,
            ["mcpConfigs"] = new JsonArray(mcpValues.Select(v => (JsonNode?)JsonValue.Create(v.TrimStart().StartsWith('{') ? v : File.Exists(v) ? File.ReadAllText(v) : null)).ToArray()),
            ["server"] = server,
            ["cwd"] = Directory.GetCurrentDirectory(),
            ["envNames"] = new JsonArray(Environment.GetEnvironmentVariables().Keys.Cast<string>().Order(StringComparer.OrdinalIgnoreCase).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
            ["hasAnthropicKey"] = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") != null,
            ["start"] = started.ToString("O"),
            ["pid"] = Environment.ProcessId
        };

        // Handshake MCP: llega al arrancar, sin esperar al mensaje de usuario.
        var tools = new JsonArray();
        var handshake = new JsonArray();
        if (server != null)
        {
            var init = Request(server, "initialize", new JsonObject { ["protocolVersion"] = "2025-11-25", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "claude-code", ["version"] = "fake" } });
            handshake.Add(init.DeepClone());
            handshake.Add(Notify(server, "notifications/initialized").DeepClone());
            var list = Request(server, "tools/list", null);
            handshake.Add(list.DeepClone());
            if (list["mcp_response"]?["result"]?["tools"] is JsonArray listed)
                tools = (JsonArray)listed.DeepClone();
        }

        record["handshake"] = handshake;
        record["toolsListed"] = tools.DeepClone();
        Emit(new JsonObject
        {
            ["type"] = "system",
            ["subtype"] = "init",
            ["tools"] = new JsonArray(tools.Select(t => (JsonNode?)JsonValue.Create($"mcp__{server}__{t?["name"]}")).ToArray()),
            ["mcp_servers"] = server == null ? new JsonArray() : new JsonArray(new JsonObject { ["name"] = server, ["status"] = "connected", ["source"] = "sdk" }),
            ["model"] = "claude-sonnet-5-5",
            ["permissionMode"] = "dontAsk"
        });

        if (!UserMessages.TryTake(out var user, TimeSpan.FromSeconds(30)))
        {
            record["error"] = "no user message";
            Log(logPath, record);
            return 2;
        }

        record["initialize"] = _hookConfig?.DeepClone();
        record["initializedAtMs"] = _initializedAtMs;
        record["userAtMs"] = Clock.ElapsedMilliseconds;
        record["hookCalls"] = HookLog;
        var content = user["message"]?["content"] is JsonValue v ? v.GetValue<string>() : user["message"]?["content"]?.ToJsonString() ?? "";
        record["stdinHead"] = content.Length > 300 ? content[..300] : content;
        record["stdinChars"] = content.Length;
        var scenario = Marker(content) ?? Marker(systemText) ?? "ip-call";
        record["scenario"] = scenario;

        // Sesión falsa, como el escenario "session" del modo normal: un contador de ejecuciones por id.
        var configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        var resumeId = Arg("--resume");
        var sessionId = resumeId ?? Arg("--session-id");
        var runs = 1;
        if (sessionId != null)
        {
            var sessionFile = Path.Combine(configDir, "projects", "fake-project", sessionId + ".jsonl");
            if (resumeId != null && !File.Exists(sessionFile))
            {
                Emit(Result($"No conversation found with session ID: {resumeId}", isError: true, subtype: "error_during_execution"));
                record["end"] = DateTimeOffset.UtcNow.ToString("O");
                Log(logPath, record);
                return 1;
            }

            runs = File.Exists(sessionFile) ? File.ReadAllLines(sessionFile).Length + 1 : 1;
            Directory.CreateDirectory(Path.GetDirectoryName(sessionFile)!);
            File.AppendAllText(sessionFile, "{}\n");
        }

        var parts = scenario.Split(':');
        var calls = new JsonArray();
        record["calls"] = calls;
        string final;
        switch (parts[0])
        {
            case "hk-read":
                final = "HK-OK | " + RunRead(scenario.Length > "hk-read:".Length ? scenario["hk-read:".Length..] : "secret.txt");
                break;
            case "ip-hang":
                Thread.Sleep(TimeSpan.FromSeconds(120));
                return 0;
            case "ip-failfinal":
                {
                    // Una ronda de llamadas y después el resultado en error: la invocación FINAL del turno falla.
                    var tool = tools.FirstOrDefault()?["name"]?.GetValue<string>() ?? "none";
                    RunCalls(server!, [(tool, "k0")], together: false, calls);
                    Emit(Result("boom", isError: true, subtype: "error_during_execution"));
                    record["end"] = DateTimeOffset.UtcNow.ToString("O");
                    Log(logPath, record);
                    return 1;
                }
            case "ip-naming":
                {
                    var tool = tools.FirstOrDefault()?["name"]?.GetValue<string>() ?? "none";
                    var qualified = systemText?.Contains($"`mcp__{server}__{tool}`", StringComparison.Ordinal) == true;
                    record["qualifiedInSystem"] = qualified;
                    if (!qualified)
                        EmitUnknownToolCall(tool);
                    var outcomes = RunCalls(server!, [(tool, "alfa")], together: false, calls);
                    final = $"IP-OK first={(qualified ? "prefixed" : "bare")} | " + string.Join(" | ", outcomes);
                    break;
                }
            case "ip-runaway":
            case "ip-rounds":
                {
                    var tool = tools.FirstOrDefault()?["name"]?.GetValue<string>() ?? "none";
                    var count = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : parts[0] == "ip-rounds" ? 2 : 12;
                    var outcomes = new List<string>();
                    for (var i = 0; i < count; i++)
                        outcomes.AddRange(RunCalls(server!, [(tool, "k" + i)], together: false, calls));
                    final = $"IP-OK {parts[0][3..]} | " + string.Join(" | ", outcomes);
                    break;
                }
            case "ip-mixed":
                {
                    var tool = tools.FirstOrDefault()?["name"]?.GetValue<string>() ?? "none";
                    var read = RunRead(scenario.Length > "ip-mixed:".Length ? scenario["ip-mixed:".Length..] : "secret.txt");
                    var outcomes = RunCalls(server!, [(tool, "alfa")], together: false, calls);
                    final = "IP-OK mixed | Read=" + read + " | " + string.Join(" | ", outcomes);
                    break;
                }
            case "ip-parallel":
                {
                    var tool = tools.FirstOrDefault()?["name"]?.GetValue<string>() ?? "none";
                    var readOnly = tools.FirstOrDefault()?["annotations"]?["readOnlyHint"]?.GetValue<bool>() == true;
                    var together = readOnly || parts.Skip(1).Contains("force");
                    record["together"] = together;
                    var outcomes = RunCalls(server!, [(tool, "alfa"), (tool, "beta")], together, calls);
                    final = $"IP-OK run {runs} | " + string.Join(" | ", outcomes);
                    break;
                }
            default:
                {
                    var tool = parts.Length > 1 && parts[1] is { Length: > 0 } named && named != "empty" ? named : tools.FirstOrDefault()?["name"]?.GetValue<string>() ?? "none";
                    var outcomes = RunCalls(server!, [(tool, "alfa")], together: false, calls);
                    final = parts.Contains("empty") ? "" : $"IP-OK run {runs} | " + string.Join(" | ", outcomes);
                    break;
                }
        }

        var finalId = NextMessageId();
        StartMessage(finalId);
        TextDeltas(0, final);
        Emit(new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject { ["id"] = finalId, ["model"] = "claude-sonnet-5-5", ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = final }), ["usage"] = Usage() },
            ["parent_tool_use_id"] = null
        });
        BlockStop(0);
        EndMessage("end_turn");
        Emit(Result(final, cost: 0.01 * runs, sessionId: sessionId));
        if (Environment.GetEnvironmentVariable("CLAUDE_CODE_SDK_READS_SESSION_STATE") == "1")
            Emit(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "idle", ["sdk_host_only"] = true });

        // Como el real: con stdin abierto no termina; sale al cerrarse.
        var closed = StdinEof.Task.Wait(TimeSpan.FromSeconds(60));
        record["stdinClosedAfterResult"] = closed;
        record["resultAtMs"] = Clock.ElapsedMilliseconds;
        record["end"] = DateTimeOffset.UtcNow.ToString("O");
        Log(logPath, record);
        return closed ? 0 : 4;
    }

    /// <summary>Emite las llamadas (las líneas assistant tool_use, las tools/call y los tool_result del stream) y devuelve "tool=texto (is_error=x)" de cada una.</summary>
    private static List<string> RunCalls(string server, List<(string Tool, string Key)> plan, bool together, JsonArray log)
    {
        var uses = plan.Select((p, i) => (p.Tool, p.Key, UseId: $"toolu_fake_{log.Count + i}")).ToList();
        // El modelo pide todas en el mismo mensaje: una línea assistant por bloque (el texto primero), con el mismo id.
        var messageId = NextMessageId();
        var pre = "PRE " + string.Join(",", uses.Select(u => u.Key));
        StartMessage(messageId);
        TextDeltas(0, pre);
        Emit(new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject
            {
                ["id"] = messageId, ["model"] = "claude-sonnet-5-5", ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = pre }),
                ["usage"] = Usage()
            },
            ["parent_tool_use_id"] = null
        });
        BlockStop(0);
        var blockIndex = 1;
        foreach (var use in uses)
        {
            ToolBlockStart(blockIndex, use.UseId, $"mcp__{server}__{use.Tool}");
            Emit(new JsonObject
            {
                ["type"] = "assistant",
                ["message"] = new JsonObject
                {
                    ["id"] = messageId, ["model"] = "claude-sonnet-5-5", ["role"] = "assistant",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = use.UseId, ["name"] = $"mcp__{server}__{use.Tool}", ["input"] = Arguments(use.Tool, use.Key) }),
                    ["usage"] = Usage()
                },
                ["parent_tool_use_id"] = null
            });
            BlockStop(blockIndex++);
        }

        EndMessage("tool_use");

        var entries = new JsonObject[uses.Count];
        var results = new string[uses.Count];
        void One(int i)
        {
            var use = uses[i];
            var entry = new JsonObject { ["name"] = use.Tool, ["key"] = use.Key, ["useId"] = use.UseId, ["sentMs"] = Clock.ElapsedMilliseconds };
            var qualified = $"mcp__{server}__{use.Tool}";
            var arguments = Arguments(use.Tool, use.Key);
            var pre = Before(qualified, arguments, use.UseId);
            string text;
            bool isError;
            if (pre.Deny is { } denied)
            {
                text = $"PreToolUse:{qualified} hook error: {denied}";
                isError = true;
            }
            else
            {
                arguments = pre.Input ?? arguments;
                var response = Request(server, "tools/call", new JsonObject
                {
                    ["name"] = use.Tool,
                    ["arguments"] = arguments.DeepClone(),
                    ["_meta"] = new JsonObject { ["claudecode/toolUseId"] = use.UseId, ["progressToken"] = i + 2 }
                });
                entry["answeredMs"] = Clock.ElapsedMilliseconds;
                var mcp = response["mcp_response"];
                text = mcp?["result"]?["content"] is JsonArray blocks && blocks.Count > 0
                    ? string.Join("\n", blocks.Select(b => b?["text"]?.GetValue<string>() ?? ""))
                    : mcp?["error"]?["message"]?.GetValue<string>() ?? response.ToJsonString();
                isError = mcp?["result"]?["isError"]?.GetValue<bool>() == true || mcp?["error"] != null || response["subtype"]?.GetValue<string>() == "error";
                if (!isError)
                {
                    var post = After(qualified, arguments, new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), use.UseId);
                    if (post.Output?[0]?["text"]?.GetValue<string>() is { } replaced)
                        text = replaced;
                    if (post.Context != null)
                        text += " | context=" + post.Context;
                }
            }
            entry["text"] = text;
            entry["isError"] = isError;
            entries[i] = entry;
            results[i] = $"{use.Tool}={text} (is_error={isError.ToString().ToLowerInvariant()})";
            Emit(new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject { ["tool_use_id"] = use.UseId, ["type"] = "tool_result", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["is_error"] = isError })
                },
                ["parent_tool_use_id"] = null
            });
        }

        if (together)
            Task.WaitAll([.. uses.Select((_, i) => Task.Run(() => One(i)))]);
        else
            for (var i = 0; i < uses.Count; i++)
                One(i);

        foreach (var entry in entries)
            log.Add(entry);
        return [.. results];
    }

    private static JsonObject Arguments(string tool, string key) => tool == "request_user_input"
        ? new JsonObject { ["key"] = key, ["question"] = "¿Qué módulo?" }
        : new JsonObject { ["key"] = key };

    private static string NextMessageId()
    {
        var id = "msg_fake_" + Interlocked.Increment(ref _messages);
        lock (MessageIds)
            MessageIds.Add(id);
        return id;
    }

    /// <summary>Una llamada por el nombre sin prefijo: el CLI no la conoce, no pregunta al servidor y devuelve su error de herramienta inexistente.</summary>
    private static void EmitUnknownToolCall(string tool)
    {
        var id = NextMessageId();
        StartMessage(id);
        ToolBlockStart(0, "toolu_fake_bare", tool);
        Emit(new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject
            {
                ["id"] = id, ["model"] = "claude-sonnet-5-5", ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = "toolu_fake_bare", ["name"] = tool, ["input"] = new JsonObject { ["key"] = "alfa" } }),
                ["usage"] = Usage()
            },
            ["parent_tool_use_id"] = null
        });
        BlockStop(0);
        EndMessage("tool_use");
        Emit(new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["tool_use_id"] = "toolu_fake_bare", ["type"] = "tool_result", ["content"] = $"<tool_use_error>Error: No such tool available: {tool}</tool_use_error>", ["is_error"] = true })
            },
            ["parent_tool_use_id"] = null
        });
    }

    /// <summary>hk-read: una llamada a Read con hooks antes y después; devuelve lo que vería el modelo.</summary>
    private static string RunRead(string path)
    {
        const string useId = "toolu_fake_read";
        JsonObject input = new() { ["file_path"] = path };
        var id = NextMessageId();
        StartMessage(id);
        ToolBlockStart(0, useId, "Read");
        Emit(new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject
            {
                ["id"] = id, ["model"] = "claude-sonnet-5-5", ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = useId, ["name"] = "Read", ["input"] = input.DeepClone() }),
                ["usage"] = Usage()
            },
            ["parent_tool_use_id"] = null
        });
        BlockStop(0);
        EndMessage("tool_use");

        var pre = Before("Read", input, useId);
        string seen;
        var isError = false;
        if (pre.Deny is { } denied)
        {
            seen = $"PreToolUse:Read hook error: {denied}";
            isError = true;
        }
        else
        {
            input = pre.Input ?? input;
            var file = input["file_path"]?.GetValue<string>() ?? "";
            var content = File.Exists(file) ? File.ReadAllText(file) : "<missing>";
            var lines = content.Split('\n').Length;
            var output = new JsonObject
            {
                ["type"] = "text",
                ["file"] = new JsonObject { ["filePath"] = file, ["content"] = content, ["numLines"] = lines, ["startLine"] = 1, ["totalLines"] = lines }
            };
            var post = After("Read", input, output, useId);
            var shown = post.Output?["file"]?["content"]?.GetValue<string>() ?? content;
            seen = string.Join("\n", shown.Split('\n').Select((line, i) => $"{i + 1}\t{line}"));
            if (post.Context != null)
                seen += " | context=" + post.Context;
        }

        Emit(new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["tool_use_id"] = useId, ["type"] = "tool_result", ["content"] = seen, ["is_error"] = isError })
            },
            ["parent_tool_use_id"] = null
        });
        return seen;
    }

    /// <summary>Los PreToolUse que casan con la herramienta: el primer deny gana; si no, el último updatedInput.</summary>
    private static (string? Deny, JsonObject? Input) Before(string tool, JsonObject input, string useId)
    {
        string? deny = null;
        JsonObject? updated = null;
        foreach (var output in CallHooks("PreToolUse", tool, new JsonObject
                 {
                     ["session_id"] = "fake-session", ["hook_event_name"] = "PreToolUse", ["tool_name"] = tool, ["tool_input"] = input.DeepClone(), ["tool_use_id"] = useId
                 }, useId))
        {
            var specific = output["hookSpecificOutput"];
            if (deny == null && specific?["permissionDecision"]?.GetValue<string>() == "deny")
                deny = specific["permissionDecisionReason"]?.GetValue<string>() ?? "denied";
            if (specific?["updatedInput"] is JsonObject changed)
                updated = (JsonObject)changed.DeepClone();
        }

        return (deny, updated);
    }

    /// <summary>Los PostToolUse que casan: el último updatedToolOutput y los additionalContext unidos.</summary>
    private static (JsonNode? Output, string? Context) After(string tool, JsonObject input, JsonNode response, string useId)
    {
        JsonNode? replaced = null;
        var contexts = new List<string>();
        foreach (var output in CallHooks("PostToolUse", tool, new JsonObject
                 {
                     ["session_id"] = "fake-session", ["hook_event_name"] = "PostToolUse", ["tool_name"] = tool, ["tool_input"] = input.DeepClone(),
                     ["tool_response"] = response.DeepClone(), ["tool_use_id"] = useId
                 }, useId))
        {
            var specific = output["hookSpecificOutput"];
            if (specific?["updatedToolOutput"] is { } node)
                replaced = node.DeepClone();
            if (specific?["additionalContext"]?.GetValue<string>() is { Length: > 0 } context)
                contexts.Add(context);
        }

        return (replaced, contexts.Count > 0 ? string.Join(" ", contexts) : null);
    }

    /// <summary>Un hook_callback por cada callback de cada matcher que case, uno tras otro; devuelve las respuestas de éxito.</summary>
    private static List<JsonObject> CallHooks(string hookEvent, string? tool, JsonObject input, string toolUseId)
    {
        var outputs = new List<JsonObject>();
        if (_hookConfig?[hookEvent] is not JsonArray matchers)
            return outputs;
        foreach (var matcher in matchers.OfType<JsonObject>())
        {
            var pattern = matcher["matcher"]?.GetValue<string>();
            if (tool != null && !Matches(pattern, tool))
                continue;
            foreach (var id in (matcher["hookCallbackIds"] as JsonArray ?? []).Select(n => n?.GetValue<string>()))
            {
                var answer = Control(new JsonObject { ["subtype"] = "hook_callback", ["callback_id"] = id, ["input"] = input.DeepClone(), ["tool_use_id"] = toolUseId });
                var ok = answer["subtype"]?.GetValue<string>() == "success";
                lock (HookLog)
                    HookLog.Add(new JsonObject { ["event"] = hookEvent, ["callbackId"] = id, ["tool"] = tool, ["ok"] = ok, ["answer"] = answer.DeepClone() });
                if (ok && answer["response"] is JsonObject response)
                    outputs.Add(response);
            }
        }

        return outputs;
    }

    /// <summary>La regla del matcher de Claude Code (docs de hooks, «Matcher patterns»).</summary>
    private static bool Matches(string? pattern, string tool)
    {
        if (string.IsNullOrEmpty(pattern) || pattern == "*")
            return true;
        if (pattern.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ' ' or ',' or '|'))
            return pattern.Split('|', ',').Select(p => p.Trim()).Contains(tool, StringComparer.Ordinal);
        return Regex.IsMatch(tool, pattern);
    }

    /// <summary>Envía un control_request y espera su control_response entero (60 s como mucho).</summary>
    private static JsonObject Control(JsonObject request)
    {
        var requestId = Guid.NewGuid().ToString();
        var waiter = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        Waiting[requestId] = waiter;
        Emit(new JsonObject { ["type"] = "control_request", ["request_id"] = requestId, ["request"] = request });
        return waiter.Task.Wait(TimeSpan.FromSeconds(60))
            ? waiter.Task.Result["response"] as JsonObject ?? new JsonObject()
            : new JsonObject { ["subtype"] = "error", ["error"] = "no control_response in 60 s" };
    }

    private static string? Marker(string? text)
    {
        var at = text?.IndexOf("[[fake:", StringComparison.Ordinal) ?? -1;
        if (at < 0)
            return null;
        var end = text!.IndexOf("]]", at, StringComparison.Ordinal);
        return end > at ? text[(at + 7)..end] : null;
    }

    /// <summary>Envía una petición MCP como control_request y espera su control_response (60 s como mucho).</summary>
    private static JsonObject Request(string server, string method, JsonObject? parameters)
    {
        var requestId = Guid.NewGuid().ToString();
        var waiter = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        Waiting[requestId] = waiter;
        var message = new JsonObject { ["method"] = method, ["jsonrpc"] = "2.0", ["id"] = Interlocked.Increment(ref _rpcId) - 1 };
        if (parameters != null)
            message["params"] = parameters;
        Emit(new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = requestId,
            ["request"] = new JsonObject { ["subtype"] = "mcp_message", ["server_name"] = server, ["message"] = message }
        });
        if (!waiter.Task.Wait(TimeSpan.FromSeconds(60)))
            return new JsonObject { ["subtype"] = "error", ["error"] = "no control_response in 60 s" };
        var response = waiter.Task.Result["response"] as JsonObject ?? new JsonObject();
        return response["subtype"]?.GetValue<string>() == "success" ? response["response"] as JsonObject ?? new JsonObject() : response;
    }

    private static JsonObject Notify(string server, string method)
    {
        var requestId = Guid.NewGuid().ToString();
        var waiter = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        Waiting[requestId] = waiter;
        Emit(new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = requestId,
            ["request"] = new JsonObject { ["subtype"] = "mcp_message", ["server_name"] = server, ["message"] = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method } }
        });
        return waiter.Task.Wait(TimeSpan.FromSeconds(60)) ? waiter.Task.Result : new JsonObject { ["error"] = "no control_response" };
    }

    private static void ReadStdin()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        while (input.ReadLine() is { } line)
        {
            if (line.Length == 0)
                continue;
            JsonObject? message;
            try
            {
                message = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }

            switch (message?["type"]?.GetValue<string>())
            {
                case "control_response":
                    if (message["response"]?["request_id"]?.GetValue<string>() is { } id && Waiting.TryRemove(id, out var waiter))
                        waiter.TrySetResult(message);
                    break;
                case "user":
                    UserMessages.Add(message);
                    break;
                case "control_request" when IsInitialize(message):
                    Initialize(message);
                    break;
            }
        }

        StdinEof.TrySetResult();
    }

    /// <summary>Registra los hooks y contesta como el CLI real: success con hooks_applied y un "account" (falso) que el proveedor nunca debe registrar.</summary>
    private static bool IsInitialize(JsonObject message) => message["request"]?["subtype"]?.GetValue<string>() == "initialize";

    private static void Initialize(JsonObject message)
    {
        _hookConfig = message["request"]?["hooks"] as JsonObject;
        _initializedAtMs = Clock.ElapsedMilliseconds;
        var requestId = message["request_id"]?.GetValue<string>() ?? "";
        if (Environment.GetEnvironmentVariable("FAKE_CLAUDE_INIT_ERROR") is { Length: > 0 } error)
        {
            Emit(new JsonObject { ["type"] = "control_response", ["response"] = new JsonObject { ["subtype"] = "error", ["request_id"] = requestId, ["error"] = error } });
            return;
        }

        Emit(new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject
            {
                ["subtype"] = "success",
                ["request_id"] = requestId,
                ["response"] = new JsonObject
                {
                    ["commands"] = new JsonArray(),
                    ["account"] = new JsonObject { ["email"] = "fake-account-secret@example.invalid", ["organization"] = "FakeOrgSecret" },
                    ["hooks_applied"] = Environment.GetEnvironmentVariable("FAKE_CLAUDE_HOOKS_APPLIED") != "false",
                    ["hook_on_failure_supported"] = true,
                    ["claude_code_version"] = "fake"
                }
            }
        });
    }

    private static void Emit(JsonObject message)
    {
        lock (WriteLock)
        {
            Console.Out.Write(message.ToJsonString());
            Console.Out.Write('\n');
            Console.Out.Flush();
        }
    }

    private static void StreamEvent(JsonObject @event)
    {
        if (_partial)
            Emit(new JsonObject { ["type"] = "stream_event", ["event"] = @event, ["session_id"] = "fake-session", ["parent_tool_use_id"] = null, ["uuid"] = Guid.NewGuid().ToString() });
    }

    private static void StartMessage(string id) =>
        StreamEvent(new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = id, ["role"] = "assistant", ["content"] = new JsonArray() } });

    /// <summary>The start of a text block and its deltas (the assistant line of the block and its stop go after, as in the real stream).</summary>
    private static void TextDeltas(int index, string text)
    {
        if (text.Length == 0)
            return;
        StreamEvent(new JsonObject { ["type"] = "content_block_start", ["index"] = index, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } });
        for (var i = 0; i < text.Length; i += _deltaChars)
            StreamEvent(new JsonObject { ["type"] = "content_block_delta", ["index"] = index, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = text.Substring(i, Math.Min(_deltaChars, text.Length - i)) } });
    }

    private static void ToolBlockStart(int index, string id, string name) =>
        StreamEvent(new JsonObject { ["type"] = "content_block_start", ["index"] = index, ["content_block"] = new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = name, ["input"] = new JsonObject() } });

    private static void BlockStop(int index) => StreamEvent(new JsonObject { ["type"] = "content_block_stop", ["index"] = index });

    private static void EndMessage(string stopReason)
    {
        StreamEvent(new JsonObject { ["type"] = "message_delta", ["delta"] = new JsonObject { ["stop_reason"] = stopReason }, ["usage"] = Usage() });
        StreamEvent(new JsonObject { ["type"] = "message_stop" });
    }

    private static JsonObject Usage() => new() { ["input_tokens"] = 2, ["cache_creation_input_tokens"] = 792, ["cache_read_input_tokens"] = 1000, ["output_tokens"] = 40 };

    /// <summary>El uso de todos los mensajes del asistente emitidos (cada id una vez), como el result real.</summary>
    private static int MessageCount()
    {
        lock (MessageIds)
            return Math.Max(1, MessageIds.Count);
    }

    private static JsonObject Result(string text, bool isError = false, string subtype = "success", double cost = 0.0123, string? sessionId = null) => new()
    {
        ["type"] = "result",
        ["subtype"] = subtype,
        ["is_error"] = isError,
        ["duration_ms"] = 1602,
        ["duration_api_ms"] = 1220,
        ["num_turns"] = 2,
        ["result"] = text,
        ["stop_reason"] = "end_turn",
        ["session_id"] = sessionId ?? Guid.NewGuid().ToString(),
        ["total_cost_usd"] = cost,
        ["usage"] = new JsonObject { ["input_tokens"] = 2 * MessageCount(), ["cache_creation_input_tokens"] = 792 * MessageCount(), ["cache_read_input_tokens"] = 1000 * MessageCount(), ["output_tokens"] = 40 * MessageCount() },
        ["modelUsage"] = new JsonObject
        {
            ["claude-sonnet-5-5"] = new JsonObject
            {
                ["inputTokens"] = 2 * MessageCount(), ["outputTokens"] = 40 * MessageCount(), ["cacheReadInputTokens"] = 1000 * MessageCount(), ["cacheCreationInputTokens"] = 792 * MessageCount(),
                ["costUSD"] = cost, ["contextWindow"] = 1000000, ["maxOutputTokens"] = 128000, ["costBasis"] = "list"
            }
        },
        ["permission_denials"] = new JsonArray(),
        ["terminal_reason"] = "completed"
    };

    private static void Log(string? logPath, JsonObject record)
    {
        if (!string.IsNullOrEmpty(logPath))
            Append(logPath, record.ToJsonString() + "\n");
    }

    private static void Append(string path, string text)
    {
        // Exclusive open: on Linux FileMode.Append seeks to the end without O_APPEND, so two writers overwrite each other.
        for (var attempt = 0; attempt < 200; attempt++)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None);
                file.Write(System.Text.Encoding.UTF8.GetBytes(text));
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(25);
            }
        }
    }
}
