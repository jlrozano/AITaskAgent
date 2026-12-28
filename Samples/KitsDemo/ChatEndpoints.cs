using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.LLM.AspNetCore;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Base;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using KitsDemo.Tools;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NJsonSchema;

namespace KitsDemo;

/// <summary>In-memory history, pending attachments and the turn in flight of each chat session.</summary>
public sealed class ChatSessions
{
    private readonly ConcurrentDictionary<string, Session> _sessions = new();

    internal Session Get(string id) => _sessions.GetOrAdd(id, _ => new Session());

    internal sealed class Session
    {
        private readonly object _gate = new();
        private CancellationTokenSource? _turn;

        /// <summary>What the next turn sends: what was said and, unless the turn forgets it, what its tools read.</summary>
        public List<Message> History { get; } = [];

        public void Remember(string user, string? answer)
        {
            History.Add(new Message { Role = "user", Content = user });
            if (!string.IsNullOrEmpty(answer))
            {
                History.Add(new Message { Role = "assistant", Content = answer });
            }
        }

        /// <summary>
        /// A turn that was cut: what was asked, the tool calls that got their result and what was answered so far. A call without a result
        /// is left out, since a provider needs every call answered right after it.
        /// </summary>
        public void RememberInterrupted(string user, IReadOnlyList<Message> seen, string answer)
        {
            List<Message> traffic = [];
            for (int i = 0; i < seen.Count; i++)
            {
                if (seen[i].ToolCalls is not { Count: > 0 } calls)
                {
                    continue;
                }

                List<Message> results = [.. seen.Skip(i + 1).TakeWhile(m => m.Role == "tool")];
                List<ToolCall> answered = [.. calls.Where(c => results.Any(r => r.ToolCallId == c.Id))];
                if (answered.Count > 0)
                {
                    traffic.Add(seen[i] with { ToolCalls = answered });
                    traffic.AddRange(answered.Select(c => results.First(r => r.ToolCallId == c.Id)));
                }
            }

            History.Add(new Message { Role = "user", Content = user });
            History.AddRange(traffic);
            if (answer.Length > 0 || traffic.Count > 0)
            {
                History.Add(new Message { Role = "assistant", Content = answer.Length > 0 ? answer : "(The turn was cut before the answer was given.)" });
            }
        }

        public AttachmentStore Attachments { get; } = new();

        public bool TryBegin(CancellationToken requestAborted, out CancellationTokenSource turn)
        {
            lock (_gate)
            {
                if (_turn is not null)
                {
                    turn = null!;
                    return false;
                }

                turn = _turn = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
                return true;
            }
        }

        public void End() { lock (_gate) { _turn = null; } }

        public bool Cancel()
        {
            lock (_gate)
            {
                _turn?.Cancel();
                return _turn is not null;
            }
        }
    }
}

/// <summary>
/// Kit 2 (server side): <c>chat-protocol/1</c> for the chat kit. One turn per POST, answered as SSE
/// (<c>turn.start</c>, <c>text.delta</c>*, <c>tool.started</c>/<c>tool.completed</c>*, <c>usage</c>?, <c>done</c>). The turn is one framework LLM step
/// with its tool loop; what the chat panel switches on arrives in <c>MessageRequest.options</c> (see <see cref="TurnOptions"/>). No proposals,
/// questions or resumption.
/// </summary>
public static class ChatEndpoints
{
    private static readonly Regex TemplateName = new("^[A-Za-z0-9._-]{1,80}$", RegexOptions.Compiled);

    public static void MapChatEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/chat/models", GetModels);
        app.MapGet("/api/chat/tools", (ToolCatalog tools) => Results.Json(tools.All.Select(t => new { name = t.Name, description = t.Description })));

