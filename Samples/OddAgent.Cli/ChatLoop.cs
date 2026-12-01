using OddAgent.Host;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OddAgent.Cli;

/// <summary>Where the console reads from and writes to, and how it behaves (tests inject all of it).</summary>
/// <param name="Input">Reader of the user's lines.</param>
/// <param name="Output">Writer of everything the user sees.</param>
/// <param name="Interactive">True when a person answers (stdin is a terminal): permissions are asked; false: they are denied unless granted by <c>--grant</c>.</param>
/// <param name="Quiet">Hide the progress lines.</param>
/// <param name="Grants">Names granted without asking (non interactive mode).</param>
/// <param name="Color">Dim the progress lines with ANSI codes.</param>
public sealed record ChatIo(TextReader Input, TextWriter Output, bool Interactive, bool Quiet, IReadOnlyList<string> Grants, bool Color = false);

/// <summary>
/// The conversation: a prompt, one turn per line, and the follow-up each status asks for (an answer, a yes/no on a command, the choice of a suspended run).
/// It only talks to <see cref="TurnService"/> (the HTTP host's own service) and to the conversation's event feed.
/// </summary>
public sealed class ChatLoop(TurnService turns, ConversationStore store, ChatIo io)
{
    private const string Prompt = "tu> ";

    /// <summary>Words that end the session.</summary>
    private static readonly string[] ExitWords = ["/salir", "/exit", "/quit"];

    private string? _conversationId;
    private long _cursor;
    private decimal _lastTotal;

    /// <summary>The conversation id (set after <see cref="RunAsync"/> started).</summary>
    public string? ConversationId => _conversationId;

    /// <summary>The accumulated cost of the conversation reported by the last turn.</summary>
    public decimal TotalCostUsd => _lastTotal;

    /// <summary>Reads lines until the end of input or an exit word. Returns the exit code (0).</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        // The conversation is created up front: its event feed exists before the first turn, so progress can be shown from the start.
        Conversation conversation = store.Create();
        _conversationId = conversation.Id;
        io.Output.WriteLine($"Conversacion {conversation.Id}. Escribe tu peticion; /salir termina.");

        Pending pending = Pending.None;
        while (!cancellationToken.IsCancellationRequested)
        {
            io.Output.Write(Prompt);
            io.Output.Flush();
            string? line = await io.Input.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                io.Output.WriteLine();
                if (pending.Kind != PendingKind.None)
                {
                    io.Output.WriteLine("Fin de la entrada con una respuesta pendiente: " + pending.Describe());
                }

                return 0;
            }

            line = line.Trim();
            if (!io.Interactive)
            {
                io.Output.WriteLine(line);
            }

            if (line.Length == 0)
            {
                continue;
            }

            if (ExitWords.Contains(line, StringComparer.OrdinalIgnoreCase))
            {
                return 0;
            }

            TurnRequest request = pending.Kind == PendingKind.Suspended
                ? new TurnRequest { IdConversacion = conversation.Id, IdContexto = pending.ContextId, Message = pending.ChoiceFor(line) }
                : new TurnRequest { IdConversacion = conversation.Id, Message = line };

            pending = Pending.None;
            try
            {
                pending = await ExecuteAsync(conversation, request, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                io.Output.WriteLine("Turno cancelado.");
                return 0;
            }
        }

