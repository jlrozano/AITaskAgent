using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OddAgent.Cli;
using OddAgent.Host;
using System.Globalization;

namespace OddAgent.Sim;

/// <summary>
/// The conversation of the simulator: one turn per <c>--message</c> of the SAME conversation, through the host's own <see cref="TurnService"/> and
/// <see cref="ConversationStore"/> (the logic of permissions, questions, suspended runs and continuity is the host's, not repeated here). Before each turn
/// <c>status.json</c> says the engine is running; after it <c>turns/turn-N.json</c> holds the summary.
/// </summary>
internal sealed class SimSession(
    CliServices services, SimOptions options, IReadOnlyList<string> autoAnswers, FileBridgeLlmService bridge, BridgeStatus status, TraceLog trace, BridgePaths paths, TextWriter output)
{
    private readonly List<JObject> _turns = [];

    /// <summary>Runs every message. Returns 0 when all turns ended, 3 when one failed (the rest is not run).</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        Queue<string> messages = new(options.Messages);
        Queue<string> auto = new(autoAnswers);
        Conversation conversation = services.Store.Create();
        status.Begin(options.Messages.Count);
        trace.Add("conversation", ("id", conversation.Id), ("messages", new JArray(options.Messages)));

        string? suspendedContext = null;
        IReadOnlyList<string> suspendedLabels = [];
        string? openKind = null;
        int turn = 0;
        string? failure = null;
        while (messages.Count > 0 || (openKind is not null && auto.Count > 0))
        {
            string message = messages.Count > 0 ? messages.Dequeue() : auto.Dequeue();
            turn++;
            bridge.Turn = turn;
            status.Running(turn);
            trace.Add("turn-start", ("turn", turn), ("message", message), ("viaAutoAnswer", options.Messages.Count < turn));
            Write($"turno {turn}: {TraceLog.Clip(message, 120)}");

            TurnRequest request = suspendedContext is not null
                ? new TurnRequest { IdConversacion = conversation.Id, IdContexto = suspendedContext, Message = ChoiceFor(message, suspendedLabels) }
                : new TurnRequest { IdConversacion = conversation.Id, Message = message };
            int firstRequest = bridge.RequestsWritten + 1;
            List<JObject> permissions = [];
            TurnResponse? response = null;
            string? rejected = null;
            try
            {
                response = await RunWithPermissionsAsync(conversation, request, permissions, cancellationToken);
            }
            catch (HostException e)
            {
                rejected = $"El anfitrion rechazo el turno ({e.Code}): {e.Message}";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                rejected = "Simulacion cancelada.";
            }

            JObject summary = Summarize(turn, message, response, rejected, permissions, firstRequest);
            string file = Path.Combine(paths.Turns, $"turn-{turn}.json");
            AtomicFile.Write(file, summary.ToString(Formatting.Indented));
            _turns.Add(new JObject { ["turn"] = turn, ["status"] = summary["status"], ["file"] = $"turns/turn-{turn}.json" });
            trace.Add("turn-end", ("turn", turn), ("status", summary["status"]), ("costUsd", summary["costUsd"]), ("error", summary["error"]));
            Write($"turno {turn} termino: {summary["status"]}");

            string state = (string?)summary["status"] ?? "failed";
            suspendedContext = state == TurnStatus.Suspended ? response?.IdContexto : null;
            suspendedLabels = state == TurnStatus.Suspended ? ChatLoop.OptionLabels(response?.Options) : [];
            openKind = state is TurnStatus.AwaitingUser or TurnStatus.Suspended ? state : null;
            if (state is TurnStatus.Failed or TurnStatus.CostLimit)
            {
                failure = (string?)summary["error"] ?? state;
                break;
            }
        }

        int skipped = messages.Count;
        JObject result = new()
        {
            ["conversation"] = conversation.Id,
            ["turns"] = new JArray(_turns),
            ["lastStatus"] = _turns.Count > 0 ? _turns[^1]["status"] : null,
            ["openQuestion"] = openKind,
            ["skippedMessages"] = skipped,
            ["requestsWritten"] = bridge.RequestsWritten
        };
        status.Finish(failure is not null, result, failure);
        trace.Add("finished", ("failed", failure is not null), ("result", result));
        Write(failure is null ? "simulacion terminada" : "simulacion fallida: " + TraceLog.Clip(failure, 300));
        return failure is null ? 0 : 3;
    }

    /// <summary>One request plus the permission answers it triggers (a granted or denied command resumes the plan, which may ask again).</summary>
    private async Task<TurnResponse> RunWithPermissionsAsync(Conversation conversation, TurnRequest first, List<JObject> permissions, CancellationToken cancellationToken)
    {
        TurnRequest request = first;
        while (true)
        {
            TurnResponse response = await services.Turns.RunAsync(request, cancellationToken);
            if (response.Status != TurnStatus.AwaitingPermission)
            {
                return response;
            }

            PermissionInfo info = response.Permission ?? throw new InvalidOperationException("awaiting_permission without a permission.");
            string? blocked = CommandNames.Problem(info.Command);
            bool grant = blocked is null && options.Grants.Contains(info.Command, StringComparer.OrdinalIgnoreCase);
            permissions.Add(new JObject
            {
                ["command"] = info.Command,
                ["args"] = new JArray(info.Args),
                ["reason"] = info.Reason,
                ["risk"] = info.Risk,
                ["granted"] = grant,
                ["why"] = blocked is not null ? "interprete bloqueado: " + blocked : grant ? "--grant" : "denegado por defecto (usa --grant <nombre>)"
            });
            trace.Add("permission", ("command", info.Command), ("args", new JArray(info.Args)), ("granted", grant));
            request = new TurnRequest { IdConversacion = conversation.Id, Permission = new PermissionReply { Command = info.Command, Grant = grant } };
        }
    }

    private static JObject Summarize(int turn, string message, TurnResponse? response, string? rejected, List<JObject> permissions, int firstRequest)
    {
        JObject summary = new()
        {
            ["turn"] = turn,
            ["message"] = message,
            ["status"] = response?.Status ?? TurnStatus.Failed,
            ["response"] = response?.Response,
            ["question"] = response?.Question,
            ["options"] = response?.Options is { } options ? JToken.Parse(options.ToJsonString()) : null,
            ["permission"] = response?.Permission is { } p ? new JObject { ["command"] = p.Command, ["args"] = new JArray(p.Args), ["reason"] = p.Reason, ["risk"] = p.Risk } : null,
            ["permissionDecisions"] = new JArray(permissions),
            ["idContexto"] = response?.IdContexto,
            ["finalReport"] = response?.FinalReport is { } report ? JToken.Parse(report.ToJsonString()) : null,
            ["error"] = rejected ?? response?.Error,
            ["costUsd"] = response?.CostUsd ?? 0m,
            ["turnCostUsd"] = response?.TurnCostUsd ?? 0m,
            ["firstRequest"] = firstRequest
        };
        return summary;
    }

    /// <summary>A number picks the option of that position; any other text is the answer as typed (what the console does).</summary>
    private static string ChoiceFor(string line, IReadOnlyList<string> labels)
        => labels.Count > 0 && int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 1 && n <= labels.Count ? labels[n - 1] : line;

    private void Write(string line) => output.WriteLine($"[{DateTime.Now:HH:mm:ss}] {line}");
}
