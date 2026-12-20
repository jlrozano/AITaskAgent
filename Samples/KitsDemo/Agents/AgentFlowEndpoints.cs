using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AITaskAgent.Agents;
using AITaskAgent.Core.Commands;

namespace KitsDemo.Agents;

/// <summary>
/// HTTP + SSE transport of the agent flows (<c>/api/agents</c>). A flow runs in the background: every POST answers at
/// once, and whatever happens arrives on a separate, long-lived SSE stream per session
/// (<c>GET /sessions/{sid}/events</c>), which replays the session log from the point the client asks for and then
/// follows it live. The package <c>AITaskAgent.Extensions.Agents</c> ships no endpoints on purpose: these are the host's.
/// </summary>
public static partial class AgentFlowEndpoints
{
    /// <summary>Seconds between two <c>: ping</c> comments on an idle stream.</summary>
    internal static TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(15);

    private const int MaxConcurrentAgentsLimit = 16;
    private const int MaxQuestionTimeoutSeconds = 86400;

    // The snapshot of the package as it is, in camelCase and with its enums as text ("waitingUser", "coordinator"); the
    // data of a command (command.completed) goes the same way.
    internal static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static void MapAgentFlowEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder agents = app.MapGroup("/api/agents");
        agents.MapGet("/catalog", GetCatalog);
        agents.MapGet("/slash", GetSlash);

