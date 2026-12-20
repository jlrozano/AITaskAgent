using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using AITaskAgent.Agents;
using AITaskAgent.Agents.Events;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using Newtonsoft.Json.Linq;

namespace KitsDemo.Agents;

/// <summary>Who a <see cref="SimulatedAgentsLlm"/> plays.</summary>
public enum SimulatedPersona
{
    Principal,
    Researcher,
    Writer,
    Reviewer,

    /// <summary>The agent creator: lists what it may grant and defines an agent that fits the description.</summary>
    Creator,

    /// <summary>Every agent the creator created: loads its first skill, then does the task.</summary>
    Created,
}

/// <summary>
/// A scripted, deterministic <see cref="ILlmService"/> for the agents demo: no network, no model, no cost. One
/// instance per step, each playing one <see cref="SimulatedPersona"/>; together they walk the whole coordinator flow
/// (parallel launches, a tool of an agent, a question to the user, a question to the coordinator, completion notices,
/// reading results, a user message in the middle, the final answer).
/// </summary>
/// <remarks>
/// Every decision is taken from the request, as a model would: the conversation the step built and the tools it
/// offers. The principal reads the notices exactly as <c>AgentSession</c> composes them (<c>[User message]</c>,
/// <c>[Question to the user timed out]</c>, <c>[Agent processes finished]</c>, <c>[Questions from agents]</c>) and the
/// JSON its coordinator tools return. It is
/// not registered as a provider: the demo builds its profile by hand when a flow asks for the simulated mode.
/// <para>
/// <b>Languages.</b> Everything it writes (replies, reasoning lines, questions and their options, drafts, reports, plans,
/// the agents it creates) is in the <see cref="UiLanguage"/> it was built with: the language of the client that started
/// the flow. The phrases that steer the script are recognised in Spanish and in English whatever that language is (the
/// user may type either), and so are the lines the personas read from each other (<c>**Tono pedido:**</c> /
/// <c>**Requested tone:**</c>, <c>- **Hallazgo</c> / <c>- **Finding</c>, <c>Veredicto</c> / <c>Verdict</c>).
/// </para>
/// <para>
/// Two phrases in the message that starts a flow make the principal ask the user with the coordinator's
/// <c>ask_user</c>; case and accents do not count, and without them the script is the usual one:
/// </para>
/// <list type="bullet">
/// <item><c>pregúntame</c> / <c>ask me</c>: it asks at once, with three options, and launches nothing. The flow stays alive, waiting
/// only for the answer, which arrives as a <c>[User message]</c>: the principal then finds that nothing was launched
/// and runs the usual script on the first request, in that same flow, naming what was chosen.</item>
/// <item><c>pregúntame mientras</c> / <c>ask me while</c>: it launches the agents and asks, with two options, in that same activation. The
/// answer arrives as a <c>[User message]</c> too, and the principal acknowledges it as the answer.</item>
/// </list>
/// <para>
/// Other phrases: <c>pros y contras</c> / <c>pros and cons</c> (a plan with <c>run_plan</c>), <c>rehaz</c> / <c>redo</c>
/// (a report on what earlier flows produced), <c>descárgalo</c> / <c>download it</c> and <c>dame un fichero</c> /
/// <c>give me a file</c> (<c>create_download</c>), <c>crea un agente</c> / <c>create an agent</c> (the agent creator),
/// <c>usa el agente X para …</c> / <c>use the agent X to …</c> (<c>launch_agent</c>) and <c>revis…</c> / <c>review</c>
/// (the reviewer joins the launch).
/// </para>
/// <para>
/// The message that follows a question is always taken as its answer, so the phrases do not count in it. That holds
/// too when the flow that asked died with the question open (a cancellation): the answer then starts a new flow.
/// </para>
/// <para>
/// A message that starts with «para / detén / cancela (al | a la | el) X», or "stop / cancel (the) X", asks to stop an
/// agent: the principal calls <c>cancel_agent</c> with that agent (X is its name, or «investigación», «redactor»,
/// «revisión», "research", "writing", "review"…) and then says what was stopped, or why nothing was. A word that names
/// no agent only counts after «agente» / "agent": «Para mañana…» or "Stop by tomorrow…" is a request.
/// </para>
/// </remarks>
/// <param name="persona">Who it plays.</param>
/// <param name="delay">The base pause of the script (zero: it only yields).</param>
/// <param name="language">The language it writes in.</param>
public sealed partial class SimulatedAgentsLlm(SimulatedPersona persona, TimeSpan delay, UiLanguage language = UiLanguage.En) : ILlmService
{
    public const string ServiceName = "simulated";
    public const string ModelName = "script";

    private string UserQuestion => L("What tone do you prefer: formal or friendly?", "¿Qué tono prefieres: formal o cercano?");
    private string[] UserOptions => language == UiLanguage.Es ? ["Formal", "Cercano"] : ["Formal", "Friendly"];
    private string CoordinatorQuestion => L("Which criterion should I put first in the review: clarity or accuracy?", "¿Qué criterio priorizo en la revisión: claridad o exactitud?");
    private string CoordinatorAnswer => L("Put clarity first and point out any figure that has no source.", "Prioriza la claridad y señala cualquier dato que no tenga fuente.");

    // What the principal asks in each case of «pregúntame» / "ask me" (see IsAsk and IsAskWhile).
    private string FormatQuestion => L("What format do you prefer for the result?", "¿Qué formato prefieres para el resultado?");
    private string AudienceQuestion => L("Who is it aimed at?", "¿A qué público va dirigido?");
    private string[] FormatOptions => language == UiLanguage.Es ? ["Informe detallado", "Resumen ejecutivo", "Lista de puntos"] : ["Detailed report", "Executive summary", "Bullet list"];
    private string[] AudienceOptions => language == UiLanguage.Es ? ["Público general", "Público técnico"] : ["General public", "Technical audience"];
    private string NoAnswer => L("Your answer did not reach me in time: I carry on without it, with what I have.", "No me ha llegado tu respuesta a tiempo: sigo sin ella, con lo que tengo.");

    // «… pros y contras …» / "pros and cons": work whose steps depend on each other, so the principal plans it with run_plan.
    private const string PlanDeclined = "did not approve plan";

    // «rehazlo como informe…» / "redo it as a report": a request on what the earlier flows of the conversation produced.
    private string RedoIntro => L("Here is the report as the writer wrote it, from the earlier note and the research:",
        "Aquí tienes el informe tal como lo ha escrito el redactor, a partir de la nota anterior y de la investigación:");
    private const string LoadSkill = "load_skill";

    // «dame un fichero…», «descárgalo» / "give me a file", "download it": the principal saves a file with create_download
    // and gives its link, not its content.
    private const string DownloadTool = "create_download";
    private string DownloadName => L("note.md", "nota.md");
    private string DownloadSample => L("# Note\n\nSample file of the simulated mode: the principal saved it with `create_download`.\n",
        "# Nota\n\nFichero de ejemplo del modo simulado: lo ha guardado el principal con `create_download`.\n");
    private const string DiagramSkill = "excalidraw-diagrams";
    private const int ChunkChars = 28;

    private static int _callIds;

    /// <summary>The text of the language of this instance.</summary>
    private string L(string en, string es) => language.Pick(en, es);

    /// <inheritdoc/>
    public string Name => ServiceName;

    /// <inheritdoc/>
    public int EstimateTokenCount(string text) => (text?.Length ?? 0) / 4;

    /// <inheritdoc/>
    public int GetMaxContextTokens(string? model = null) => 200_000;

    /// <inheritdoc/>
    public async Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Reply reply = Script(request);
        await PauseAsync(reply.Thinking.Count * reply.ThinkPause + 2, cancellationToken);
        (int prompt, int completion) = Usage(request, reply);
        return LlmResult.Success(
            [
                new LlmResponse
                {
                    Content = reply.Text,
                    Reasoning = reply.Thinking.Count > 0 ? string.Join("\n", reply.Thinking) : null,
                    ToolCalls = reply.Calls.Count > 0 ? [.. reply.Calls] : null,
                    FinishReason = reply.Calls.Count > 0 ? FinishReason.ToolCalls : FinishReason.Stop,
                },
            ],
            tokensUsed: prompt + completion, promptTokens: prompt, completionTokens: completion, model: ModelName);
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Reply reply = Script(request);

        foreach (string thought in reply.Thinking)
        {
            yield return new LlmStreamChunk { Delta = thought + "\n", IsThinking = true };
            await PauseAsync(reply.ThinkPause, cancellationToken);
        }

        foreach (string chunk in Chunks(reply.Text))
        {
            yield return new LlmStreamChunk { Delta = chunk };
            await PauseAsync(1, cancellationToken);
        }

        if (reply.Calls.Count > 0)
        {
            await PauseAsync(2, cancellationToken);
            yield return new LlmStreamChunk
            {
                Delta = "",
                ToolCallUpdates = [.. reply.Calls.Select((c, i) => new ToolCallUpdate { Index = i, ToolCallId = c.Id, FunctionName = c.Name, FunctionArgumentsUpdate = c.Arguments })],
            };
        }