        return 0;
    }

    /// <summary>One request plus the permission answers it triggers (a granted or denied command resumes the plan, which may ask again).</summary>
    private async Task<Pending> ExecuteAsync(Conversation conversation, TurnRequest first, CancellationToken cancellationToken)
    {
        TurnRequest request = first;
        while (true)
        {
            TurnResponse? response = await TurnAsync(conversation, request, cancellationToken);
            if (response is null)
            {
                return Pending.None;
            }

            switch (response.Status)
            {
                case TurnStatus.Done:
                    io.Output.WriteLine();
                    io.Output.WriteLine(response.Response ?? "(sin texto)");
                    if (response.Outcome is { Length: > 0 })
                    {
                        io.Output.WriteLine(Dim($"[resultado: {response.Outcome}]"));
                    }

                    return Pending.None;
                case TurnStatus.AwaitingUser:
                    io.Output.WriteLine();
                    io.Output.WriteLine("El agente pregunta: " + response.Question);
                    io.Output.WriteLine("(tu siguiente linea es la respuesta)");
                    return new Pending(PendingKind.Question, null, null);
                case TurnStatus.Suspended:
                    io.Output.WriteLine();
                    io.Output.WriteLine("El agente espera una decision: " + response.Question);
                    if (response.Error is { Length: > 0 })
                    {
                        io.Output.WriteLine("Respuesta rechazada: " + response.Error);
                    }

                    IReadOnlyList<string> labels = OptionLabels(response.Options);
                    for (int i = 0; i < labels.Count; i++)
                    {
                        io.Output.WriteLine($"  {i + 1}) {labels[i]}");
                    }

                    if (labels.Count == 0 && response.Options is not null)
                    {
                        io.Output.WriteLine("  opciones: " + response.Options.ToJsonString());
                    }

                    io.Output.WriteLine(labels.Count > 0 ? "(escribe el numero o el texto de la opcion)" : "(tu siguiente linea es la respuesta)");
                    return new Pending(PendingKind.Suspended, response.IdContexto, labels);
                case TurnStatus.AwaitingPermission:
                    PermissionInfo info = response.Permission ?? throw new InvalidOperationException("awaiting_permission without a permission.");
                    bool grant = await DecideAsync(info, cancellationToken);
                    request = new TurnRequest { IdConversacion = conversation.Id, Permission = new PermissionReply { Command = info.Command, Grant = grant } };
                    continue;
                case TurnStatus.CostLimit:
                    io.Output.WriteLine();
                    io.Output.WriteLine("Tope de coste alcanzado: " + response.Error);
                    return Pending.None;
                default:
                    io.Output.WriteLine();
                    io.Output.WriteLine($"El turno termino con estado '{response.Status}': {response.Error}");
                    return Pending.None;
            }
        }
    }

    /// <summary>Runs one turn while showing its events; prints the cost line. Null when the host refused the request.</summary>
    private async Task<TurnResponse?> TurnAsync(Conversation conversation, TurnRequest request, CancellationToken cancellationToken)
    {
        Task<TurnResponse> turn = Task.Run(() => turns.RunAsync(request, cancellationToken), CancellationToken.None);
        while (true)
        {
            FeedRead read = conversation.Feed.ReadAfter(_cursor);
            PrintEvents(read);
            if (turn.IsCompleted)
            {
                break;
            }

            await Task.WhenAny(turn, read.Signal);
        }

        TurnResponse response;
        try
        {
            response = await turn;
        }
        catch (HostException e)
        {
            PrintEvents(conversation.Feed.ReadAfter(_cursor));
            io.Output.WriteLine($"Rechazado por el anfitrion ({e.Code}): {e.Message}");
            return null;
        }

        PrintEvents(conversation.Feed.ReadAfter(_cursor));
        _lastTotal = response.CostUsd;
        io.Output.WriteLine(Dim($"[coste: turno {Usd(response.TurnCostUsd)} USD, acumulado {Usd(response.CostUsd)} USD]"));
        return response;
    }

    private void PrintEvents(FeedRead read)
    {
        foreach (FeedEvent evt in read.Events)
        {
            _cursor = evt.Id;
            if (!io.Quiet && EventLine.Summarize(evt) is { } text)
            {
                io.Output.WriteLine(Dim("  . " + text));
            }
        }
    }

    private async Task<bool> DecideAsync(PermissionInfo info, CancellationToken cancellationToken)
    {
        io.Output.WriteLine();
        io.Output.WriteLine("El agente pide ejecutar un comando fuera de la lista blanca:");
        io.Output.WriteLine($"  comando: {info.Command}");
        io.Output.WriteLine($"  args:    {(info.Args.Count == 0 ? "(ninguno)" : string.Join(' ', info.Args))}");
        io.Output.WriteLine($"  motivo:  {info.Reason ?? "(sin motivo)"}");
        io.Output.WriteLine($"  riesgo:  {info.Risk}");

        // A shell interpreter is never granted, by a person or by --grant: the host refuses it too.
        if (CommandNames.Problem(info.Command) is { } problem)
        {
            io.Output.WriteLine($"  -> denegado automaticamente: {problem}.");
            return false;
        }

        if (!io.Interactive)
        {
            bool granted = io.Grants.Contains(info.Command, StringComparer.OrdinalIgnoreCase);
            io.Output.WriteLine(granted ? "  -> concedido (--grant)." : "  -> denegado (modo no interactivo; usa --grant <nombre>).");
            return granted;
        }

        io.Output.Write($"Permitir '{info.Command}'? [s/N] ");
        io.Output.Flush();
        string? answer = await io.Input.ReadLineAsync(cancellationToken);
        bool yes = answer is not null && answer.Trim().ToLowerInvariant() is "s" or "si" or "sí" or "y" or "yes";
        io.Output.WriteLine(yes ? "  -> concedido." : "  -> denegado.");
        return yes;
    }

    private string Dim(string text) => io.Color ? "\u001b[90m" + text + "\u001b[0m" : text;

    private static string Usd(decimal value) => value.ToString("0.0000", CultureInfo.InvariantCulture);

    /// <summary>The labels of a suspension's options: an array of strings, or of objects with a label-like text property.</summary>
    internal static IReadOnlyList<string> OptionLabels(JsonNode? options)
    {
        JsonNode? list = options is JsonObject obj ? (obj["options"] ?? obj["choices"]) : options;
        if (list is not JsonArray array)
        {
            return [];
        }

        List<string> labels = [];
        foreach (JsonNode? item in array)
        {
            switch (item)
            {
                case JsonValue value when value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text):
                    labels.Add(text);
                    break;
                case JsonObject o:
                    string? label = new[] { "label", "choice", "value", "name", "id", "title" }
                        .Select(k => o[k] is JsonValue v && v.TryGetValue(out string? t) ? t : null)
                        .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
                    if (label is not null)
                    {
                        labels.Add(label);
                    }

                    break;
            }
        }

        return labels;
    }

    private enum PendingKind
    {
        None,
        Question,
        Suspended
    }

    private sealed record Pending(PendingKind Kind, string? ContextId, IReadOnlyList<string>? Labels)
    {
        public static Pending None { get; } = new(PendingKind.None, null, null);

        public string Describe() => Kind == PendingKind.Suspended ? "decision de un run suspendido (idContexto " + ContextId + ")" : "respuesta a la pregunta del agente";

        /// <summary>A number picks the option of that position; any other text is the answer as typed.</summary>
        public string ChoiceFor(string line)
            => Labels is { Count: > 0 } && int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 1 && n <= Labels.Count ? Labels[n - 1] : line;
    }
}