        RouteGroupBuilder session = agents.MapGroup("/sessions/{sid}");
        session.MapPost("/messages", PostMessageAsync);
        session.MapPost("/answers", PostAnswerAsync);
        session.MapPost("/cancel", async (string sid, HttpContext http, AgentFlowSessions sessions) => IsSessionId(sid)
            ? Results.Json(new { cancelled = await sessions.CancelAsync(sid) }, statusCode: StatusCodes.Status202Accepted)
            : InvalidSession(DemoLanguage.Of(http.Request)));
        session.MapPost("/processes/{processId}/cancel", CancelProcessAsync);
        session.MapGet("/state", GetStateAsync);
        session.MapGet("/events", GetEventsAsync);
    }

    /// <summary>
    /// <c>GET /state</c>: the session as it is now, with every secret of the flows it ran taken out of every text (the
    /// error of a process, a question, what a created agent says of itself).
    /// </summary>
    private static async Task<IResult> GetStateAsync(string sid, AgentFlowSessions sessions, HttpContext http)
    {
        if (!IsSessionId(sid))
        {
            return InvalidSession(DemoLanguage.Of(http.Request));
        }

        AgentFlowState state = await sessions.GetStateAsync(sid, http.RequestAborted);
        JsonNode? body = sessions.RedactorOf(sid).Redact(JsonSerializer.SerializeToNode(state, SnapshotJson));
        return Results.Content(body?.ToJsonString(SnapshotJson) ?? "null", "application/json; charset=utf-8");
    }

    /// <summary>
    /// <c>POST /processes/{processId}/cancel</c>: the stop button of a process. 202 <c>{ cancelled: true, delivery }</c>
    /// (<c>cancelled</c>: the coordinator stopped it; <c>resumed</c>: the flow was at rest and was resumed with
    /// <c>/cancel</c>); 409 <c>process.notFound</c> (no such process, or it had ended), <c>flow.none</c> or
    /// <c>flow.closing</c>.
    /// </summary>
    private static async Task<IResult> CancelProcessAsync(string sid, string processId, HttpContext http, AgentFlowSessions sessions)
    {
        UiLanguage language = DemoLanguage.Of(http.Request);
        if (!IsSessionId(sid))
        {
            return InvalidSession(language);
        }

        if (!ProcessId().IsMatch(processId))
        {
            return Error(StatusCodes.Status400BadRequest, "request.invalid", language.Pick("A process id has the form p-N.", "El identificador de proceso tiene la forma p-N."));
        }

        return await sessions.CancelProcessAsync(sid, processId, http.RequestServices, language, http.RequestAborted) switch
        {
            AgentFlowProcessCancel.Cancelled => Results.Json(new { cancelled = true, delivery = "cancelled" }, statusCode: StatusCodes.Status202Accepted),
            AgentFlowProcessCancel.Resumed => Results.Json(new { cancelled = true, delivery = "resumed" }, statusCode: StatusCodes.Status202Accepted),
            AgentFlowProcessCancel.Closing => Error(StatusCodes.Status409Conflict, "flow.closing", AgentFlowSessions.ClosingMessage(language)),
            AgentFlowProcessCancel.NoFlow => Error(StatusCodes.Status409Conflict, "flow.none", language.Pick(
                "The session has no flow running or at rest.", "La sesión no tiene ningún flujo en marcha ni en reposo.")),
            _ => Error(StatusCodes.Status409Conflict, "process.notFound", language.Pick(
                $"The flow has no process {processId} running: it does not exist or it has already finished.",
                $"El flujo no tiene ningún proceso {processId} en marcha: no existe o ya terminó.")),
        };
    }

    private static IResult GetCatalog(AgentFlowSessions sessions)
    {
        AgentCoordinatorOptions defaults = new();
        return Results.Json(new
        {
            agents = sessions.Factory.Agents.Select(a => new { name = a.Name, description = a.Description }),
            defaults = new
            {
                wakePolicy = defaults.WakePolicy.ToString(),
                resultDelivery = defaults.ResultDelivery.ToString(),
                maxConcurrentAgents = defaults.MaxConcurrentAgents,
                maxTotalAgents = defaults.MaxTotalAgents,
                maxPrincipalActivations = defaults.MaxPrincipalActivations,
            },
            simulatedAvailable = sessions.Factory.SimulatedAvailable,
            creationAvailable = sessions.Factory.CreationAvailable,
        });
    }

    /// <summary>
    /// <c>GET /slash?creation=true|false&amp;sid=…</c>: the <c>/</c> space of a flow started now with that option (true by
    /// default), for the <c>/</c> menu of the message box: <c>{ entries: [{ kind: "command"|"skill"|"agent", name,
    /// description, usage, group }] }</c> (<c>group</c>: where an agent comes from, <c>catalog</c>, <c>library</c> or
    /// <c>conversation</c>; only what the user may call is listed), described in the language of the request (<c>Accept-Language</c>). The agents are those of the catalog and, with creation, those of the library and of the
    /// conversation of <c>sid</c> (when given); a command or a skill of the same name hides an agent.
    /// </summary>
    private static async Task<IResult> GetSlash(HttpContext http, AgentFlowSessions sessions)
    {
        UiLanguage language = DemoLanguage.Of(http.Request);
        string? flag = http.Request.Query["creation"];
        if (flag is not null && !bool.TryParse(flag, out _))
        {
            return Error(StatusCodes.Status400BadRequest, "request.invalid", language.Pick("'creation' must be true or false.", "'creation' debe ser true o false."));
        }

        string? sid = http.Request.Query["sid"];
        if (sid is not null && !IsSessionId(sid))
        {
            return InvalidSession(language);
        }

        bool creation = flag is null || bool.Parse(flag);
        IReadOnlyList<SlashEntry> entries = await sessions.GetSlashEntriesAsync(creation, sid, language, http.RequestServices, http.RequestAborted);
        return Results.Json(new
        {
            creation = creation && sessions.Factory.CreationAvailable,
            entries = entries.Select(e => new
            {
                kind = AgentFlowEventTranslator.Kind(e.Kind),
                name = e.Name,
                description = e.Description,
                usage = e.Usage,
                group = e.Group,
            }),
        });
    }

    private static async Task<IResult> PostMessageAsync(string sid, HttpContext http, AgentFlowSessions sessions)
    {
        UiLanguage language = DemoLanguage.Of(http.Request);
        if (!IsSessionId(sid))
        {
            return InvalidSession(language);
        }

        JsonNode? body = await ReadBodyAsync(http);
        string? text = Str(body?["text"]);
        if (text is null)
        {
            return Error(StatusCodes.Status400BadRequest, "request.invalid", language.Pick("A message with text was expected.", "Se esperaba un mensaje con texto."));
        }

        if (!TryReadOptions(body?["options"] as JsonObject, language, out AgentFlowOptions options, out string? invalid))
        {
            return Error(StatusCodes.Status400BadRequest, "request.invalid", invalid!);
        }

        // Validates, resolves the profile and starts or delivers; the model is never awaited here.
        AgentFlowPostResult result = await sessions.PostMessageAsync(sid, text, options with { Language = language }, http.RequestServices, http.RequestAborted);
        return result.Error is { } error
            ? Error(error.Status, error.Code, error.Message)
            : Results.Json(new { flowId = result.FlowId, delivery = result.Delivery });
    }

    private static async Task<IResult> PostAnswerAsync(string sid, HttpContext http, AgentFlowSessions sessions)
    {
        UiLanguage language = DemoLanguage.Of(http.Request);
        if (!IsSessionId(sid))
        {
            return InvalidSession(language);
        }

        JsonNode? body = await ReadBodyAsync(http);
        string? processId = Str(body?["processId"]), questionId = Str(body?["questionId"]), text = Str(body?["text"]);
        if (processId is null || questionId is null || text is null)
        {
            return Error(StatusCodes.Status400BadRequest, "request.invalid", language.Pick(
                "'processId', 'questionId' and 'text' were expected.", "Se esperaban 'processId', 'questionId' y 'text'."));
        }

        // With the flow at rest, the answer wakes it: the POST still answers at once, the flow goes on in the background.
        return await sessions.AnswerAsync(sid, processId, questionId, text, http.RequestAborted) switch
        {
            AgentFlowAnswer.Accepted => Results.Json(new { accepted = true }),
            AgentFlowAnswer.Resumed => Results.Json(new { accepted = true, delivery = "resumed" }),
            AgentFlowAnswer.Closing => Error(StatusCodes.Status409Conflict, "flow.closing", AgentFlowSessions.ClosingMessage(language)),
            _ => Error(StatusCodes.Status409Conflict, "question.notPending", language.Pick(
                "That question no longer waits for an answer: it was answered, it expired or its flow ended.",
                "Esa pregunta ya no espera respuesta: se contestó, venció o su flujo terminó.")),
        };
    }

    /// <summary>
    /// The SSE stream of a session: the log after <c>Last-Event-ID</c> (or <c>?after=</c>), then live. It ends when the
    /// client leaves or the host stops; a flow ending does not end it, the next flow of the session comes on the same stream.
    /// </summary>
    private static async Task GetEventsAsync(string sid, HttpContext http, AgentFlowSessions sessions, IHostApplicationLifetime lifetime)
    {
        if (!IsSessionId(sid))
        {
            await InvalidSession(DemoLanguage.Of(http.Request)).ExecuteAsync(http);
            return;
        }

        // The header is what a reconnecting EventSource sends, and it is newer than the URL it reuses.
        long after = ParseSeq(http.Request.Headers["Last-Event-ID"].ToString()) ?? ParseSeq(http.Request.Query["after"].ToString()) ?? 0;

        http.Response.ContentType = "text/event-stream; charset=utf-8";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        AgentFlowEventLog log = sessions.GetLog(sid);

        // While it is connected, the log does not join the deltas it has not read yet: it receives them as they were sent.
        using AgentFlowEventLog.Reader reader = log.OpenReader(after);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, lifetime.ApplicationStopping);
        CancellationToken ct = linked.Token;
        try
        {
            // Sent at once, so the client has its headers before the first event exists.
            await http.Response.WriteAsync(": connected\n\n", ct);
            await http.Response.Body.FlushAsync(ct);

            Task? ping = null;
            while (!ct.IsCancellationRequested)
            {
                AgentFlowEventLog.Page page = log.ReadAfter(after, reader);
                bool ahead = after > page.LastSeq;
                if (ahead || after < page.FirstSeq - 1)
                {
                    // What the client asks for is not here: older than what is kept, or newer than anything this
                    // host ever sent (it restarted). It is told where the stream resumes.
                    after = page.FirstSeq - 1;
                    await http.Response.WriteAsync(AgentFlowEventLog.Frame(after, "log.truncated", ("firstSeq", page.FirstSeq), ("reason", ahead ? "ahead" : "trimmed")), ct);
                    await http.Response.Body.FlushAsync(ct);
                    continue;
                }

                if (page.Entries.Count > 0)
                {
                    foreach (AgentFlowEventLog.Entry entry in page.Entries)
                    {
                        await http.Response.WriteAsync(entry.Frame, ct);
                        after = entry.Seq;
                    }

                    await http.Response.Body.FlushAsync(ct);
                    continue;
                }

                ping ??= Task.Delay(PingInterval, ct);
                if (await Task.WhenAny(page.Changed, ping) == ping)
                {
                    ct.ThrowIfCancellationRequested();
                    ping = null;
                    await http.Response.WriteAsync(": ping\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client left or the host is stopping: the stream just ends.
        }
        catch (IOException)
        {
            // The connection broke while writing.
        }
    }

    /// <summary>Reads <c>options</c>; false with a message for the user, in <paramref name="language"/>, when a value is not valid.</summary>
    internal static bool TryReadOptions(JsonObject? json, UiLanguage language, out AgentFlowOptions options, out string? error)
    {
        options = new AgentFlowOptions();
        error = null;
        if (json is null)
        {
            return true;
        }

        AgentWakePolicy wakePolicy = options.WakePolicy;
        if (json["wakePolicy"] is { } wake && !TryEnum(wake, out wakePolicy))
        {
            error = language.Pick("'wakePolicy' must be 'EachCompletion' or 'AllCompleted'.", "'wakePolicy' debe ser 'EachCompletion' o 'AllCompleted'.");
            return false;
        }

        AgentResultDelivery resultDelivery = options.ResultDelivery;
        if (json["resultDelivery"] is { } delivery && !TryEnum(delivery, out resultDelivery))
        {
            error = language.Pick("'resultDelivery' must be 'Reference' or 'Inline'.", "'resultDelivery' debe ser 'Reference' o 'Inline'.");
            return false;
        }

        int maxConcurrent = options.MaxConcurrentAgents;
        if (json["maxConcurrentAgents"] is { } max && (!TryInt(max, out maxConcurrent) || maxConcurrent is < 1 or > MaxConcurrentAgentsLimit))
        {
            error = language.Pick(
                string.Create(CultureInfo.InvariantCulture, $"'maxConcurrentAgents' must be an integer between 1 and {MaxConcurrentAgentsLimit}."),
                string.Create(CultureInfo.InvariantCulture, $"'maxConcurrentAgents' debe ser un entero entre 1 y {MaxConcurrentAgentsLimit}."));
            return false;
        }

        int questionTimeout = 0;
        if (json["questionTimeoutSeconds"] is { } timeout && (!TryInt(timeout, out questionTimeout) || questionTimeout is < 0 or > MaxQuestionTimeoutSeconds))
        {
            error = language.Pick(
                string.Create(CultureInfo.InvariantCulture, $"'questionTimeoutSeconds' must be an integer between 0 and {MaxQuestionTimeoutSeconds} (0: no limit)."),
                string.Create(CultureInfo.InvariantCulture, $"'questionTimeoutSeconds' debe ser un entero entre 0 y {MaxQuestionTimeoutSeconds} (0: sin plazo)."));
            return false;
        }

        int idleTimeout = 0;
        if (json["idleTimeoutSeconds"] is { } idle && (!TryInt(idle, out idleTimeout) || idleTimeout is < 0 or > MaxQuestionTimeoutSeconds))
        {
            error = language.Pick(
                string.Create(CultureInfo.InvariantCulture, $"'idleTimeoutSeconds' must be an integer between 0 and {MaxQuestionTimeoutSeconds} (0: the limit of the configuration)."),
                string.Create(CultureInfo.InvariantCulture, $"'idleTimeoutSeconds' debe ser un entero entre 0 y {MaxQuestionTimeoutSeconds} (0: el plazo de la configuración)."));
            return false;
        }

        int coordinatorTimeout = 0;
        if (json["coordinatorTimeoutSeconds"] is { } limit && (!TryInt(limit, out coordinatorTimeout) || coordinatorTimeout is < 0 or > MaxQuestionTimeoutSeconds))
        {
            error = language.Pick(
                string.Create(CultureInfo.InvariantCulture, $"'coordinatorTimeoutSeconds' must be an integer between 0 and {MaxQuestionTimeoutSeconds} (0: the limit the server computes)."),
                string.Create(CultureInfo.InvariantCulture, $"'coordinatorTimeoutSeconds' debe ser un entero entre 0 y {MaxQuestionTimeoutSeconds} (0: el plazo que calcula el servidor)."));
            return false;
        }

        bool simulated = false;
        if (json["simulated"] is { } sim && !(sim is JsonValue flag && flag.TryGetValue(out simulated)))
        {
            error = language.Pick("'simulated' must be true or false.", "'simulated' debe ser true o false.");
            return false;
        }

        bool creation = true;
        if (json["creation"] is { } create && !(create is JsonValue on && on.TryGetValue(out creation)))
        {
            error = language.Pick("'creation' must be true or false.", "'creation' debe ser true o false.");
            return false;
        }

        options = new AgentFlowOptions
        {
            Simulated = simulated,
            Creation = creation,
            Profile = Str(json["profile"]) ?? Str(json["role"]),
            WakePolicy = wakePolicy,
            ResultDelivery = resultDelivery,
            MaxConcurrentAgents = maxConcurrent,
            QuestionTimeoutSeconds = questionTimeout,
            IdleTimeoutSeconds = idleTimeout,
            CoordinatorTimeoutSeconds = coordinatorTimeout,
        };
        return true;
    }

    private static async Task<JsonNode?> ReadBodyAsync(HttpContext http)
    {
        try
        {
            return await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            // Not JSON, or not valid UTF-8: a request the caller got wrong (400), not a failure of the server.
            return null;
        }
    }

    private static string? Str(JsonNode? node)
    {
        try
        {
            return node is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) ? s : null;
        }
        catch (InvalidOperationException)
        {
            // A string that is not valid UTF-8 passes the parse and fails only when it is read: a bad request, not a server failure.
            return null;
        }
    }

    private static bool TryInt(JsonNode node, out int value)
    {
        value = 0;
        return node is JsonValue v && v.TryGetValue(out value);
    }

    /// <summary>A name of the enum (any case), never a number.</summary>
    private static bool TryEnum<T>(JsonNode node, out T value)
        where T : struct, Enum
    {
        value = default;
        return Str(node) is { } name && !char.IsAsciiDigit(name[0]) && name[0] != '-' && Enum.TryParse(name, ignoreCase: true, out value) && Enum.IsDefined(value);
    }

    private static long? ParseSeq(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long seq) ? seq : null;

    private static bool IsSessionId(string sid) => SessionId().IsMatch(sid);

    private static IResult InvalidSession(UiLanguage language) =>
        Error(StatusCodes.Status400BadRequest, "request.invalid", language.Pick(
            "A session id only takes letters, digits, '.', '_' and '-' (80 at most).",
            "El identificador de sesión solo admite letras, dígitos, '.', '_' y '-' (80 como máximo)."));

    private static IResult Error(int status, string code, string message) => Results.Json(new { code, message }, statusCode: status);

    [GeneratedRegex("^[A-Za-z0-9._-]{1,80}$")]
    private static partial Regex SessionId();

    [GeneratedRegex("^p-[0-9]{1,9}$")]
    private static partial Regex ProcessId();
}