        (int prompt, int completion) = Usage(request, reply);
        yield return new LlmStreamChunk
        {
            Delta = "",
            IsComplete = true,
            FinishReason = reply.Calls.Count > 0 ? FinishReason.ToolCalls : FinishReason.Stop,
            TokensUsed = prompt + completion,
            PromptTokens = prompt,
            CompletionTokens = completion,
        };
    }

    // ───────────────────────────── the script ─────────────────────────────

    /// <summary>What the "model" answers to one request: reasoning lines, text and tool calls.</summary>
    private sealed record Reply(string Text, IReadOnlyList<ToolCall> Calls, IReadOnlyList<string> Thinking, int ThinkPause = 3)
    {
        public static Reply Say(string text, params string[] thinking) => new(text, [], thinking);

        public static Reply Call(IReadOnlyList<ToolCall> calls, params string[] thinking) => new(string.Empty, calls, thinking);
    }

    /// <summary>A tool call of the current turn with its result (null while it has none).</summary>
    private sealed record Done(string Name, string Arguments, string? Result);

    private Reply Script(LlmRequest request)
    {
        IReadOnlyList<Message> messages = request.Conversation.History.Messages;
        int last = -1;
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == LlmConstants.MessageRoles.User)
            {
                last = i;
                break;
            }
        }

        string input = last >= 0 ? messages[last].Content ?? string.Empty : string.Empty;
        List<Done> turn = TurnCalls(messages, last + 1);
        HashSet<string> offered = new((request.Tools ?? []).Select(t => t.Name), StringComparer.OrdinalIgnoreCase);

        return persona switch
        {
            SimulatedPersona.Principal => Principal(request.SystemPrompt, messages, last, input, turn, offered),
            SimulatedPersona.Researcher => Researcher(input, turn, offered),
            SimulatedPersona.Writer => Writer(messages, last, input, turn, offered),
            SimulatedPersona.Creator => Creator(input, turn, offered),
            SimulatedPersona.Created => Created(request.SystemPrompt, input, turn, offered),
            _ => Asker(messages, last, input, offered, AgentToolNames.AskCoordinator, CoordinatorQuestion, null, Review),
        };
    }

    /// <summary>The tool calls the turn has made so far (the messages after the turn's user message), each with its result.</summary>
    private static List<Done> TurnCalls(IReadOnlyList<Message> messages, int from)
    {
        Dictionary<string, string?> results = new(StringComparer.Ordinal);
        for (int i = from; i < messages.Count; i++)
        {
            if (messages[i].Role == LlmConstants.MessageRoles.Tool && messages[i].ToolCallId is { } id)
            {
                results[id] = messages[i].Content;
            }
        }

        List<Done> calls = [];
        for (int i = from; i < messages.Count; i++)
        {
            foreach (ToolCall call in messages[i].ToolCalls ?? [])
            {
                calls.Add(new Done(call.Name, call.Arguments, results.GetValueOrDefault(call.Id)));
            }
        }

        return calls;
    }

    // ── principal ──

    private Reply Principal(string? systemPrompt, IReadOnlyList<Message> messages, int last, string input, List<Done> turn, HashSet<string> offered)
    {
        Notice? notice = Notice.Parse(input);

        // A skill the user called with /name for this turn: it is in the system prompt, and the answer follows it.
        if (turn.Count == 0 && ActiveSkill().Match(systemPrompt ?? string.Empty) is { Success: true } active
            && (notice is null || (notice.UserMessages.Count > 0 && notice.Finished.Count == 0 && notice.Questions.Count == 0)))
        {
            return SkillReply(active.Groups[1].Value, notice is null ? input : notice.UserMessages[^1]);
        }

        // A question this principal asked that no user message has followed: the next user message is its answer.
        int question = OpenQuestion(messages, last);
        if (notice is null)
        {
            // The flow that asked is over (it was cancelled) and the answer starts this one: the request is still the
            // one the question was about.
            string? choice = question >= 0 ? input : null;
            string request = choice is null ? input : RequestBefore(messages, question) ?? input;
            bool canAsk = choice is null && offered.Contains(AgentToolNames.AskUser);
            bool askWhile = canAsk && IsAskWhile(input);

            // «para al writer» as the request that starts a flow: this flow has no process of its own, and the tool says so.
            if (choice is null && StopTarget(input, offered) is { } target)
            {
                return turn.Exists(IsStop) ? Reply.Say(StopText(turn)) : Stop(target);
            }

            if (choice is null && IsRedo(input) && Redo(input, turn, offered) is { } redo)
            {
                return redo;
            }

            if (choice is null && IsPlan(input) && CanPlan(offered))
            {
                return turn.Count == 0 ? ProposePlan(input, null) : PlanLaunched(turn);
            }

            if (choice is null && IsDownload(input) && offered.Contains(DownloadTool))
            {
                return Download(messages, last, input, turn);
            }

            if (turn.Count == 0)
            {
                return canAsk && !askWhile && IsAsk(input)
                    ? Reply.Call([Ask(FormatQuestion, FormatOptions)],
                        L("Before launching anything I need a decision only the user can take.", "Antes de lanzar nada necesito una decisión que solo puede tomar el usuario."),
                        L("I ask them and end the turn.", "Se la pregunto y cierro el turno."))
                    : Launch(request, offered, choice);
            }

            // With the agents launched, the question goes in the same activation; the tool ends the turn.
            Reply launched = Launched(turn, choice);
            return askWhile && turn.TrueForAll(c => c.Name != AgentToolNames.AskUser) && turn.Exists(IsLaunch)
                ? launched with { Calls = [Ask(AudienceQuestion, AudienceOptions)], Thinking = [L("The agents are already working; meanwhile, I ask the user what only they can decide.", "Los agentes ya trabajan; mientras, pregunto al usuario lo que solo él puede decidir.")] }
                : launched;
        }

        bool answers = question >= 0 && notice.UserMessages.Count > 0;

        // A plan: launched in this turn, not approved by the user (their message says what to change), or finished.
        if (CanPlan(offered))
        {
            if (turn.Exists(c => c.Name == AgentToolNames.RunPlan))
            {
                return PlanLaunched(turn);
            }

            if (notice.UserMessages.Count > 0 && notice.Notes.Exists(n => n.Contains(PlanDeclined, StringComparison.Ordinal)))
            {
                string change = notice.UserMessages[^1];
                return IsChange(change)
                    ? Reply.Say(L("OK, I won't run it. Tell me what to change: the steps, the agents or what each one should do, and I'll propose another plan.",
                        "De acuerdo, no lo ejecuto. Dime qué cambio: los pasos, los agentes o lo que debe hacer cada uno, y te propongo otro plan."))
                    : ProposePlan(RequestBefore(messages, last) ?? change, change);
            }

            if (notice.Questions.Count == 0 && notice.Finished.Exists(f => f.Agent == AgentPlanEvents.PlanAgentName))
            {
                return PlanFinished(notice, turn, offered);
            }
        }

        // «descárgalo» to a flow that runs or rests: only a message on its own (no answer, no finished process, no question
        // of an agent to attend), and in a turn that has done nothing else.
        if (!answers && offered.Contains(DownloadTool) && notice.UserMessages.Count > 0 && IsDownload(notice.UserMessages[^1])
            && notice.Finished.Count == 0 && notice.Questions.Count == 0 && turn.TrueForAll(c => c.Name == DownloadTool))
        {
            return Download(messages, last, notice.UserMessages[^1], turn);
        }

        // The agents were launched in this turn (see below): say so and end it.
        if (turn.Exists(IsLaunch))
        {
            return Launched(turn, answers ? notice.UserMessages[0] : null);
        }

        // «para al writer», «detén la investigación»: the stop goes first and alone, so that what is listed next already
        // sees it. A message that answers the principal's question is not a stop.
        if (!turn.Exists(IsStop) && notice.UserMessages.Skip(answers ? 1 : 0).Select(m => StopTarget(m, offered)).FirstOrDefault(t => t is not null) is { } stop)
        {
            return Stop(stop);
        }

        if (turn.TrueForAll(IsStop))
        {
            // First, what the notice asks for: answer the agents, read what finished, and see what is still alive.
            List<ToolCall> calls = [];
            foreach ((string processId, _, string questionId, _) in notice.Questions)
            {
                calls.Add(Call(AgentToolNames.AnswerQuestion, new JObject { ["processId"] = processId, ["questionId"] = questionId, ["answer"] = CoordinatorAnswer }));
            }

            if (notice.Finished.Count > 0)
            {
                calls.Add(Call(AgentToolNames.ReadResults, new JObject { ["processIds"] = new JArray(notice.Finished.Select(f => f.ProcessId)) }));
            }

            calls.Add(Call(AgentToolNames.ListAgents, []));
            return Reply.Call(calls, turn.Count == 0
                ? L("I've been woken up: I deal with what is pending and check which agents are still alive.", "Me han despertado: atiendo lo pendiente y miro qué agentes siguen vivos.")
                : L("I've already asked for the stop: I check which agents are still alive.", "Ya he pedido la parada: miro qué agentes siguen vivos."));
        }

        List<ProcessRow> processes = Processes(turn);
        Dictionary<string, ReadRow> read = ReadRows(turn);

        // The answer to a question asked before launching anything: the request it was about goes ahead now, in this flow.
        if (answers && processes.Count == 0 && RequestBefore(messages, question) is { } pending)
        {
            return Launch(pending, offered, notice.UserMessages[0]);
        }

        // A message of the user to a flow where none of the principal's agents is working nor finished (only a command
        // of the user runs, such as /create-agent): it is a new request.
        if (!answers && !turn.Exists(IsStop) && notice.UserMessages.Count > 0 && processes.Count == 0 && notice.Finished.Count == 0 && notice.Questions.Count == 0)
        {
            return Launch(notice.UserMessages[^1], offered, null);
        }

        string? stopped = StoppedProcess(turn);
        List<ProcessRow> alive = [.. processes.Where(p => p.ProcessId != stopped && p.Status is "running" or "queued" or "waiting_user" or "waiting_coordinator")];
        if (alive.Count > 0)
        {
            return Reply.Say(Prefixed(StopText(turn), Progress(notice, read, alive, answers)));
        }

        // A flow that redoes an earlier result: the writer's new version is the deliverable the user asked for, and it is
        // presented whole, as it was written, instead of being summarised.
        if (!answers && offered.Contains(AgentToolNames.PresentResult) && RequestBefore(messages, last) is { } asked && IsRedo(asked)
            && processes.Count(p => p.Agent == "writer" && p.Status == "completed" && read.ContainsKey(p.ProcessId)) == 1)
        {
            string report = processes.Single(p => p.Agent == "writer" && p.Status == "completed").ProcessId;
            return Reply.Call([Call(AgentToolNames.PresentResult, new JObject { ["processId"] = report, ["intro"] = RedoIntro })],
                L("The writer has delivered the whole report: I present it as it is, without summarising it.", "El redactor ha entregado el informe completo: lo presento tal cual, sin resumirlo."));
        }

        // Nothing is left alive: the final answer needs every result, also those read in earlier activations (their
        // tool results are not kept in the conversation).
        bool complete = processes.All(p => read.ContainsKey(p.ProcessId));
        if (!complete && turn.Count(c => c.Name == AgentToolNames.ReadResults) < 2 && offered.Contains(AgentToolNames.ReadResults))
        {
            return Reply.Call(
                [Call(AgentToolNames.ReadResults, new JObject { ["processIds"] = new JArray(processes.Select(p => p.ProcessId)) })],
                L("No agent is working any more: I read all the results again for the final answer.", "Ya no queda ningún agente trabajando: releo todos los resultados para la respuesta final."));
        }

        return Reply.Say(Prefixed(StopText(turn), Final(notice, processes, read, answers)), L("I have all the results; I write the synthesis.", "Tengo todos los resultados; redacto la síntesis."));
    }

    // ── the phrases that steer the script, in both languages ──

    /// <summary>«pregúntame» / "ask me": the principal asks before launching anything.</summary>
    private static bool IsAsk(string text) => Has(text, "pregúntame") || AskMe().IsMatch(text);

    /// <summary>«pregúntame mientras» / "ask me while": the principal launches and asks in the same activation.</summary>
    private static bool IsAskWhile(string text) => Has(text, "pregúntame mientras") || AskMeWhile().IsMatch(text);

    /// <summary>«pros y contras» / "pros and cons": a plan.</summary>
    private static bool IsPlan(string text) => Has(text, "pros y contras") || Has(text, "pros and cons");

    /// <summary>«rehaz…» / "redo": a request on what the earlier flows produced.</summary>
    private static bool IsRedo(string text) => Has(text, "rehaz") || RedoWord().IsMatch(text);

    /// <summary>The «Cambiar…» / "Change…" option of a plan (or the word alone): what to change comes next.</summary>
    private static bool IsChange(string text)
    {
        string word = text.Trim().TrimEnd('.', '…');
        return (word.Length <= "cambiar".Length && Has(word, "cambiar")) || (word.Length <= "change".Length && Has(word, "change"));
    }

    /// <summary>«descárgalo» / "download it": the last answer as a file.</summary>
    private static bool IsDownloadLast(string text) => Has(text, "descárgalo") || Has(text, "download it");

    private static bool IsDownload(string text) => IsDownloadLast(text) || Has(text, "dame un fichero") || Has(text, "give me a file");

    /// <summary>
    /// A file for the user: first <c>create_download</c> (with «descárgalo», the last answer given in this conversation,
    /// else a sample note), then one sentence with the Markdown link of the tool's JSON; the content is not pasted again.
    /// </summary>
    private Reply Download(IReadOnlyList<Message> messages, int last, string request, List<Done> turn)
    {
        Done? made = turn.LastOrDefault(c => c.Name == DownloadTool);
        if (made is null)
        {
            string content = IsDownloadLast(request) && LastAnswer(messages, last) is { } answer ? answer : DownloadSample;
            return Reply.Call([Call(DownloadTool, new JObject { ["name"] = DownloadName, ["content"] = content })],
                L("The user wants a file: I save it with create_download and give them the link, without pasting the content.",
                    "El usuario quiere un fichero: lo guardo con create_download y le doy el enlace, sin pegar el contenido."));
        }

        try
        {
            if (made.Result is { } result && JObject.Parse(result) is { } file && file.Value<string>("url") is { Length: > 0 } url)
            {
                string name = file.Value<string>("name") ?? DownloadName;
                return Reply.Say(L($"Here is the file to download: [{name}]({url}).", $"Aquí tienes el fichero para descargar: [{name}]({url})."));
            }
        }
        catch (Newtonsoft.Json.JsonException)
        {
        }

        return Reply.Say(L("I could not create the file: ", "No he podido crear el fichero: ") + Excerpt(made.Result ?? L("the tool returned nothing", "la herramienta no devolvió nada"), 200));
    }

    /// <summary>The last answer of the principal in the conversation before <paramref name="last"/> (text, not a tool call), or null.</summary>
    private static string? LastAnswer(IReadOnlyList<Message> messages, int last)
    {
        for (int i = last - 1; i >= 0; i--)
        {
            if (messages[i].Role == LlmConstants.MessageRoles.Assistant && (messages[i].ToolCalls?.Count ?? 0) == 0 && !string.IsNullOrWhiteSpace(messages[i].Content))
            {
                return messages[i].Content;
            }
        }

        return null;
    }

    private static bool CanPlan(HashSet<string> offered) =>
        offered.Contains(AgentToolNames.RunPlan) && new[] { "researcher", "writer", "reviewer" }.All(a => offered.Contains(AgentToolNames.ForAgent(a)));

    private static JObject PlanStep(string agent, string task) => new() { ["type"] = "AgentStep", ["agent"] = agent, ["task"] = task };

    /// <summary>
    /// A request whose steps depend on each other: the pros and the cons researched at the same time, then a report that
    /// consolidates them, then its review, as one plan (run_plan). <paramref name="change"/> is what the user asked to
    /// change in a plan they did not approve.
    /// </summary>
    private Reply ProposePlan(string request, string? change)
    {
        string topic = Excerpt(request, 200);
        JObject plan = new()
        {
            ["title"] = L("Technical report of pros and cons", "Informe técnico de pros y contras"),
            ["brief"] = $"{L(RequestPrefixEn, RequestPrefixEs)} {topic}" + (change is null ? string.Empty : L("\nChange asked for by the user: ", "\nCambio pedido por el usuario: ") + Excerpt(change, 200)),
            ["steps"] = new JArray(
                new JObject
                {
                    ["type"] = "ParallelStep",
                    ["branches"] = new JArray(
                        PlanStep("researcher", L("Research the pros: advantages, benefits and cases where it fits.", "Investiga los pros: ventajas, beneficios y casos en los que encaja.")),
                        PlanStep("researcher", L("Research the cons: drawbacks, risks and costs.", "Investiga los contras: inconvenientes, riesgos y costes."))),
                },
                PlanStep("writer", L("Write a technical report in Markdown that brings the two pieces of research together, with an Excalidraw diagram.",
                    "Redacta un informe técnico en Markdown que consolide las dos investigaciones, con un diagrama Excalidraw.")),
                PlanStep("reviewer", L("Review the report: accuracy, clarity and balance between pros and cons.", "Revisa el informe: exactitud, claridad y equilibrio entre pros y contras."))),
        };
        return Reply.Call([Call(AgentToolNames.RunPlan, plan)],
            change is null
                ? L("The steps depend on each other: research pros and cons (at the same time), bring them together in a report and review it.",
                    "Los pasos dependen unos de otros: investigar pros y contras (a la vez), consolidar en un informe y revisarlo.")
                : L("The user wants changes: I redo the plan with them.", "El usuario quiere cambios: rehago el plan con ellos."),
            L("I plan it with run_plan: the coordinator passes each step what the previous one produced.", "Lo planifico con run_plan: el coordinador pasa a cada paso lo que produjo el anterior."));
    }

    /// <summary>What run_plan answered in this turn: the plan runs (or it was refused).</summary>
    private Reply PlanLaunched(List<Done> turn)
    {
        Done call = turn.Last(c => c.Name == AgentToolNames.RunPlan);
        if (TryObject(call.Result) is { } json && json["processId"] is { } planId)
        {
            int steps = json["steps"] is JArray rows ? rows.Count : 0;
            return Reply.Say(L(
                $"I've started the plan {planId} ({steps} agent steps): first the pros and the cons at the same time, then the report and its review. I'll let you know when it finishes.",
                $"He puesto en marcha el plan {planId} ({steps} pasos de agente): primero los pros y los contras a la vez, luego el informe y su revisión. Te aviso cuando termine."));
        }

        string why = Excerpt(call.Result ?? L("no answer", "sin respuesta"), 240);
        return Reply.Say(L($"I could not start the plan: {why}", $"No he podido poner en marcha el plan: {why}"));
    }

    /// <summary>
    /// A plan finished: read it (its result is the review, and it lists its steps), then present the writer's report as it
    /// was written, with the reviewer's verdict in the intro.
    /// </summary>
    private Reply PlanFinished(Notice notice, List<Done> turn, HashSet<string> offered)
    {
        (string planId, _, string status) = notice.Finished.Last(f => f.Agent == AgentPlanEvents.PlanAgentName);
        Done? read = turn.LastOrDefault(c => c.Name == AgentToolNames.ReadResults);
        if (read is null)
        {
            return Reply.Call([Call(AgentToolNames.ReadResults, new JObject { ["processIds"] = new JArray(planId) })],
                L($"The plan {planId} has finished: I read its result and its steps.", $"El plan {planId} ha terminado: leo su resultado y sus pasos."));
        }

        JObject? item = null;
        try
        {
            item = JArray.Parse(read.Result ?? "[]").OfType<JObject>().FirstOrDefault(i => i["processId"]?.ToString() == planId);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            // An error text, not results.
        }

        if (status != "completed" || item is null)
        {
            string error = Excerpt(item?["error"]?.ToString() ?? read.Result ?? string.Empty, 300);
            return Reply.Say(L($"The plan {planId} did not finish well ({StatusText(status)}): {error}", $"El plan {planId} no ha terminado bien ({StatusText(status)}): {error}"));
        }

        // The reviewer's verdict, in whichever language the review was written.
        string review = item["result"]?.ToString() ?? string.Empty;
        string verdict = review.ReplaceLineEndings("\n").Split('\n').FirstOrDefault(l => l.Contains("Veredicto", StringComparison.Ordinal) || l.Contains("Verdict", StringComparison.Ordinal))?
            .Replace("- **Veredicto:**", string.Empty, StringComparison.Ordinal).Replace("- **Verdict:**", string.Empty, StringComparison.Ordinal).Trim() ?? L("no verdict", "sin veredicto");
        string? report = (item["steps"] as JArray)?.OfType<JObject>().LastOrDefault(st => st["agent"]?.ToString() == "writer" && st["status"]?.ToString() == "completed")?["processId"]?.ToString();
        if (report is null || !offered.Contains(AgentToolNames.PresentResult))
        {
            return Reply.Say(review);
        }

        string intro = L($"Here is the report of the plan {planId}, as the writer wrote it. The review: {verdict}",
            $"Aquí tienes el informe del plan {planId}, tal como lo ha escrito el redactor. La revisión: {verdict}");
        return Reply.Call([Call(AgentToolNames.PresentResult, new JObject { ["processId"] = report, ["intro"] = intro })],
            L("The plan has finished: I present the writer's report as it is and pass on the reviewer's verdict.", "El plan ha terminado: presento el informe del redactor tal cual y paso el veredicto del revisor."));
    }

    /// <summary>
    /// «rehazlo como informe»: list what the earlier flows left, read their results, and launch the writer with them as
    /// <c>inputs</c>; then say what was launched. Null when no earlier process has a result (the usual script goes on).
    /// </summary>
    private Reply? Redo(string request, List<Done> turn, HashSet<string> offered)
    {
        string writer = AgentToolNames.ForAgent("writer");
        if (!offered.Contains(AgentToolNames.ListAgents) || !offered.Contains(writer))
        {
            return null;
        }

        if (!turn.Exists(c => c.Name == AgentToolNames.ListAgents))
        {
            return Reply.Call([Call(AgentToolNames.ListAgents, [])], L("The user wants to redo something we already did: I check which results the earlier flows left.",
                "El usuario quiere rehacer algo que ya hicimos: miro qué resultados quedan de los flujos anteriores."));
        }

        List<string> earlier = TryObject(turn.Last(c => c.Name == AgentToolNames.ListAgents).Result)?["earlierProcesses"] is JArray rows
            ? [.. rows.OfType<JObject>().Where(r => r["status"]?.ToString() == "completed").Select(r => r["processId"]!.ToString())]
            : [];
        if (earlier.Count == 0)
        {
            return turn.Exists(IsLaunch) ? null : Launch(request, offered, null);
        }

        if (!turn.Exists(c => c.Name == AgentToolNames.ReadResults))
        {
            return Reply.Call([Call(AgentToolNames.ReadResults, new JObject { ["processIds"] = new JArray(earlier) })],
                L("I read those results again to decide what to build on.", "Releo esos resultados para decidir sobre qué construir."));
        }

        if (!turn.Exists(IsLaunch))
        {
            string asked = Excerpt(request, 240);
            string task = L(
                $"Redo as a report, from the input results, this request of the user: {asked}. " +
                "Keep the tone and the audience of the original text and include Excalidraw diagrams where they help.",
                $"Rehaz como informe, a partir de los resultados de entrada, esta petición del usuario: {asked}. " +
                "Mantén el tono y el público del texto original e incluye diagramas de Excalidraw donde ayuden.");
            return Reply.Call([Call(writer, new JObject { ["task"] = task, ["inputs"] = new JArray(earlier) })],
                L("I give the report to the writer with those results as input: the coordinator passes them as they are, I don't copy them into the task.",
                    "Encargo el informe al redactor con esos resultados como entrada: el coordinador se los pasa tal cual, no los copio en la tarea."));
        }

        return Launched(turn, null);
    }

    // ── stopping an agent ──

    private static bool IsStop(Done call) => call.Name == AgentToolNames.Cancel;

    private Reply Stop(string agent) =>
        Reply.Call([Call(AgentToolNames.Cancel, new JObject { ["agent"] = agent, ["reason"] = L("the user asked for it", "lo ha pedido el usuario") })],
            L($"The user wants to stop “{agent}”: I stop it with {AgentToolNames.Cancel}.", $"El usuario quiere parar a «{agent}»: lo detengo con {AgentToolNames.Cancel}."));

    /// <summary>
    /// The agent a message asks to stop: «para / detén / cancela (al | a la | el agente) X» or "stop / cancel (the) (agent) X"
    /// at its start, where X is an agent name or a word of the demo («investigación», «redactor», «revisión», "research",
    /// "writing", "review"…). A word that names no agent offered only counts after «agente» / "agent" («para al agente foo»):
    /// «Para mañana quiero…» or "Stop by tomorrow…" is a request, not a stop.
    /// </summary>
    private static string? StopTarget(string message, HashSet<string> offered)
    {
        if ((StopRequest().Match(message) is { Success: true } es ? es : StopRequestEn().Match(message)) is not { Success: true } m)
        {
            return null;
        }

        string word = m.Groups[2].Value.ToLowerInvariant();
        string plain = new([.. word.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)]);
        string agent = plain switch
        {
            "investigacion" or "investigador" or "investigadora" or "busqueda" or "research" or "search" => "researcher",
            "redaccion" or "redactor" or "redactora" or "borrador" or "escritor" or "escritora" or "writing" or "draft" => "writer",
            "revision" or "revisor" or "revisora" or "review" => "reviewer",
            _ => word,
        };
        return m.Groups[1].Success || offered.Contains(AgentToolNames.ForAgent(agent)) ? agent : null;
    }

    /// <summary>The process the turn's stop named, when it stopped one.</summary>
    private static string? StoppedProcess(List<Done> turn) =>
        turn.LastOrDefault(IsStop)?.Result is { } result && StoppedLine().Match(result) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>What the turn's stop did, for the user; empty when the turn stopped nothing.</summary>
    private string StopText(List<Done> turn)
    {
        if (turn.LastOrDefault(IsStop) is not { } call)
        {
            return string.Empty;
        }

        string agent = TryObject(call.Arguments)?["agent"]?.ToString() ?? TryObject(call.Arguments)?["processId"]?.ToString() ?? "?";
        string result = call.Result ?? string.Empty;
        if (StoppedLine().Match(result) is { Success: true } stopped)
        {
            string id = stopped.Groups[1].Value;
            return L($"I've stopped {agent} ({id}), as you asked; what it had already done is kept.", $"He detenido a {agent} ({id}), como pediste; lo que ya había hecho se conserva.");
        }

        if (result.Contains("already finished", StringComparison.Ordinal) || result.Contains("has no live process", StringComparison.Ordinal))
        {
            return L($"{agent} had already finished: there was nothing to stop.", $"{agent} ya había terminado: no había nada que detener.");
        }

        if (result.Contains("live processes; stop one by its processId", StringComparison.Ordinal))
        {
            string which = Excerpt(result[(result.IndexOf(':', StringComparison.Ordinal) + 1)..], 300);
            return L($"{agent} has several processes running and I don't know which one to stop; tell me which: {which}",
                $"{agent} tiene varios procesos en marcha y no sé cuál parar; dime cuál: {which}");
        }

        string error = Excerpt(result, 200);
        return result.Contains("no process of an agent named", StringComparison.Ordinal)
            ? L($"There is no process of “{agent}” in this flow: there was nothing to stop.", $"No hay ningún proceso de «{agent}» en este flujo: no había nada que detener.")
            : L($"I could not stop {agent}: {error}", $"No he podido detener a {agent}: {error}");
    }

    private static string Prefixed(string first, string then) =>
        first.Length == 0 ? then
        : then.StartsWith("## ", StringComparison.Ordinal) ? then.Insert(then.IndexOf('\n', StringComparison.Ordinal) + 1, "\n" + first + "\n")
        : first + " " + then;

    /// <summary>A launch of the principal: an <c>agent_&lt;name&gt;</c> tool of the catalog, or <c>launch_agent</c> by name.</summary>
    private static bool IsLaunch(Done call) =>
        call.Name == AgentToolNames.LaunchAgent || call.Name.StartsWith(AgentToolNames.LaunchPrefix, StringComparison.Ordinal);

    private static ToolCall Ask(string question, string[] options) =>
        Call(AgentToolNames.AskUser, new JObject { ["question"] = question, ["options"] = new JArray(options.Select(o => (object)o)) });

    /// <summary>
    /// The position of the question the principal asked the user (what its <c>ask_user</c> left as the answer of that
    /// turn) when no user message has followed it; -1 when there is none, or it was answered or timed out.
    /// </summary>
    private static int OpenQuestion(IReadOnlyList<Message> messages, int last)
    {
        for (int i = last - 1; i >= 0; i--)
        {
            string content = messages[i].Content ?? string.Empty;
            if (messages[i].Role == LlmConstants.MessageRoles.Assistant && PrincipalAsked().IsMatch(content))
            {
                return i;
            }

            // A user message since (the request of a later flow, or a notice that carried one), or the notice of its timeout.
            if (messages[i].Role == LlmConstants.MessageRoles.User && (Notice.Parse(content) is not { } notice || notice.UserMessages.Count > 0 || notice.QuestionTimedOut))
            {
                return -1;
            }
        }

        return -1;
    }

    /// <summary>The request the principal was working on when it asked: the last message of the user before that position that is not a notice.</summary>
    private static string? RequestBefore(IReadOnlyList<Message> messages, int position)
    {
        for (int i = position - 1; i >= 0; i--)
        {
            if (messages[i].Role == LlmConstants.MessageRoles.User && messages[i].Content is { } content && Notice.Parse(content) is null)
            {
                return content;
            }
        }

        return null;
    }

    private static bool Has(string text, string phrase) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, phrase, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    /// <summary>Launches the agents of a request; <paramref name="choice"/> is what the user answered to the principal's question about it, or null.</summary>
    private Reply Launch(string request, HashSet<string> offered, string? choice)
    {
        // «usa el agente X para …» / "use the agent X to …": the agent by its name, whatever its origin.
        if (offered.Contains(AgentToolNames.LaunchAgent) && (UseAgent().Match(request) is { Success: true } es ? es : UseAgentEn().Match(request)) is { Success: true } use)
        {
            string task = use.Groups[2].Value.Trim().TrimEnd('.');
            string named = use.Groups[1].Value;
            return Reply.Call(
                [Call(AgentToolNames.LaunchAgent, new JObject { ["agent"] = named.ToLowerInvariant(), ["task"] = task.Length > 0 ? task : Excerpt(request, 240) })],
                L($"The user asks for the agent “{named}” by its name: I launch it with {AgentToolNames.LaunchAgent}.",
                    $"El usuario pide el agente «{named}» por su nombre: lo lanzo con {AgentToolNames.LaunchAgent}."));
        }

        // «crea un agente que …» / "create an agent that …": the agent creator, which leaves the new agent for this conversation.
        string creator = AgentToolNames.ForAgent(AgentCreationOptions.DefaultCreatorName);
        if (offered.Contains(creator) && (Has(request, "crea un agente") || Has(request, "create an agent")))
        {
            return Reply.Call([Call(creator, new JObject { ["task"] = Excerpt(request, 400) })],
                L("I have no agent for this: I ask the agent creator to design one.", "No tengo un agente para esto: le pido al creador de agentes que diseñe uno."));
        }

        string topic = Excerpt(request, 240) + (choice is null ? string.Empty : L(" (the user chose: ", " (el usuario ha elegido: ") + Excerpt(choice, 120) + ")");
        List<(string Agent, string Task)> wanted =
        [
            ("researcher", L("Research and summarise the key facts about: ", "Investiga y resume los datos clave sobre: ") + topic),
            ("writer", L("Write a short draft from this request: ", "Redacta un borrador breve a partir de esta petición: ") + topic),
        ];
        // «revisa», «Revísalo», "review it": accents and case do not count.
        if (Has(request, "revis") || Has(request, "review"))
        {
            wanted.Add(("reviewer", L("Review the approach of this request and say what you would improve: ", "Revisa el planteamiento de esta petición y di qué mejorarías: ") + topic));
        }

        List<ToolCall> calls = [.. wanted
            .Where(w => offered.Contains(AgentToolNames.ForAgent(w.Agent)))
            .Select(w => Call(AgentToolNames.ForAgent(w.Agent), new JObject { ["task"] = w.Task }))];
        return calls.Count == 0
            ? Reply.Say(L("I have no agents to launch for this request.", "No tengo agentes que lanzar para esta petición."))
            : Reply.Call(calls, L("The request needs several agents at once.", "La petición necesita varios agentes a la vez."),
                L("I launch them in parallel and end the turn: they will let me know when they finish.", "Los lanzo en paralelo y termino el turno: me avisarán cuando acaben."));
    }

    private Reply Launched(List<Done> turn, string? choice)
    {
        List<string> launched = [];
        List<string> refused = [];
        foreach (Done call in turn.Where(IsLaunch))
        {
            if (TryObject(call.Result) is { } json && json["processId"] is { } processId)
            {
                launched.Add($"{json["agent"]} ({processId})");
            }
            else if (call.Name == AgentToolNames.LaunchAgent)
            {
                string agent = TryObject(call.Arguments)?["agent"]?.ToString() ?? "?";
                refused.Add(call.Result is { } error ? $"{agent} ({Excerpt(error, 160)})" : agent);
            }
            else
            {
                refused.Add(call.Name[AgentToolNames.LaunchPrefix.Length..]);
            }
        }

        StringBuilder text = new();
        if (choice is not null)
        {
            text.Append(L("Noted your answer: “", "Anotada tu respuesta: «")).Append(Excerpt(choice, 160)).Append(L("”. ", "». "));
        }

        text.Append(language == UiLanguage.Es
            ? string.Create(CultureInfo.InvariantCulture, $"He lanzado {launched.Count} {(launched.Count == 1 ? "agente" : "agentes")} en segundo plano")
            : string.Create(CultureInfo.InvariantCulture, $"I've launched {launched.Count} {(launched.Count == 1 ? "agent" : "agents")} in the background"));
        if (launched.Count > 0)
        {
            text.Append(": ").Append(string.Join(", ", launched));
        }

        text.Append(L(". I'll let you know as they finish.", ". Te aviso según vayan terminando."));
        if (refused.Count > 0)
        {
            text.Append(L(" I could not launch: ", " No he podido lanzar: ")).Append(string.Join(", ", refused)).Append('.');
        }

        return Reply.Say(text.ToString());
    }

    /// <summary>With <paramref name="answers"/>, the first user message of the notice answers the principal's open question.</summary>
    private string Progress(Notice notice, Dictionary<string, ReadRow> read, List<ProcessRow> alive, bool answers)
    {
        StringBuilder text = new();
        if (notice.QuestionTimedOut)
        {
            text.Append(NoAnswer).Append(' ');
        }

        for (int i = 0; i < notice.UserMessages.Count; i++)
        {
            text.Append(answers && i == 0 ? L("Noted your answer: “", "Anotada tu respuesta: «") : L("Got your message: “", "Recibido tu mensaje: «")).Append(Excerpt(notice.UserMessages[i], 160))
                .Append(L("”. I'm taking it into account; the agents are still working. ", "». Lo tengo en cuenta; los agentes siguen trabajando. "));
        }

        foreach ((string processId, string agent, _, _) in notice.Questions)
        {
            text.Append(L($"I've answered the question of {agent} ({processId}). ", $"He contestado a la pregunta de {agent} ({processId}). "));
        }

        foreach ((string processId, string agent, _) in notice.Finished)
        {
            string status = StatusText(read.TryGetValue(processId, out ReadRow? row) ? row.Status : L("finished", "terminado"));
            text.Append(L($"I already have the result of {agent} ({processId}): {status}. ", $"Ya tengo el resultado de {agent} ({processId}): {status}. "));
        }

        text.Append(L("Still waiting for ", "Sigo a la espera de ")).Append(string.Join(", ", alive.Select(p => $"{p.Agent} ({p.ProcessId}, {StatusText(p.Status)})"))).Append('.');
        return text.ToString();
    }

    /// <summary>With <paramref name="answers"/>, the first user message of the notice answers the principal's open question.</summary>
    private string Final(Notice notice, List<ProcessRow> processes, Dictionary<string, ReadRow> read, bool answers)
    {
        StringBuilder text = new();
        text.AppendLine(L("## Final result", "## Resultado final")).AppendLine();
        if (notice.QuestionTimedOut)
        {
            text.AppendLine(NoAnswer).AppendLine();
        }

        for (int i = 0; i < notice.UserMessages.Count; i++)
        {
            text.Append(answers && i == 0 ? L("Noted your answer: “", "Anotada tu respuesta: «") : L("About your message “", "Sobre tu mensaje «")).Append(Excerpt(notice.UserMessages[i], 160))
                .AppendLine(answers && i == 0 ? L("”. I've taken it into account.", "». La he tenido en cuenta.") : L("”: taken into account.", "»: tenido en cuenta.")).AppendLine();
        }

        if (processes.Count == 0)
        {
            text.AppendLine(L("No agent is working any more and there are no results to summarise.", "No queda ningún agente trabajando y no hay resultados que resumir."));
            return text.ToString().TrimEnd();
        }

        text.Append(processes.Count == 1
            ? L("The agent I launched has finished. This is what came out:", "Ha terminado el agente que lancé. Esto es lo que ha salido:")
            : language == UiLanguage.Es
                ? string.Create(CultureInfo.InvariantCulture, $"Han terminado los {processes.Count} agentes que lancé. Esto es lo que ha salido:")
                : string.Create(CultureInfo.InvariantCulture, $"The {processes.Count} agents I launched have finished. This is what came out:")).AppendLine().AppendLine();
        foreach (ProcessRow process in processes)
        {
            text.Append("### ").Append(process.Agent).Append(" (").Append(process.ProcessId).Append(") — ").AppendLine(StatusText(process.Status)).AppendLine();
            text.AppendLine(read.TryGetValue(process.ProcessId, out ReadRow? row) && !string.IsNullOrWhiteSpace(row.Text) ? row.Text.Trim() : L("_No result._", "_Sin resultado._")).AppendLine();
        }

        text.Append(L("_Answer generated by the simulated mode: no model was involved._", "_Respuesta generada por el modo simulado: ningún modelo ha intervenido._"));
        return text.ToString().ReplaceLineEndings("\n");
    }

    // ── sub-agents ──

    private Reply Researcher(string input, List<Done> turn, HashSet<string> offered)
    {
        const string Clock = "get_current_time";
        if (turn.Count == 0 && offered.Contains(Clock))
        {
            return Reply.Call([Call(Clock, [])], L("Before searching I need today's date to date the query.", "Antes de buscar necesito la fecha de hoy para fechar la consulta."));
        }

        string when = turn.FirstOrDefault(c => c.Name == Clock)?.Result is { } clock && UtcLine().Match(clock) is { Success: true } m
            ? m.Groups[1].Value
            : L("unknown", "desconocida");
        if (language == UiLanguage.En)
        {
            string research = $"""
                ### Research (simulated)

                **Task:** {TaskSummary(input)}
                **Date of the query (UTC):** {when}

                - **Finding 1.** The topic has three fronts worth keeping apart: context, figures and risks.
                - **Finding 2.** The most quoted figures do not match between sources; the most recent one is the one to keep.
                - **Finding 3.** The main risk is taking a figure with no date at face value.

                > Sample data of the simulated mode: no real source was consulted.
                """;
            return new Reply(research, [], ["Finding sources…", "Reading and cross-checking what I found…", "Discarding what has no date…", "Sorting the findings…"], ThinkPause: 12);
        }

        string text = $"""
            ### Investigación (simulada)

            **Encargo:** {TaskSummary(input)}
            **Fecha de la consulta (UTC):** {when}

            - **Hallazgo 1.** El tema tiene tres frentes que conviene separar: contexto, cifras y riesgos.
            - **Hallazgo 2.** Las cifras más citadas no coinciden entre fuentes; habría que quedarse con la más reciente.
            - **Hallazgo 3.** El riesgo principal es dar por bueno un dato sin fecha.

            > Datos de ejemplo del modo simulado: no se ha consultado ninguna fuente real.
            """;
        return new Reply(text, [], ["Localizando fuentes…", "Leyendo y contrastando lo encontrado…", "Descartando lo que no tiene fecha…", "Ordenando los hallazgos…"], ThinkPause: 12);
    }

    /// <summary>
    /// An agent that asks once and then works: its first turn calls the question tool (which ends the turn), with
    /// <paramref name="options"/> when it has alternatives to offer (a question to the user); the turn that follows a
    /// question already asked has the answer as its input, taken as free text whatever was offered.
    /// </summary>
    private Reply Asker(
        IReadOnlyList<Message> messages, int last, string input, HashSet<string> offered, string tool, string question, string[]? options, Func<string, string, string> work)
    {
        // The task is the first thing the agent was told; what the question tool leaves as the answer of the turn it
        // ends ("Question q-… sent to the user: …") says the question was already asked.
        bool asked = false;
        string? task = null;
        for (int i = 0; i < last; i++)
        {
            if (messages[i].Role == LlmConstants.MessageRoles.User)
            {
                task ??= messages[i].Content;
            }

            asked |= messages[i].Role == LlmConstants.MessageRoles.Assistant && QuestionSent().IsMatch(messages[i].Content ?? string.Empty);
        }

        task ??= input;

        if (!asked && offered.Contains(tool))
        {
            JObject arguments = new() { ["question"] = question };
            if (options is not null)
            {
                arguments["options"] = new JArray(options.Select(o => (object)o));
            }

            return Reply.Call([Call(tool, arguments)], L("I'm missing a piece of information to do it well: I ask before starting.", "Me falta un dato para hacerlo bien: lo pregunto antes de empezar."));
        }

        string answer = !asked ? L("not specified", "sin especificar")
            : input.StartsWith("No answer to your question arrived in time", StringComparison.Ordinal) ? L("not specified (no answer arrived in time)", "sin especificar (no llegó respuesta a tiempo)")
            : Excerpt(input, 120);
        return new Reply(work(task, answer), [], [L("I have what I needed.", "Ya tengo lo que necesitaba."), L("Writing…", "Redactando…")], ThinkPause: 6);
    }

    /// <summary>
    /// The writer: a task that carries <c>[Inputs: …]</c> builds on earlier results (the tone comes with them, so it does
    /// not ask): it loads the Excalidraw skill and writes the report with a diagram. Any other task asks the tone first.
    /// </summary>
    private Reply Writer(IReadOnlyList<Message> messages, int last, string input, List<Done> turn, HashSet<string> offered)
    {
        string task = messages.Take(Math.Max(last, 0) + 1).FirstOrDefault(m => m.Role == LlmConstants.MessageRoles.User)?.Content ?? input;
        int inputs = task.IndexOf("[Inputs:", StringComparison.Ordinal);
        if (inputs < 0)
        {
            return Asker(messages, last, input, offered, AgentToolNames.AskUser, UserQuestion, UserOptions, Draft);
        }

        if (offered.Contains(LoadSkill) && !turn.Exists(c => c.Name == LoadSkill))
        {
            return Reply.Call([Call(LoadSkill, new JObject { ["name"] = DiagramSkill })], L("The report has diagrams: I load the Excalidraw skill before writing.", "El informe lleva diagramas: cargo la skill de Excalidraw antes de escribir."));
        }

        bool loaded = turn.Exists(c => c.Name == LoadSkill && c.Result is not null && !c.Result.StartsWith("Error", StringComparison.Ordinal));
        string tone = ToneLine().Match(task) is { Success: true } t ? t.Groups[1].Value.Trim() : L("that of the original text", "el del texto original");
        // Two researchers of a plan can return the same finding: each one is listed once. The findings may come in either language.
        List<string> findings = [.. task.ReplaceLineEndings("\n").Split('\n')
            .Where(l => l.StartsWith("- **Hallazgo", StringComparison.Ordinal) || l.StartsWith("- **Finding", StringComparison.Ordinal)).Select(l => l.Trim()).Distinct(StringComparer.Ordinal)];
        string drawn = language == UiLanguage.Es
            ? Excalidraw("investigación, borrador, informe", loaded ? DiagramSkill : null, "elaboracion-informe.excalidraw")
            : Excalidraw("research, draft, report", loaded ? DiagramSkill : null, "report-making.excalidraw");
        string block = drawn[drawn.IndexOf("```excalidraw", StringComparison.Ordinal)..];
        if (language == UiLanguage.En)
        {
            string report = $"""
                ## Report (simulated)

                **Tone:** {tone}
                **Task:** {TaskSummary(task[..inputs])}

                ### Summary

                The earlier note, redone as a report: the conclusion first, then the findings that support it and, at the end,
                how it was made.

                ### Findings

                {(findings.Count > 0 ? string.Join("\n", findings) : "- No findings in the inputs.")}

                ### How it was made

                {block}

                > Sample report of the simulated mode{(loaded ? $", with the skill {DiagramSkill}" : string.Empty)}.
                """;
            return new Reply(report.ReplaceLineEndings("\n"), [], ["I read the inputs: the note and the research.", "I order the report and draw the diagram…"], ThinkPause: 6);
        }

        string text = $"""
            ## Informe (simulado)

            **Tono:** {tone}
            **Encargo:** {TaskSummary(task[..inputs])}

            ### Resumen

            La nota anterior, rehecha como informe: la conclusión primero, después los hallazgos que la sostienen y, al final,
            cómo se ha elaborado.

            ### Hallazgos

            {(findings.Count > 0 ? string.Join("\n", findings) : "- Sin hallazgos en las entradas.")}

            ### Cómo se ha elaborado

            {block}

            > Informe de ejemplo del modo simulado{(loaded ? $", con la skill {DiagramSkill}" : string.Empty)}.
            """;
        return new Reply(text.ReplaceLineEndings("\n"), [], ["Leo las entradas: la nota y la investigación.", "Ordeno el informe y dibujo el diagrama…"], ThinkPause: 6);
    }

    private string Draft(string task, string tone) => language == UiLanguage.En
        ? $"""
            ### Draft (simulated)

            **Requested tone:** {tone}
            **Task:** {Excerpt(task, 200)}

            This is a sample draft written in the “{tone}” tone. It opens with the main idea, develops it in two
            short paragraphs and closes with a call to action.

            > Sample text of the simulated mode.
            """
        : $"""
        ### Borrador (simulado)

        **Tono pedido:** {tone}
        **Encargo:** {Excerpt(task, 200)}

        Este es un borrador de ejemplo escrito con el tono «{tone}». Abre con la idea principal, la desarrolla en dos
        párrafos cortos y cierra con una llamada a la acción.

        > Texto de ejemplo del modo simulado.
        """;

    private string Review(string task, string criterion) => language == UiLanguage.En
        ? $"""
            ### Review (simulated)

            **Criterion applied:** {criterion}
            **Task:** {Excerpt(task, 200)}

            - **Verdict:** valid with minor changes.
            - **In favour:** the goal is clear at first reading.
            - **To improve:** pin down the audience and limit the length.

            > Sample review of the simulated mode.
            """
        : $"""
        ### Revisión (simulada)

        **Criterio aplicado:** {criterion}
        **Encargo:** {Excerpt(task, 200)}

        - **Veredicto:** válido con cambios menores.
        - **A favor:** el objetivo se entiende a la primera.
        - **A mejorar:** concretar el público y acotar la extensión.

        > Revisión de ejemplo del modo simulado.
        """;

    // ── agent creation ──

    /// <summary>What the scripted creator designs for a description.</summary>
    private sealed record Design(string Name, string Description, string Prompt, List<string> Tools, List<string> Skills, List<string> Missing);

    /// <summary>
    /// The agent creator: <c>list_models</c>, then <c>define_agent</c> with each agent the description asks for (one, or
    /// one per part of «crea dos agentes: un … y un …»; another name when the one it chose is taken), then what it
    /// created, what it could not grant, or why it created nothing.
    /// </summary>
    private Reply Creator(string input, List<Done> turn, HashSet<string> offered)
    {
        string request = WithoutBrackets(input);
        Done? listed = turn.LastOrDefault(c => c.Name == AgentToolNames.ListModels && c.Result is not null);
        if (listed is null && offered.Contains(AgentToolNames.ListModels))
        {
            return Reply.Call([Call(AgentToolNames.ListModels, [])], L("First I check which models, tools and skills I can give the agent.", "Primero miro qué modelos, herramientas y skills puedo dar al agente."));
        }

        JObject allowed = TryObject(listed?.Result) ?? [];
        List<Design> designs = DesignsFor(request, allowed);
        List<Done> defined = [.. turn.Where(c => c.Name == AgentToolNames.DefineAgent && c.Result is not null)];
        List<(string Name, string? Origin)> created = [.. defined.Select(d => TryObject(d.Result)).Where(o => o?["created"] is not null)
            .Select(o => (o!["created"]!.ToString(), o["origin"]?.ToString()))];

        // The refusals since the last agent created: a name already taken is retried with a number (up to 3 times); any
        // other refusal ends the creation.
        int refusals = 0;
        for (int i = defined.Count - 1; i >= 0 && TryObject(defined[i].Result)?["created"] is null; i--)
        {
            refusals++;
        }

        string? refusal = refusals > 0 ? defined[^1].Result : null;
        bool taken = refusal?.Contains("already an agent named", StringComparison.Ordinal) ?? false;
        bool done = created.Count == designs.Count || (refusal is not null && (!taken || refusals >= 4));
        if (!done && offered.Contains(AgentToolNames.DefineAgent) && allowed["models"] is JArray { Count: > 0 } models)
        {
            Design design = designs[created.Count];
            string agentName = refusals == 0 ? design.Name : $"{design.Name}-{refusals + 1}";
            JObject model = (JObject)models[0];
            return Reply.Call(
                [Call(AgentToolNames.DefineAgent, new JObject
                {
                    ["name"] = agentName, ["description"] = design.Description, ["systemPrompt"] = design.Prompt,
                    ["provider"] = model["provider"], ["model"] = model["model"],
                    ["tools"] = new JArray(design.Tools.Select(t => (object)t)), ["skills"] = new JArray(design.Skills.Select(s => (object)s)),
                })],
                taken ? L("That name already exists: I try another one.", "Ese nombre ya existe: pruebo con otro.") : designs.Count > 1
                    ? L($"I design agent {created.Count + 1} of {designs.Count} with what is allowed: name, instructions, model, tools and skills.",
                        $"Diseño el agente {created.Count + 1} de {designs.Count} con lo permitido: nombre, instrucciones, modelo, herramientas y skills.")
                    : L("I design the agent with what is allowed: name, instructions, model, tools and skills.", "Diseño el agente con lo permitido: nombre, instrucciones, modelo, herramientas y skills."),
                L("I create it with define_agent.", "Lo creo con define_agent."));
        }

        string why = refusal is not null ? Excerpt(refusal, 300) : L("no model is allowed for new agents", "no hay ningún modelo permitido para agentes nuevos");
        if (created.Count == 0)
        {
            return Reply.Say(L($"I could not create the agent: {why}", $"No he podido crear el agente: {why}"));
        }

        string text = CreatedText(created, designs, allowed);
        return Reply.Say(created.Count < designs.Count ? text + L($"\n\nI could not create the others: {why}", $"\n\nNo he podido crear los demás: {why}") : text,
            created.Count > 1 ? L("The agents are created; I tell the user.", "Los agentes están creados; se lo cuento al usuario.") : L("The agent is created; I tell the user.", "El agente está creado; se lo cuento al usuario."));
    }

    /// <summary>
    /// The agents a description asks for: one per part when it asks for several («crea dos agentes: un redactor y un
    /// investigador», «un equipo de …», "create two agents: a writer and a researcher", "a team of …"; up to six), else
    /// one. Two parts that would get the same name get a number.
    /// </summary>
    private List<Design> DesignsFor(string request, JObject allowed)
    {
        if (Has(request, "agentes") || Has(request, "equipo") || Has(request, "agents") || Has(request, "team"))
        {
            int colon = request.IndexOf(':', StringComparison.Ordinal);
            string body = colon >= 0 ? request[(colon + 1)..] : request;
            List<string> parts = [.. TeamParts().Split(body).Select(p => p.Trim(' ', '.', '\n', '\r')).Where(p => p.Length > 2).Take(6)];
            if (parts.Count >= 2)
            {
                List<Design> designs = [];
                foreach (string part in parts)
                {
                    Design design = DesignFor(part, allowed);
                    string name = design.Name;
                    for (int n = 2; designs.Exists(d => d.Name == name); n++)
                    {
                        name = $"{design.Name}-{n}";
                    }

                    designs.Add(design with { Name = name });
                }

                return designs;
            }
        }

        return [DesignFor(request, allowed)];
    }

    /// <summary>The agent the description asks for, with only what <paramref name="allowed"/> (the answer of <c>list_models</c>) lists.</summary>
    /// <remarks>
    /// The words that choose the kind of agent are recognised in both languages (the English ones as whole words, so a
    /// Spanish «contexto» is not "text"); the agent it designs is named and described in the language of this instance.
    /// </remarks>
    private Design DesignFor(string request, JObject allowed)
    {
        HashSet<string> tools = new((allowed["tools"] as JArray ?? []).Select(t => t["name"]?.ToString() ?? string.Empty), StringComparer.Ordinal);
        HashSet<string> skills = new((allowed["skills"] as JArray ?? []).Select(s => s["name"]?.ToString() ?? string.Empty), StringComparer.Ordinal);
        List<string> Granted(HashSet<string> all, params string[] wanted) => [.. wanted.Where(all.Contains)];
        bool Word(string pattern) => Regex.IsMatch(request, $@"\b{pattern}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        List<string> missing = [];
        foreach ((bool asked, string capability) in new[]
        {
            (Has(request, "correo"), L("send emails", "enviar correos")), (Has(request, "email") || Word("e-mail"), L("send emails", "enviar correos")),
            (Has(request, "base de datos") || Word("database"), L("query databases", "consultar bases de datos")),
            (Has(request, "imagen") || Word("image"), L("generate images", "generar imágenes")),
        })
        {
            if (asked && !missing.Contains(capability))
            {
                missing.Add(capability);
            }
        }

        string task = Excerpt(request, 300);
        string tail = $"""

            You receive each task as your message and do not see any other conversation. Answer in the language of the task.
            If the task is unclear in a way that changes the result, ask with ask_user. The user asked for: {task}
            """;

        if (Has(request, "excalidraw") || Has(request, "diagrama") || Has(request, "grafico") || Has(request, "dibuj") || Has(request, "esquema")
            || Word("diagram") || Word("chart") || Word("draw") || Word("sketch"))
        {
            return new Design(L("excalidraw-artist", "dibujante-excalidraw"),
                L("Draws boxes-and-arrows diagrams from a description and returns the Excalidraw scene as JSON, ready to open in excalidraw.com.",
                    "Dibuja diagramas de cajas y flechas a partir de una descripción y devuelve la escena de Excalidraw en JSON, lista para abrir en excalidraw.com."),
                "You draw diagrams. Turn the task into a small flow of boxes and arrows and return it as an Excalidraw scene, following the excalidraw-diagrams skill (load it first)." + tail,
                [], Granted(skills, "excalidraw-diagrams"), missing);
        }

        if (Has(request, "investig") || Has(request, "web") || Has(request, "busca") || Word("research") || Word("search"))
        {
            return new Design(L("web-researcher", "investigador-web"),
                L("Researches a topic on the web and returns a summary with the sources it read.", "Investiga un tema en la web y devuelve un resumen con las fuentes que ha leído."),
                "You research a topic on the web: search, read the pages and return a short Markdown summary naming the URLs you read. Never invent a source." + tail,
                Granted(tools, "get_current_time", "web_search", "web_fetch"), [], missing);
        }

        if (Has(request, "redact") || Has(request, "escrib") || Has(request, "texto") || Word("writ") || Word(@"text\b"))
        {
            // Not "writer" in English: the catalog has an agent of that name.
            return new Design(L("copywriter", "redactor"),
                L("Writes short texts (emails, notices, summaries) in the writing style of the demo.", "Redacta textos breves (correos, avisos, resúmenes) con el estilo de redacción de la demo."),
                "You write short texts for people, following the redaccion-concisa skill (load it first)." + tail,
                [], Granted(skills, "redaccion-concisa"), missing);
        }

        string plain = new([.. request.ToLowerInvariant().Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)]);
        string slug = string.Join('-', Slug().Matches(plain).Select(m => m.Value).Where(w => w.Length > 3 && !(language == UiLanguage.Es ? SlugStopEs : SlugStopEn).Contains(w)).Take(3));
        slug = slug.Length > 32 ? slug[..32].TrimEnd('-') : slug;
        return new Design(slug.Length > 0 ? L("agent-", "agente-") + slug : L("general-agent", "agente-general"),
            L("General agent created from this description: ", "Agente general creado a partir de esta descripción: ") + Excerpt(request, 200),
            "You are a general assistant agent. Do the task you are given and return the result in Markdown." + tail,
            [], [], missing);
    }

    /// <summary>The words of a description that never go into the name of a general agent (<c>agente-…</c> / <c>agent-…</c>).</summary>
    private static readonly HashSet<string> SlugStopEs = new(["crea", "agente", "para", "que"], StringComparer.Ordinal);

    private static readonly HashSet<string> SlugStopEn = new(
        ["create", "agent", "agents", "that", "with", "which", "this", "from", "what", "will", "should", "make", "does", "into", "about"], StringComparer.Ordinal);

    private string CreatedText(List<(string Name, string? Origin)> created, List<Design> designs, JObject allowed)
    {
        JObject? model = (allowed["models"] as JArray)?.FirstOrDefault() as JObject;
        bool library = created[0].Origin == "library";
        StringBuilder text = new();
        if (created.Count == 1)
        {
            text.Append(L("I've created the agent **", "He creado el agente **")).Append(created[0].Name).Append("** ")
                .Append(library ? L("and saved it in the library", "y lo he guardado en la biblioteca") : L("for this conversation", "para esta conversación")).Append(". ")
                .AppendLine(designs[0].Description).AppendLine();
        }
        else
        {
            text.Append(L("I've created ", "He creado ")).Append(created.Count).Append(L(" agents ", " agentes "))
                .Append(library ? L("and saved them in the library", "y los he guardado en la biblioteca") : L("for this conversation", "para esta conversación")).Append(": ")
                .Append(string.Join(", ", created.Select(c => $"**{c.Name}**"))).AppendLine(".").AppendLine();
        }

        for (int i = 0; i < created.Count; i++)
        {
            Design design = designs[Math.Min(i, designs.Count - 1)];
            if (created.Count > 1)
            {
                text.Append("**").Append(created[i].Name).Append("**: ").AppendLine(design.Description);
            }

            text.Append(L("- **Model:** ", "- **Modelo:** ")).Append(model?["provider"]).Append(" / ").AppendLine(model?["model"]?.ToString())
                .Append(L("- **Tools:** ", "- **Herramientas:** ")).AppendLine(design.Tools.Count > 0 ? string.Join(", ", design.Tools) : L("none", "ninguna"))
                .Append("- **Skills:** ").AppendLine(design.Skills.Count > 0 ? string.Join(", ", design.Skills) : L("none", "ninguna"));
            if (design.Missing.Count > 0)
            {
                text.Append(L("- I could not give it: ", "- No he podido darle: ")).Append(string.Join(", ", design.Missing)).AppendLine(L(" (no allowed tool does it).", " (ninguna herramienta permitida lo hace)."));
            }

            text.AppendLine();
        }

        string first = created[0].Name;
        text.Append(created.Count == 1 ? L("Use it with “/", "Úsalo con «/") : L("Launch them with “/", "Lánzalos con «/")).Append(first).Append(L(" <task>”", " <encargo>»"))
            .Append(L(" or ask the coordinator for it (“use the agent ", " o pídeselo al coordinador («usa el agente ")).Append(first).Append(L(" to …”).", " para …»)."));
        return text.ToString().ReplaceLineEndings("\n");
    }

    /// <summary>
    /// An agent the creator created: it loads the first skill of its index with <c>load_skill</c> when it has one, then
    /// does the task; with the Excalidraw skill the answer is a scene.
    /// </summary>
    private Reply Created(string? systemPrompt, string input, List<Done> turn, HashSet<string> offered)
    {
        string task = WithoutBrackets(input);
        string? skill = IndexedSkill().Match(systemPrompt ?? string.Empty) is { Success: true } m ? m.Groups[1].Value : null;
        const string LoadSkill = "load_skill";
        if (skill is not null && offered.Contains(LoadSkill) && !turn.Exists(c => c.Name == LoadSkill))
        {
            return Reply.Call([Call(LoadSkill, new JObject { ["name"] = skill })], L($"The task fits the skill {skill}: I load it before starting.", $"La tarea encaja con la skill {skill}: la cargo antes de empezar."));
        }

        string? loaded = turn.FirstOrDefault(c => c.Name == LoadSkill && c.Result is not null && !c.Result.StartsWith("Error", StringComparison.Ordinal)) is { } done
            ? TryObject(done.Arguments)?["name"]?.ToString()
            : null;
        if (loaded == "excalidraw-diagrams" || (loaded is null && Has(systemPrompt ?? string.Empty, "excalidraw")))
        {
            return new Reply(Excalidraw(task, loaded), [], [L("I split the task into steps…", "Separo los pasos de la tarea…"), L("I place the boxes and the arrows…", "Coloco las cajas y las flechas…")], ThinkPause: 6);
        }

        if (language == UiLanguage.En)
        {
            string result = $"""
                ### Result (simulated)

                **Task:** {Excerpt(task, 200)}
                {(loaded is null ? string.Empty : $"**Skill applied:** {loaded}\n")}
                - The essentials, in one sentence.
                - The detail that supports it.
                - What I would do next.

                > Sample answer of the simulated mode.
                """;
            return new Reply(result, [], ["Reading the task…", "Writing…"], ThinkPause: 6);
        }

        string text = $"""
            ### Resultado (simulado)

            **Tarea:** {Excerpt(task, 200)}
            {(loaded is null ? string.Empty : $"**Skill aplicada:** {loaded}\n")}
            - Lo esencial, en una frase.
            - El detalle que lo sostiene.
            - Lo siguiente que haría.

            > Respuesta de ejemplo del modo simulado.
            """;
        return new Reply(text, [], ["Leyendo la tarea…", "Redactando…"], ThinkPause: 6);
    }

    /// <summary>The principal's answer with a skill the user called (<c>/name …</c>), as that skill says.</summary>
    private Reply SkillReply(string skill, string request)
    {
        string text = WithoutBrackets(request);
        if (text.Length == 0 || text.StartsWith("[The user called the skill", StringComparison.Ordinal))
        {
            text = string.Empty;
        }

        if (skill == "excalidraw-diagrams")
        {
            return new Reply(Excalidraw(text.Length > 0 ? text : L("a sample flow", "un flujo de ejemplo"), skill), [],
                [L($"The user turned on the skill {skill}: I answer with an Excalidraw scene.", $"El usuario ha activado la skill {skill}: respondo con una escena de Excalidraw.")]);
        }

        if (language == UiLanguage.En)
        {
            string applied = $"""
                I apply the skill **{skill}** to your request{(text.Length > 0 ? $": “{Excerpt(text, 160)}”" : string.Empty)}.

                - Short sentences.
                - Active voice.
                - No filler.

                > Sample answer of the simulated mode.
                """;
            return Reply.Say(applied, $"The user turned on the skill {skill}: I follow its instructions.");
        }

        string body = $"""
            Aplico la skill **{skill}** a tu petición{(text.Length > 0 ? $": «{Excerpt(text, 160)}»" : string.Empty)}.

            - Frases cortas.
            - Voz activa.
            - Nada de relleno.

            > Respuesta de ejemplo del modo simulado.
            """;
        return Reply.Say(body, $"El usuario ha activado la skill {skill}: sigo sus instrucciones.");
    }

    /// <summary>
    /// One sentence and an Excalidraw scene of the steps of <paramref name="request"/>, as the skill asks: an
    /// <c>excalidraw</c> block whose opening line names the file (<c>title=…</c>), <paramref name="fileName"/> or one
    /// made from the topic.
    /// </summary>
    private string Excalidraw(string request, string? skill, string? fileName = null)
    {
        string topic = Excerpt(DrawVerb().Replace(request, string.Empty).Trim(), 80);

        // «el alta de un cliente: solicitud, validación y alta»: the steps are what follows the colon.
        string list = topic.Contains(':', StringComparison.Ordinal) ? topic[(topic.IndexOf(':', StringComparison.Ordinal) + 1)..] : topic;
        List<string> steps = [.. StepSeparator().Split(list).Select(s => s.Trim().Trim('.', ':')).Where(s => s.Length > 0).Select(s => Excerpt(s, 22)).Take(5)];
        if (steps.Count < 2)
        {
            steps = [L("Start", "Inicio"), Excerpt(topic.Length > 0 ? topic : L("Process", "Proceso"), 22), L("End", "Fin")];
        }

        JArray elements = [];
        const int Width = 180, Height = 80, Gap = 80, Top = 100;
        for (int i = 0; i < steps.Count; i++)
        {
            bool edge = i == 0 || i == steps.Count - 1;
            string box = $"box-{i + 1}", label = $"text-{i + 1}";
            JArray bound = [new JObject { ["id"] = label, ["type"] = "text" }];
            if (i > 0)
            {
                bound.Add(new JObject { ["id"] = $"arrow-{i}", ["type"] = "arrow" });
            }

            if (i < steps.Count - 1)
            {
                bound.Add(new JObject { ["id"] = $"arrow-{i + 1}", ["type"] = "arrow" });
            }

            int x = 100 + (i * (Width + Gap));
            JObject shape = Element(box, edge ? "ellipse" : "rectangle", x, Top, Width, Height, edge ? "#b2f2bb" : "#a5d8ff", 1000 + i);
            if (!edge)
            {
                shape["roundness"] = new JObject { ["type"] = 3 };
            }

            shape["boundElements"] = bound;
            elements.Add(shape);
            JObject text = Element(label, "text", x + 10, Top + 28, Width - 20, 24, "transparent", 2000 + i);
            text["text"] = steps[i];
            text["originalText"] = steps[i];
            text["fontSize"] = 20;
            text["fontFamily"] = 1;
            text["textAlign"] = "center";
            text["verticalAlign"] = "middle";
            text["containerId"] = box;
            elements.Add(text);
            if (i < steps.Count - 1)
            {
                JObject arrow = Element($"arrow-{i + 1}", "arrow", x + Width + 8, Top + (Height / 2), Gap - 16, 0, "transparent", 3000 + i);
                arrow["points"] = new JArray(new JArray(0, 0), new JArray(Gap - 16, 0));
                arrow["startBinding"] = new JObject { ["elementId"] = box, ["focus"] = 0, ["gap"] = 8 };
                arrow["endBinding"] = new JObject { ["elementId"] = $"box-{i + 2}", ["focus"] = 0, ["gap"] = 8 };
                arrow["endArrowhead"] = "arrow";
                elements.Add(arrow);
            }
        }

        JObject scene = new()
        {
            ["type"] = "excalidraw", ["version"] = 2, ["source"] = "kitsdemo", ["elements"] = elements,
            ["appState"] = new JObject { ["viewBackgroundColor"] = "#ffffff", ["gridSize"] = 20 }, ["files"] = new JObject(),
        };
        string by = skill is null ? string.Empty : $" (skill {skill})";
        string sentence = L(
            $"I've drawn {steps.Count} steps of “{topic}” as an Excalidraw scene{by}: paste it into excalidraw.com or save it as .excalidraw.",
            $"He dibujado {steps.Count} pasos de «{topic}» como escena de Excalidraw{by}: pégala en excalidraw.com o guárdala como .excalidraw.");
        string file = fileName ?? FileNameOf(topic, L("diagram", "diagrama"));
        return $"{sentence}\n\n```excalidraw title={file}\n{scene.ToString(Newtonsoft.Json.Formatting.Indented).ReplaceLineEndings("\n")}\n```";

        // «el alta de un cliente: solicitud…» → el-alta-de-un-cliente.excalidraw: lower case, no accents, words joined by dashes.
        static string FileNameOf(string topic, string fallback)
        {
            string name = topic.Contains(':', StringComparison.Ordinal) ? topic[..topic.IndexOf(':', StringComparison.Ordinal)] : topic;
            StringBuilder slug = new();
            foreach (char c in name.Normalize(NormalizationForm.FormD).ToLowerInvariant())
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                {
                    continue;
                }

                if (char.IsAsciiLetterOrDigit(c))
                {
                    slug.Append(c);
                }
                else if (slug.Length > 0 && slug[^1] != '-')
                {
                    slug.Append('-');
                }
            }

            string text = slug.ToString().Trim('-');
            text = text.Length > 40 ? text[..40].TrimEnd('-') : text;
            return (text.Length > 0 ? text : fallback) + ".excalidraw";
        }

        static JObject Element(string id, string type, int x, int y, int width, int height, string background, int seed) => new()
        {
            ["id"] = id, ["type"] = type, ["x"] = x, ["y"] = y, ["width"] = width, ["height"] = height, ["angle"] = 0,
            ["strokeColor"] = "#1e1e1e", ["backgroundColor"] = background, ["fillStyle"] = "solid", ["strokeWidth"] = 2,
            ["roughness"] = 1, ["opacity"] = 100, ["seed"] = seed, ["version"] = 1, ["isDeleted"] = false, ["boundElements"] = null,
        };
    }

    /// <summary>The line of a plan's brief (<see cref="ProposePlan"/>) that carries the user's request, in each language.</summary>
    private const string RequestPrefixEs = "Petición del usuario:";

    private const string RequestPrefixEn = "User request:";

    /// <summary>
    /// What an «Encargo» / "Task" line shows of a task: in a plan step, only the user's request the brief carries (not the
    /// brief, the step and their bracketed headers), whichever the language of the brief; in any other task, the task
    /// without its bracketed lines. Truncated.
    /// </summary>
    private static string TaskSummary(string task)
    {
        string? line = task.ReplaceLineEndings("\n").Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith(RequestPrefixEs, StringComparison.Ordinal) || l.StartsWith(RequestPrefixEn, StringComparison.Ordinal));
        string? request = line?[(line.StartsWith(RequestPrefixEs, StringComparison.Ordinal) ? RequestPrefixEs : RequestPrefixEn).Length..].Trim();
        return Excerpt(string.IsNullOrEmpty(request) ? WithoutBrackets(task) : request, 160);
    }

    /// <summary>The text without the lines in brackets the coordinator puts before a task (<c>[A request of the user, …]</c>).</summary>
    private static string WithoutBrackets(string input) =>
        string.Join("\n", input.ReplaceLineEndings("\n").Split('\n').Where(l => !(l.StartsWith('[') && l.EndsWith(']')))).Trim();

    // ───────────────────────────── reading what the framework wrote ─────────────────────────────

    /// <summary>A re-activation input of the principal, as <c>AgentSession.ComposePrincipalInputLocked</c> writes it.</summary>
    private sealed record Notice(
        List<string> UserMessages,
        List<(string ProcessId, string Agent, string Status)> Finished,
        List<(string ProcessId, string Agent, string QuestionId, string Question)> Questions)
    {
        private const string UserHeader = "[User message]";
        private const string UsersHeader = "[User messages]";
        private const string TimedOutHeader = "[Question to the user timed out]";
        private const string FinishedHeader = "[Agent processes finished]";
        private const string QuestionsHeader = "[Questions from agents]";

        // What the user did with commands; it rides with whatever woke the principal, never alone.
        private const string NotesHeader = "[Notes]";

        /// <summary>The lines of the <c>[Notes]</c> section, without their dash.</summary>
        public List<string> Notes { get; } = [];

        /// <summary>The notice says that the question the principal asked the user was not answered in time.</summary>
        public bool QuestionTimedOut { get; private set; }

        /// <summary>Null when the text is not a notice (it is a request of the user: the first input of a flow).</summary>
        public static Notice? Parse(string input)
        {
            string[] lines = input.ReplaceLineEndings("\n").Split('\n');
            if (lines.Length == 0 || lines[0] is not (UserHeader or UsersHeader or TimedOutHeader or FinishedHeader or QuestionsHeader))
            {
                return null;
            }

            Notice notice = new([], [], []);
            string section = string.Empty;
            StringBuilder user = new();
            foreach (string line in lines)
            {
                if (line is UserHeader or UsersHeader or TimedOutHeader or FinishedHeader or QuestionsHeader or NotesHeader)
                {
                    Flush();
                    section = line;
                    notice.QuestionTimedOut |= line is TimedOutHeader;
                    continue;
                }

                switch (section)
                {
                    case UserHeader or UsersHeader:
                        // Each message is followed by a blank line.
                        if (line.Length == 0)
                        {
                            Flush();
                        }
                        else
                        {
                            user.Append(user.Length > 0 ? "\n" : string.Empty).Append(line);
                        }

                        break;
                    case FinishedHeader when FinishedLine().Match(line) is { Success: true } f:
                        notice.Finished.Add((f.Groups[1].Value, f.Groups[2].Value, f.Groups[3].Value));
                        break;
                    case QuestionsHeader when QuestionLine().Match(line) is { Success: true } q:
                        notice.Questions.Add((q.Groups[1].Value, q.Groups[2].Value, q.Groups[3].Value, q.Groups[4].Value));
                        break;
                    case NotesHeader when line.StartsWith("- ", StringComparison.Ordinal):
                        notice.Notes.Add(line[2..]);
                        break;
                    default:
                        break;
                }
            }

            Flush();
            return notice;

            void Flush()
            {
                if (user.Length > 0)
                {
                    notice.UserMessages.Add(user.ToString());
                    user.Clear();
                }
            }
        }
    }

    /// <summary>A process as <c>list_agents</c> lists it.</summary>
    private sealed record ProcessRow(string ProcessId, string Agent, string Status);

    /// <summary>A process as <c>read_agent_results</c> returns it: its result, or its error.</summary>
    private sealed record ReadRow(string Status, string Text);

    private static List<ProcessRow> Processes(List<Done> turn)
    {
        JObject? list = TryObject(turn.LastOrDefault(c => c.Name == AgentToolNames.ListAgents)?.Result);
        // A process of a command of the user (/create-agent) is not the principal's: its answer goes to the user.
        return list?["processes"] is JArray rows
            ? [.. rows.OfType<JObject>().Where(r => r["launchedBy"]?.ToString() != "user").Select(r => new ProcessRow(r["processId"]?.ToString() ?? string.Empty, r["agent"]?.ToString() ?? string.Empty, r["status"]?.ToString() ?? string.Empty))]
            : [];
    }

    private static Dictionary<string, ReadRow> ReadRows(List<Done> turn)
    {
        Dictionary<string, ReadRow> rows = new(StringComparer.Ordinal);
        foreach (Done call in turn.Where(c => c.Name == AgentToolNames.ReadResults && c.Result is not null))
        {
            JArray? items = null;
            try
            {
                items = JArray.Parse(call.Result!);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                // An error text, not results.
            }

            foreach (JObject item in items?.OfType<JObject>() ?? [])
            {
                if (item["processId"]?.ToString() is { Length: > 0 } id)
                {
                    rows[id] = new ReadRow(item["status"]?.ToString() ?? string.Empty, (item["result"] ?? item["error"] ?? item["note"])?.ToString() ?? string.Empty);
                }
            }
        }

        return rows;
    }

    private static JObject? TryObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith('{'))
        {
            return null;
        }

        try
        {
            return JObject.Parse(json);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    private string StatusText(string status) => language == UiLanguage.En
        ? status switch
        {
            "running" => "working",
            "queued" => "queued",
            "waiting_user" => "waiting for your answer",
            "waiting_coordinator" => "waiting for my answer",
            "completed" => "completed",
            "failed" => "failed",
            "cancelled" => "cancelled",
            _ => status,
        }
        : status switch
        {
            "running" => "trabajando",
            "queued" => "en cola",
            "waiting_user" => "esperando tu respuesta",
            "waiting_coordinator" => "esperando mi respuesta",
            "completed" => "completado",
            "failed" => "fallido",
            "cancelled" => "cancelado",
            _ => status,
        };

    // ───────────────────────────── helpers ─────────────────────────────

    private static ToolCall Call(string name, JObject arguments) => new()
    {
        Id = "sim-" + Interlocked.Increment(ref _callIds).ToString(CultureInfo.InvariantCulture),
        Name = name,
        Arguments = arguments.ToString(Newtonsoft.Json.Formatting.None),
    };

    private static string Excerpt(string text, int max)
    {
        string flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    private static IEnumerable<string> Chunks(string text)
    {
        for (int i = 0; i < text.Length; i += ChunkChars)
        {
            yield return text.Substring(i, Math.Min(ChunkChars, text.Length - i));
        }
    }

    /// <summary>Waits <paramref name="units"/> times the base delay; with no delay it only yields, so the turns still interleave.</summary>
    private async Task PauseAsync(int units, CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero || units <= 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            return;
        }

        await Task.Delay(delay * units, cancellationToken);
    }

    private (int Prompt, int Completion) Usage(LlmRequest request, Reply reply)
    {
        int prompt = EstimateTokenCount(request.SystemPrompt ?? string.Empty) + request.Conversation.History.Messages.Sum(m => EstimateTokenCount(m.Content ?? string.Empty));
        int completion = EstimateTokenCount(reply.Text) + reply.Thinking.Sum(EstimateTokenCount) + reply.Calls.Sum(c => EstimateTokenCount(c.Arguments));
        return (Math.Max(1, prompt), Math.Max(1, completion));
    }

    // "- Process p-1 (agent 'researcher') finished with status 'completed'. Its task was: …"
    [GeneratedRegex(@"^- Process (p-\d+(?:\.\d+)*) \(agent '([^']+)'\) finished with status '([a-z_]+)'")]
    private static partial Regex FinishedLine();

    // A step of a plan is p-N.M.
    // "- Process p-3 (agent 'reviewer') asks (question id q-1a2b3c4d), still unanswered: …"
    [GeneratedRegex(@"^- Process (p-\d+(?:\.\d+)*) \(agent '([^']+)'\) asks \(question id (q-[0-9a-f]+)\)(?:, still unanswered)?: (.*)$")]
    private static partial Regex QuestionLine();

    // What a question tool leaves as the answer of the turn it ends.
    [GeneratedRegex(@"^Question q-[0-9a-f]+ sent to the (user|coordinator): ")]
    private static partial Regex QuestionSent();

    // What ask_user of the principal leaves as the answer of the turn it ends (CoordinatorAskUserTool.Render).
    [GeneratedRegex(@"^\[Question q-[0-9a-f]{8} asked to the user with ask_user")]
    private static partial Regex PrincipalAsked();

    // The skill the user activated for this turn (SkillPrompt).
    [GeneratedRegex(@"^## ACTIVE SKILL: (\S+)", RegexOptions.Multiline)]
    private static partial Regex ActiveSkill();

    // The first skill of the index of an agent's system prompt (SkillPrompt): "- **name**: description".
    [GeneratedRegex(@"^## SKILLS\s*$[\s\S]*?^- \*\*([^*\r\n]+)\*\*:", RegexOptions.Multiline)]
    private static partial Regex IndexedSkill();

    // «usa el agente dibujante-excalidraw para …»
    [GeneratedRegex(@"\busa\s+(?:el|al)\s+agente\s+([a-z0-9]+(?:-[a-z0-9]+)*)\s*(?:para\s+)?(.*)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex UseAgent();

    // "use the agent excalidraw-artist to …", "use agent web-researcher for …"
    [GeneratedRegex(@"\buse\s+(?:the\s+)?agent\s+([a-z0-9]+(?:-[a-z0-9]+)*)\s*(?:(?:to|for)\s+)?(.*)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex UseAgentEn();

    // "ask me" as words ("task me…" is not it).
    [GeneratedRegex(@"\bask\s+me\b", RegexOptions.IgnoreCase)]
    private static partial Regex AskMe();

    [GeneratedRegex(@"\bask\s+me\s+while\b", RegexOptions.IgnoreCase)]
    private static partial Regex AskMeWhile();

    // "redo" as a word ("redone", "redondo" are not it).
    [GeneratedRegex(@"\bredo\b", RegexOptions.IgnoreCase)]
    private static partial Regex RedoWord();

    [GeneratedRegex(@"[a-z0-9]+")]
    private static partial Regex Slug();

    // The parts of a request for several agents: «un redactor, un revisor y un editor», "a writer, a reviewer and an editor".
    [GeneratedRegex(@"\s*(?:,|;|\by\b|\be\b|\band\b)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex TeamParts();

    /// <summary>«para al writer», «detén la investigación», «cancela el agente foo»: group 1 is «agente», group 2 the name.</summary>
    [GeneratedRegex(@"^\s*(?:por\s+favor,?\s+)?(?:para|parar|det[eé]n|detener|cancela|cancelar)\s+(?:(?:a\s+la|al|a|el|la)\s+)?(agente\s+)?([\p{L}\p{N}_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex StopRequest();

    /// <summary>"stop the writer", "please cancel the agent foo": group 1 is "agent", group 2 the name.</summary>
    [GeneratedRegex(@"^\s*(?:please,?\s+)?(?:stop|cancel)\s+(?:the\s+)?(agent\s+)?([\p{L}\p{N}_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex StopRequestEn();

    /// <summary>What <c>cancel_agent</c> answers when it stopped a process.</summary>
    [GeneratedRegex(@"^Process (p-\d+(?:\.\d+)*) (?:cancelled|is being cancelled)")]
    private static partial Regex StoppedLine();

    // «dibuja …», «dibujar …», «hazme un diagrama de …», "draw …", "make me a diagram of …" at the start of what to draw.
    [GeneratedRegex(@"^\s*(?:dibuja(?:r|me)?|haz(?:me)?\s+un\s+(?:diagrama|esquema|dibujo)\s+(?:de|del|con)|un\s+(?:diagrama|esquema)\s+(?:de|del)" +
        @"|draw(?:\s+me)?|make(?:\s+me)?\s+an?\s+(?:diagram|sketch|drawing)\s+(?:of|for|with)|an?\s+(?:diagram|sketch)\s+of)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex DrawVerb();

    // What separates the steps of a flow in a sentence («y», «luego», «después», "and", "then", "after").
    [GeneratedRegex(@"\s*(?:,|->|→|\by\b|\bluego\b|\bdespu[eé]s\b|\band\b|\bthen\b|\bafter\b)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex StepSeparator();

    // The tone a draft of the writer states («**Tono pedido:** Formal», "**Requested tone:** Formal").
    [GeneratedRegex(@"\*\*(?:Tono pedido|Requested tone):\*\* *([^\r\n]+)")]
    private static partial Regex ToneLine();

    // The first line of get_current_time.
    [GeneratedRegex(@"utc:\s*(\S+)")]
    private static partial Regex UtcLine();
}