/// <summary>One line per useful event of the feed (what the workflow is doing); null for the ones that add nothing.</summary>
internal static class EventLine
{
    /// <summary>The summary of <paramref name="evt"/>, or null when it is not worth a line.</summary>
    public static string? Summarize(FeedEvent evt)
    {
        JsonObject? data;
        try
        {
            data = JsonNode.Parse(evt.Json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        if (data is null)
        {
            return null;
        }

        string? Text(string key) => data[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        bool? Flag(string key) => data[key] is JsonValue v && v.TryGetValue(out bool b) ? b : null;

        switch (evt.Type)
        {
            case "step.started":
                // The workflow labels its main steps with a display text; the other ~100 are plumbing.
                return Text("display") is { Length: > 0 } start ? "paso: " + start : null;
            case "step.completed":
                if (Flag("success") == false)
                {
                    return $"paso FALLIDO: {Text("stepName")} {Text("error")}".TrimEnd();
                }

                return Text("display") is { Length: > 0 } end ? "  hecho: " + end : null;
            case "step.timeout":
                return "limite de tiempo en " + Text("stepName");
            case "loop.exhausted":
                return $"bucle agotado: {Text("loopName")}";
            case "pipeline.suspended":
                return "el flujo queda a la espera de una decision";
            case "tool.started":
                return $"tool: {Text("toolName")}" + (Text("display") is { Length: > 0 } d ? " " + d : "");
            case "tool.completed":
                return Flag("success") == false ? $"tool {Text("toolName")} fallo: {Text("error")}" : null;
            case "llm.response":
                // Only final answers of a call (no streaming); a call that asks for tools is shown by its tool.started lines.
                string content = (Text("content") ?? "").ReplaceLineEndings(" ");
                string cost = data["costUsd"] is JsonValue c && c.TryGetValue(out decimal usd) ? $" {usd.ToString("0.0000", CultureInfo.InvariantCulture)} USD" : "";
                if (content.Length == 0)
                {
                    return null;
                }

                return $"modelo {Text("model")}{cost}: " + (content.Length > 110 ? content[..110] + "..." : content);
            default:
                return null;
        }
    }
}