        RouteGroupBuilder chat = app.MapGroup("/api/chat/sessions/{id}");
        chat.MapPost("/messages", PostMessageAsync);
        chat.MapPost("/cancel", (string id, ChatSessions sessions) => Results.Json(new { cancelled = sessions.Get(id).Cancel() }, statusCode: StatusCodes.Status202Accepted));
        chat.MapPost("/attachments", UploadAsync);
        chat.MapDelete("/attachments/{attachmentId}", (string id, string attachmentId, ChatSessions sessions) => sessions.Get(id).Attachments.Remove(attachmentId) ? Results.NoContent() : Results.NotFound());
    }

    /// <summary>
    /// The profiles (every name of the resolver that resolves to a profile, legacy <c>Roles</c> entries included) and the
    /// models each provider declares, so the chat can offer them.
    /// </summary>
    private static IResult GetModels(IOptionsSnapshot<LlmEnvironment> environment, IConfiguration configuration, HttpContext http)
    {
        try
        {
            LlmEnvironment env = environment.Value;
            return Results.Json(new
            {
                defaultProfile = env.DefaultProfile,
                maxToolIterations = ToolIterations.Configured(configuration),
                turnTimeoutMinutes = TurnTimeout.Configured(configuration),
                profiles = env.Names.Select(n => (Name: n, Profile: env.GetProfile(n))).Select(p => new { name = p.Name, provider = p.Profile.Provider.Name, model = p.Profile.Model, reasoning = TurnReasoning.Describe(p.Profile.Provider, p.Profile.Inference) }),
                providers = env.Providers.Select(p => new
                {
                    name = p.Key,
                    models = p.Value.Models.Select(m => m.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase),
                    reasoning = TurnReasoning.Describe(p.Value, null),
                }),
            });
        }
        catch (InvalidOperationException e)
        {
            return Results.Json(new { code = "chat.configInvalid", message = DemoLanguage.Of(http.Request).Pick("The saved configuration is not valid: ", "La configuración guardada no es válida: ") + Safe(e.Message) }, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<IResult> UploadAsync(string id, HttpContext http, ChatSessions sessions)
    {
        UiLanguage language = DemoLanguage.Of(http.Request);
        if (!http.Request.HasFormContentType)
        {
            return Results.Json(new { code = "request.invalid", message = language.Pick("A multipart form with the field 'file' was expected.", "Se esperaba un formulario multipart con el campo 'file'.") }, statusCode: StatusCodes.Status400BadRequest);
        }

        IFormCollection form;
        try
        {
            form = await http.Request.ReadFormAsync(http.RequestAborted);
        }
        catch (InvalidDataException)
        {
            return Results.Json(new { code = "attachment.tooLarge", message = language.Pick("The file is larger than allowed.", "El fichero supera el tamaño permitido.") }, statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        IFormFile? file = form.Files.FirstOrDefault();
        if (file is null)
        {
            return Results.Json(new { code = "request.invalid", message = language.Pick("The field 'file' is missing.", "Falta el campo 'file'.") }, statusCode: StatusCodes.Status400BadRequest);
        }

        string name = Path.GetFileName(file.FileName);
        if (file.Length > AttachmentRules.MaxBytes)
        {
            return Results.Json(new { code = "attachment.tooLarge", message = language.Pick($"The file is larger than {AttachmentRules.MaxBytes / (1024 * 1024)} MB.", $"El fichero supera {AttachmentRules.MaxBytes / (1024 * 1024)} MB.") }, statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        if (AttachmentRules.Classify(name) is not { } kind)
        {
            return Results.Json(new { code = "attachment.unsupported", message = language.Pick("Type not supported: images (png, jpg, webp, gif), PDF and text files.", "Tipo no admitido: imágenes (png, jpg, webp, gif), PDF y ficheros de texto.") }, statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        ChatSessions.Session session = sessions.Get(id);
        if (session.Attachments.Count >= AttachmentRules.MaxPerSession)
        {
            return Results.Json(new { code = "attachment.limit", message = language.Pick($"At most {AttachmentRules.MaxPerSession} pending attachments.", $"Como mucho {AttachmentRules.MaxPerSession} adjuntos pendientes.") }, statusCode: StatusCodes.Status409Conflict);
        }

        using MemoryStream data = new();
        await file.CopyToAsync(data, http.RequestAborted);
        StoredAttachment stored = new("a" + Guid.NewGuid().ToString("N")[..10], name, kind.Kind, kind.MediaType, data.ToArray());
        if (kind.Kind == "text" && AttachmentRules.AsInlineBlock(stored) is null)
        {
            return Results.Json(new { code = "attachment.unsupported", message = language.Pick("The text file is not valid UTF-8.", "El fichero de texto no es UTF-8 válido.") }, statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        session.Attachments.Add(stored);
        return Results.Json(new { id = stored.Id, name = stored.Name, kind = stored.Kind, size = stored.Data.Length }, statusCode: StatusCodes.Status201Created);
    }

    private static async Task PostMessageAsync(string id, HttpContext http, ChatSessions sessions)
    {
        UiLanguage language = DemoLanguage.Of(http.Request);
        string? text = null;
        string? type = null;
        JsonObject? options = null;
        try
        {
            JsonNode? body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            type = body?["type"]?.GetValue<string>();
            text = body?["text"]?.GetValue<string>();
            options = body?["options"] as JsonObject;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
        }

        if (type == "answer")
        {
            await Json(http, StatusCodes.Status409Conflict, "assistant.noPendingQuestion", language.Pick("This chat asks no questions: there is nothing to answer.", "Este chat no hace preguntas: no hay nada que responder."));
            return;
        }

        if (type != "message" || string.IsNullOrWhiteSpace(text))
        {
            await Json(http, StatusCodes.Status400BadRequest, "request.invalid", language.Pick("A message with text was expected.", "Se esperaba un mensaje con texto."));
            return;
        }

        ChatSessions.Session session = sessions.Get(id);
        if (!session.TryBegin(http.RequestAborted, out CancellationTokenSource turn))
        {
            await Json(http, StatusCodes.Status409Conflict, "turn.busy", language.Pick("A turn is already running in this session.", "Ya hay un turno en curso en esta sesión."));
            return;
        }

        try
        {
            http.Response.ContentType = "text/event-stream; charset=utf-8";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            await new ChatTurn(id, text, TurnOptions.From(options), session, http.RequestServices, new SseWriter(http.Response), language).RunAsync(turn.Token);
        }
        finally
        {
            session.End();
            turn.Dispose();
        }
    }

    internal static string Safe(string message, string? secret = null)
    {
        string flat = message.ReplaceLineEndings(" ");
        if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
        {
            flat = flat.Replace(secret, "***", StringComparison.Ordinal);
        }

        return flat.Length > 300 ? flat[..300] + "..." : flat;
    }

    internal static bool IsTemplateName(string s) => TemplateName.IsMatch(s);

    private static async Task Json(HttpContext http, int status, string code, string message)
    {
        http.Response.StatusCode = status;
        await http.Response.WriteAsJsonAsync(new { code, message }, http.RequestAborted);
    }
}

/// <summary>
/// What the chat panel asks of one turn, read from <c>MessageRequest.options</c>: <c>profile</c> (a profile or agent name; the
/// legacy <c>role</c> is read as an alias), <c>modelRef</c> (<c>{ profileId, modelId }</c>,
/// the same shape <c>turn.start</c> answers with), <c>tools</c> (names to offer), <c>attachments</c> (ids of uploaded files),
/// <c>reasoning</c> (a value of the reasoning option of the service, for this turn only; see <see cref="TurnReasoning"/>),
/// <c>forgetToolResults</c> (true: what the tools of earlier turns and of this one return is not sent again),
/// <c>maxToolIterations</c> (a number, kept within 1..1000; absent: the server's <c>KitsDemo:Chat:MaxToolIterations</c>) and
/// <c>turnTimeoutMinutes</c> (a number, kept within 1..1440; absent: the server's <c>KitsDemo:Chat:TurnTimeoutMinutes</c>).
/// </summary>
internal sealed record TurnOptions(string? Profile, string? ProfileId, string? ModelId, IReadOnlyList<string> Tools, IReadOnlyList<string> Attachments, string? Reasoning = null, int? MaxToolIterations = null, bool ForgetToolResults = false, int? TurnTimeoutMinutes = null)
{
    public static TurnOptions From(JsonObject? options)
    {
        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) ? s : null;
        static List<string> Strings(JsonNode? n) => n is JsonArray a ? [.. a.Select(Str).OfType<string>()] : [];
        JsonNode? model = options?["modelRef"];
        int? iterations = options?["maxToolIterations"] is JsonValue number && number.TryGetValue(out double asked) ? ToolIterations.Clamp(asked) : null;
        int? minutes = options?["turnTimeoutMinutes"] is JsonValue limit && limit.TryGetValue(out double wanted) ? TurnTimeout.Clamp(wanted) : null;
        return new TurnOptions(Str(options?["profile"]) ?? Str(options?["role"]), Str(model?["profileId"]), Str(model?["modelId"]), Strings(options?["tools"]), Strings(options?["attachments"]), Str(options?["reasoning"]), iterations, options?["forgetToolResults"] is JsonValue flag && flag.TryGetValue(out bool forget) && forget, minutes);
    }
}

/// <summary>
/// The reasoning option of a provider's service: the schema property marked with <see cref="LlmProviderSchema.ReasoningKeyword"/>.
/// The chat offers its levels and a turn may override it; the configuration is never touched.
/// </summary>
internal static class TurnReasoning
{
    /// <summary>The marked key, its levels, whether they are closed and the value in effect (profile &gt; provider &gt; schema default); null when the service marks nothing.</summary>
    public static object? Describe(LlmProvider provider, LlmInferenceSettings? profileInference)
    {
        if (Marked(provider) is not { } marked)
        {
            return null;
        }

        JToken? value = profileInference?.Options?.GetValue(marked.Key, StringComparison.OrdinalIgnoreCase)
            ?? provider.Inference?.Options?.GetValue(marked.Key, StringComparison.OrdinalIgnoreCase);
        string? effective = value is not null && value.Type != JTokenType.Null ? Text(value)
            : marked.Property.Default is null ? null
            : Text(JToken.FromObject(marked.Property.Default));
        return new
        {
            key = marked.Key,
            levels = LlmProviderSchema.ReasoningLevelsOf(marked.Property),
            closed = marked.Property.Enumeration.Count > 0 || marked.Property.Type == JsonObjectType.Boolean,
            value = effective,
        };
    }

    /// <summary>The marked key of the provider's service, or null.</summary>
    public static (string Key, JsonSchemaProperty Property)? Marked(LlmProvider provider)
    {
        JsonSchema schema = provider.Service.Describe().Schema;
        return LlmProviderSchema.ReasoningKeyOf(schema) is { } key ? (key, schema.Properties[key]) : null;
    }

    /// <summary>The chosen value with the JSON type of the property (a boolean, a number or a string).</summary>
    public static JToken ToToken(JsonSchemaProperty property, string value)
    {
        string text = value.Trim();
        return property.Type switch
        {
            JsonObjectType.Boolean when bool.TryParse(text, out bool b) => b,
            JsonObjectType.Integer when long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long i) => i,
            JsonObjectType.Number when double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double n) => n,
            JsonObjectType.None when bool.TryParse(text, out bool b) => b,
            _ => text,
        };
    }

    private static string Text(JToken token) => token.Type switch
    {
        JTokenType.Boolean => token.Value<bool>() ? "true" : "false",
        JTokenType.String => token.Value<string>()!,
        JTokenType.Object or JTokenType.Array => token.ToString(Newtonsoft.Json.Formatting.None),
        _ => Convert.ToString(((JValue)token).Value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };
}

/// <summary>Writes the events of a turn as SSE.</summary>
internal sealed class SseWriter(HttpResponse response)
{
    private readonly string _turnId = "t" + Guid.NewGuid().ToString("N")[..8];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _seq;

    public async Task Emit(string type, params (string Key, JsonNode? Value)[] fields)
    {
        await _gate.WaitAsync();
        try
        {
            JsonObject e = new() { ["type"] = type, ["turnId"] = _turnId, ["seq"] = _seq };
            foreach ((string key, JsonNode? value) in fields)
            {
                e[key] = value;
            }

            await response.WriteAsync($"event: {type}\nid: {_turnId}:{_seq}\ndata: {e.ToJsonString()}\n\n", CancellationToken.None);
            await response.Body.FlushAsync(CancellationToken.None);
            _seq++;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task Fail(string code, string message) => Emit("error", ("code", code), ("message", message), ("retryable", false));
}

/// <summary>
/// One turn: resolves the model, runs the framework step with its tool loop and turns its events into <c>chat-protocol/1</c>.
/// The texts the demo writes itself (errors, notices, the <c>/demo file</c> answer) are in <paramref name="language"/>.
/// </summary>
internal sealed class ChatTurn(string sessionId, string text, TurnOptions options, ChatSessions.Session session, IServiceProvider services, SseWriter sse, UiLanguage language = UiLanguage.En)
{
    private const int MaxToolOutputChars = 16384;

    /// <summary>The <c>code</c> of the <c>notice</c> that follows a <c>create_download</c> that worked; its message is the tool's JSON.</summary>
    internal const string FileNotice = "kd.file";

    /// <summary>The session of this chat's files in the <see cref="DownloadStore"/>.</summary>
    private string DownloadSession => "chat:" + sessionId;

    public async Task RunAsync(CancellationToken ct)
    {
        if (DemoReply.Matches(text))
        {
            await (DemoReply.WantsFile(text) ? RunDemoFileAsync(ct) : RunDemoAsync(ct));
            return;
        }

        IOptionsSnapshot<LlmEnvironment> environment = services.GetRequiredService<IOptionsSnapshot<LlmEnvironment>>();
        ILlmTemplateStore? templates = services.GetService<ILlmTemplateStore>();

        // The agent is resolved now, from the configuration saved at this moment (IOptionsSnapshot binds it again on every
        // request), with the framework's resolver: the profile asked for, or the default one.
        LlmAgent agent;
        try
        {
            ILlmAgentResolver env = environment.Value;
            env.TryGetAgent(options.Profile, out LlmAgent? baseAgent);
            if (baseAgent is null && options.Profile is not null)
            {
                await Reject("chat.profileUnknown", language.Pick($"The profile '{options.Profile}' does not exist in the configuration.", $"El perfil '{options.Profile}' no existe en la configuración."));
                return;
            }

            if (options.ProfileId is not null && options.ModelId is not null)
            {
                if (!environment.Value.Providers.TryGetValue(options.ProfileId, out LlmProvider? provider))
                {
                    await Reject("chat.modelUnknown", language.Pick($"The provider '{options.ProfileId}' does not exist in the configuration.", $"El proveedor '{options.ProfileId}' no existe en la configuración."));
                    return;
                }

                agent = new LlmAgent
                {
                    Profile = new LlmProfile { Provider = provider, Model = options.ModelId, Inference = baseAgent?.Profile.Inference },
                    SystemPrompt = baseAgent?.SystemPrompt
                };
            }
            else if (baseAgent is null)
            {
                await Reject("chat.notConfigured", language.Pick(
                    "There is no default profile configured: open the Configuration tab, create a provider and a profile and mark it as the default profile.",
                    "No hay perfil por defecto configurado: abre la pestaña Configuración, crea un proveedor y un perfil y márcalo como perfil por defecto."));
                return;
            }
            else
            {
                agent = baseAgent;
            }
        }
        catch (InvalidOperationException e)
        {
            await Reject("chat.configInvalid", language.Pick("The saved configuration is not valid: ", "La configuración guardada no es válida: ") + ChatEndpoints.Safe(e.Message));
            return;
        }

        LlmProvider prov = agent.Profile.Provider;

        // Attachments: images and PDF travel as framework attachments for this turn only; text files go in the message.
        List<StoredAttachment> files = session.Attachments.Take(options.Attachments);
        List<MessageAttachment> media = [.. files.Select(f => f.ToMessageAttachment()).OfType<MessageAttachment>()];
        string userText = text;
        foreach (StoredAttachment f in files.Where(f => f.Kind == "text"))
        {
            userText += "\n\n" + AttachmentRules.AsInlineBlock(f);
        }

        await sse.Emit("turn.start", ("sessionId", sessionId), ("provider", prov.Name), ("model", agent.Profile.Model),
            ("modelRef", new JsonObject { ["profileId"] = prov.Name, ["modelId"] = agent.Profile.Model }), ("attachments", files.Count));
        if (files.Count > 0)
        {
            await sse.Emit("notice", ("code", "attachments"), ("message", language.Pick("Attachments sent to the model: ", "Adjuntos enviados al modelo: ") + string.Join(", ", files.Select(f => f.Name))));
        }

        // Tools: the ones the panel switched on and that exist here, if the model can really run them.
        IList<ITool> tools = services.GetRequiredService<ToolCatalog>().Select(options.Tools);
        if (tools.Count > 0 && !ToolsReachModel(agent.Profile))
        {
            await sse.Emit("notice", ("code", "tools.unsupported"), ("message", language.Pick(
                "This provider does not run the framework's tools with this configuration (claude-code needs ToolMode InProcess or Tags; or the profile declares ToolSupport=false): the model will not see them.",
                "Este proveedor no ejecuta las herramientas del framework con esta configuración (claude-code necesita ToolMode InProcess o Tags; o el perfil declara ToolSupport=false): el modelo no las verá.")));
            tools = [];
        }

        string? system = agent.SystemPrompt;
        ILlmTemplateStore? store = templates;
        if (system is not null && store is not null && ChatEndpoints.IsTemplateName(system) && await store.ReadAsync(system, ct) is { } template)
        {
            system = template;
        }

        // The step streams unless the profile or provider say otherwise, so the chat gets text.delta as the model writes.
        // A copy: the reasoning of this turn must not reach the profile's configuration.
        LlmInferenceSettings inference = new() { Options = agent.Profile.Inference?.Options?.DeepClone() as JObject ?? [] };
        if (agent.Profile.Inference?.GetOption<bool?>(nameof(LlmInferenceSettings.UseStreaming)) is null && prov.Inference?.GetOption<bool?>(nameof(LlmInferenceSettings.UseStreaming)) is null)
        {
            inference.Options[nameof(LlmInferenceSettings.UseStreaming)] = true;
        }

        // The reasoning chosen in the chat replaces, for this turn only, the key the service marks as its reasoning option.
        if (options.Reasoning is not null)
        {
            if (TurnReasoning.Marked(prov) is { } marked)
            {
                foreach (JProperty same in inference.Options.Properties().Where(p => p.Name.Equals(marked.Key, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    same.Remove();
                }

                inference.Options[marked.Key] = TurnReasoning.ToToken(marked.Property, options.Reasoning);
            }
            else
            {
                await sse.Emit("notice", ("code", "reasoning.unsupported"), ("message", language.Pick(
                    $"The service of '{prov.Name}' declares no reasoning option: '{options.Reasoning}' is ignored.",
                    $"El servicio de '{prov.Name}' no declara una opción de razonamiento: se ignora '{options.Reasoning}'.")));
            }
        }

        // The system prompt goes as the step's own: the turn's agent has none, or it would be sent twice (agent + step).
        LlmAgent turnAgent = LlmAgent.FromProfile(new LlmProfile { Provider = prov, Model = agent.Profile.Model, Inference = inference });
        TimeSpan timeLimit = TimeSpan.FromMinutes(options.TurnTimeoutMinutes ?? TurnTimeout.Configured(services.GetRequiredService<IConfiguration>()));
        ChatTurnStep step = new("kitsdemo-chat", turnAgent, userText, system)
        {
            Timeout = timeLimit,
            Tools = tools,
            ToolResultRetention = options.ForgetToolResults ? AITaskAgent.Configuration.ToolResultRetention.Discard : AITaskAgent.Configuration.ToolResultRetention.Full,
            MaxToolIterations = options.MaxToolIterations ?? ToolIterations.Configured(services.GetRequiredService<IConfiguration>()),
            Hooks = new LlmStepHooks
            {
                OnToolLimit = _ => Task.FromResult(ToolLimitDecision.FinalAnswer("You have reached the tool call limit of this turn. Answer now with what you have, without asking for more tools.")),
                OnConversationCreated = media.Count == 0
                    ? null
                    : args =>
                    {
                        args.Conversation.AddUserMessage("Files attached to the next message.", media);
                        return Task.CompletedTask;
                    },
            },
        };

        ConversationContext conversation = new(1_000_000, prov.Service.EstimateTokenCount);
        foreach (Message past in session.History)
        {
            if (!options.ForgetToolResults || (past.Role != "tool" && past.ToolCalls is not { Count: > 0 }))
            {
                conversation.AddMessage(past);
            }
        }

        LlmPipelineContext context = new(services.GetRequiredService<IEventChannel>(), services) { Conversation = conversation };

        // What this turn adds to the conversation, copied before the framework rewinds it: an interrupted turn keeps it.
        int before = conversation.History.Messages.Count;
        List<Message> seen = [];
        step.BeforeFinalize = () => seen = [.. conversation.History.Messages.Skip(before)];

        // The files create_download makes in this turn belong to this chat session (GET /api/files?sid=chat:{sessionId}).
        context.Metadata[DownloadStore.SessionMetadataKey] = DownloadSession;
        StringBuilder answer = new();
        int prompt = 0, completion = 0;
        string reason = "completed";
        string? failure = null;
        string? finalText = null;

        int calls = 0;
        bool needBreak = false, streamed = false;
        ConcurrentDictionary<string, ConcurrentQueue<string>> open = new(StringComparer.Ordinal);
        await using IEventSubscription subscription = services.GetRequiredService<IEventChannel>().CreateSubscription(capacity: 4000, correlationId: context.CorrelationId);
        Task reader = Task.Run(async () =>
        {
            async Task Text(string delta)
            {
                if (needBreak)
                {
                    needBreak = false;
                    delta = "\n\n" + delta;
                }

                answer.Append(delta);
                await sse.Emit("text.delta", ("text", delta));
            }

            await foreach (IProgressEvent e in subscription.Reader.ReadAllAsync(CancellationToken.None))
            {
                switch (e)
                {
                    case LlmResponseEvent r when r.FinishReason == AITaskAgent.LLM.Constants.FinishReason.Streaming:
                        if (r.Content.Length > 0)
                        {
                            if (r.IsThinking)
                            {
                                await sse.Emit("thinking.delta", ("text", r.Content));
                            }
                            else
                            {
                                streamed = true;
                                await Text(r.Content);
                            }
                        }

                        break;
                    case LlmResponseEvent r:
                        if (!r.IsThinking)
                        {
                            // A provider that did not stream: the whole answer arrives here.
                            if (!streamed && !string.IsNullOrEmpty(r.Content))
                            {
                                await Text(r.Content);
                            }

                            streamed = false;
                            prompt += r.PromptTokens ?? 0;
                            completion += r.CompletionTokens ?? 0;
                        }

                        break;
                    case ToolStartedEvent s:
                        string callId = "tc" + (++calls);
                        open.GetOrAdd(s.ToolName, _ => new()).Enqueue(callId);
                        await sse.Emit("tool.started", ("callId", callId), ("name", s.ToolName), ("where", "server"), ("input", ParseJson(Data(s.AdditionalData, LlmTool.ParametersDataKey))));
                        break;
                    case ToolCompletedEvent t:
                        string id = open.TryGetValue(t.ToolName, out ConcurrentQueue<string>? q) && q.TryDequeue(out string? queued) ? queued : "tc" + (++calls);
                        string output = t.Success ? Data(t.AdditionalData, LlmTool.ResultDataKey) : t.ErrorMessage ?? string.Empty;
                        bool cut = output.Length > MaxToolOutputChars;
                        List<(string, JsonNode?)> fields =
                        [
                            ("callId", id), ("name", t.ToolName), ("ok", t.Success), ("elapsedMs", (long)t.Duration.TotalMilliseconds),
                            ("summary", Summary(output)), ("output", cut ? output[..MaxToolOutputChars] : output),
                        ];
                        if (cut) { fields.Add(("outputTruncated", true)); }
                        if (!t.Success) { fields.Add(("errorCode", "tool.failed")); }
                        await sse.Emit("tool.completed", [.. fields]);
                        if (t.Success && t.ToolName == CreateDownloadTool.ToolName)
                        {
                            // The file the model made: the panel lists it from here (the message is the tool's JSON).
                            await sse.Emit("notice", ("code", FileNotice), ("message", output));
                        }

                        needBreak = answer.Length > 0;
                        break;
                    default:
                        break;
                }
            }
        }, CancellationToken.None);

        try
        {
            IStepResult result = await new Pipeline().ExecuteAsync("kitsdemo-chat", [step], new LlmStringStepResult(step) { Content = userText }, context, pipelineTimeout: timeLimit + TimeSpan.FromMinutes(1), cancellationToken: ct);
            if (result.HasError)
            {
                failure = result.Error?.Message ?? language.Pick("The model step failed.", "El paso del modelo falló.");
            }
            else
            {
                finalText = result.Value as string;
            }
        }
        catch (OperationCanceledException)
        {
            reason = "cancelled";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            failure = e.Message;
        }
        finally
        {
            await subscription.DisposeAsync();
            await reader;
        }

        // The step's own value is the fallback when no event carried text. Decided only now, with the subscription drained: before, a fast
        // model could finish while its events were still buffered and the answer went out twice.
        if (failure is null && answer.Length == 0 && !string.IsNullOrEmpty(finalText))
        {
            answer.Append(finalText);
            await sse.Emit("text.delta", ("text", finalText));
        }

        if (failure is not null)
        {
            await sse.Fail("llm.failed", ChatEndpoints.Safe(failure, prov.ApiKey));
            reason = "error";
        }
        else if (prompt > 0 || completion > 0)
        {
            await sse.Emit("usage", ("provider", prov.Name), ("model", agent.Profile.Model), ("inputTokens", prompt), ("outputTokens", completion));
        }

        // The history keeps what was said, also a cut answer, so the next turn has the context (attachments are not kept: one turn only).
        // A turn that ended leaves in the conversation what was said and the tool traffic it keeps; so does a cancelled or
        // failed one, with the calls that got their result.
        if (failure is null && reason == "completed")
        {
            List<Message> said = [.. conversation.History.Messages.Where(m => m.Role != "system")];
            session.History.Clear();
            session.History.AddRange(said);
        }
        else if (options.ForgetToolResults)
        {
            session.Remember(userText, answer.ToString());
        }
        else
        {
            session.RememberInterrupted(userText, seen, answer.ToString());
        }

        await sse.Emit("done", ("reason", reason), ("toolCalls", calls));
    }

    /// <summary><c>/demo</c>: a simulated tool call, a reasoning line and a fixed Markdown, with no model. Shows what the panel switches.</summary>
    private async Task RunDemoAsync(CancellationToken ct)
    {
        await sse.Emit("turn.start", ("sessionId", sessionId), ("provider", "demo"), ("model", "none"));
        await sse.Emit("thinking.delta", ("text", DemoReply.Reasoning));
        await sse.Emit("tool.started", ("callId", "demo1"), ("name", "get_current_time"), ("where", "server"), ("input", new JsonObject()));
        await sse.Emit("tool.completed", ("callId", "demo1"), ("name", "get_current_time"), ("ok", true), ("elapsedMs", 1), ("summary", "simulated: no tool was run"), ("output", "simulated by /demo"));
        StringBuilder shown = new();
        foreach (string chunk in Chunks(DemoReply.Markdown, 120))
        {
            ct.ThrowIfCancellationRequested();
            shown.Append(chunk);
            await sse.Emit("text.delta", ("text", chunk));
            await Task.Delay(5, CancellationToken.None);
        }

        session.Remember(text, shown.ToString());
        await sse.Emit("done", ("reason", "completed"), ("toolCalls", 1));
    }

    /// <summary>
    /// <c>/demo … fichero …</c> (or <c>/demo file</c>): creates a real sample file in this chat's session with the <see cref="DownloadStore"/>, with
    /// no model, and answers as a model would: <c>tool.started</c>, <c>tool.completed</c>, the <c>kd.file</c> notice and a
    /// text with the Markdown link.
    /// </summary>
    private async Task RunDemoFileAsync(CancellationToken ct)
    {
        await sse.Emit("turn.start", ("sessionId", sessionId), ("provider", "demo"), ("model", "none"));
        string content = DemoReply.FileContent(language);
        JsonObject input = new() { ["name"] = DemoReply.FileName, ["content"] = content };
        await sse.Emit("tool.started", ("callId", "demo1"), ("name", CreateDownloadTool.ToolName), ("where", "server"), ("input", input));
        DownloadEntry entry;
        try
        {
            entry = services.GetRequiredService<DownloadStore>().Create(DownloadSession, DemoReply.FileName, content);
        }
        catch (DownloadException e)
        {
            await sse.Emit("tool.completed", ("callId", "demo1"), ("name", CreateDownloadTool.ToolName), ("ok", false), ("elapsedMs", 1),
                ("summary", Summary(e.Message)), ("output", e.Message), ("errorCode", "tool.failed"));
            await sse.Emit("done", ("reason", "completed"), ("toolCalls", 1));
            return;
        }

        string output = CreateDownloadTool.ResultJson(entry);
        await sse.Emit("tool.completed", ("callId", "demo1"), ("name", CreateDownloadTool.ToolName), ("ok", true), ("elapsedMs", 1),
            ("summary", Summary(output)), ("output", output));
        await sse.Emit("notice", ("code", FileNotice), ("message", output));
        ct.ThrowIfCancellationRequested();
        string reply = DemoReply.FileReply(entry.Name, entry.Url, language);
        await sse.Emit("text.delta", ("text", reply));
        session.Remember(text, reply);
        await sse.Emit("done", ("reason", "completed"), ("toolCalls", 1));
    }

    private static IEnumerable<string> Chunks(string value, int size)
    {
        for (int i = 0; i < value.Length; i += size)
        {
            yield return value.Substring(i, Math.Min(size, value.Length - i));
        }
    }

    private async Task Reject(string code, string message)
    {
        await sse.Emit("turn.start", ("sessionId", sessionId));
        await sse.Fail(code, message);
        await sse.Emit("done", ("reason", "error"));
    }

    /// <summary>
    /// Whether the framework tools reach the model: not when the profile or provider declares <c>ToolSupport=false</c>, and on claude-code only with
    /// <c>ToolMode</c> InProcess or Tags (in Native it runs its own tools and ignores the request's).
    /// </summary>
    internal static bool ToolsReachModel(LlmProfile profile)
    {
        if ((profile.Inference?.GetOption<bool?>(nameof(LlmInferenceSettings.ToolSupport)) ?? profile.Provider.Inference?.GetOption<bool?>(nameof(LlmInferenceSettings.ToolSupport))) == false)
        {
            return false;
        }

        if (!string.Equals(profile.Provider.Service.Name, AITaskAgent.ClaudeCode.ClaudeCodeLlmService.ServiceName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? mode = profile.Inference?.GetOption<string>(AITaskAgent.ClaudeCode.ClaudeCodeSettings.ToolModeKey) ?? profile.Provider.Inference?.GetOption<string>(AITaskAgent.ClaudeCode.ClaudeCodeSettings.ToolModeKey);
        return mode is not null && (mode.Equals("InProcess", StringComparison.OrdinalIgnoreCase) || mode.Equals("Tags", StringComparison.OrdinalIgnoreCase));
    }

    private static string Data(Dictionary<string, object>? data, string key) => data is not null && data.TryGetValue(key, out object? v) ? v as string ?? v?.ToString() ?? string.Empty : string.Empty;

    private static JsonNode? ParseJson(string json)
    {
        try
        {
            return string.IsNullOrWhiteSpace(json) ? new JsonObject() : JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return JsonValue.Create(json);
        }
    }

    private static string Summary(string output)
    {
        string flat = output.ReplaceLineEndings(" ").Trim();
        return flat.Length > 160 ? flat[..160] + "..." : flat;
    }
}
