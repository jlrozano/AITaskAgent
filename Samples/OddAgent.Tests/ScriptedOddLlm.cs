using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace OddAgent.Tests;

/// <summary>Which step of the ODD workflow a model call belongs to (told apart by the role's model marker and the prompt text).</summary>
internal enum OddCall
{
    Recall,
    Authorize,
    AnswerReadonly,
    Scout,
    ExploreDocs,
    ExploreCode,
    ExploreTests,
    Frame,
    Plan,
    CreateDoc,
    SyncDoc,
    Remember,
    CoderRed,
    CoderGreen,
    Verifier,
    Close,
    Unknown
}

/// <summary>One call the workflow made to the model, as the model saw it.</summary>
/// <param name="Kind">Step the call belongs to.</param>
/// <param name="Model">Model marker of the role.</param>
/// <param name="System">System prompt.</param>
/// <param name="User">Last user message (the rendered prompt).</param>
/// <param name="Number">Ordinal of this call among the calls of its kind.</param>
/// <param name="Tools">Tool names offered to the model.</param>
/// <param name="ToolResult">When the call is the follow-up of a tool loop: the content of the last tool message the model was shown (null for a first call).</param>
internal sealed record OddLlmCall(OddCall Kind, string Model, string? System, string User, int Number, IReadOnlyList<string> Tools, string? ToolResult = null);

/// <summary>
/// The model of the harness: answers each LLM step of <c>workflow.yaml</c> from an <see cref="OddScenario"/> (the same canned answers as
/// <c>docs/odd-agent/visor/sim.js</c>), records what every call received and, like the real scribe, writes the task document to disk.
/// Registered under the name <c>openai</c> so the package's own <c>config.json</c> resolves to it unchanged.
/// </summary>
internal sealed class ScriptedOddLlm(OddScenario scenario, string docsRoot) : ILlmService
{
    private readonly ConcurrentDictionary<OddCall, int> _counts = new();
    private readonly ConcurrentDictionary<OddCall, int> _stepCalls = new();

    public string Name => "openai";

    public ConcurrentQueue<OddLlmCall> Calls { get; } = new();

    public IReadOnlyList<OddLlmCall> Of(OddCall kind) => [.. Calls.Where(c => c.Kind == kind)];

    /// <summary>Awaited before every call (a test holds a turn in flight with it); null does nothing.</summary>
    public Func<CancellationToken, Task>? BeforeCall { get; set; }

    public async Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        if (BeforeCall is { } gate)
        {
            await gate(cancellationToken);
        }

        return Invoke(request);
    }

    private LlmResult Invoke(LlmRequest request)
    {
        string user = request.Conversation.History.Messages.LastOrDefault(m => m.Role == "user")?.Content ?? "";
        OddCall kind = Classify(request.Model, user);
        int n = _counts.AddOrUpdate(kind, 1, (_, v) => v + 1);

        // A call right after a tool result is the follow-up of the step's tool loop; any other call opens a step run.
        Message? last = request.Conversation.History.Messages.LastOrDefault();
        bool followUp = last?.Role == "tool";
        Calls.Enqueue(new OddLlmCall(kind, request.Model, request.SystemPrompt, user, n, [.. (request.Tools ?? []).Select(t => t.Name)], followUp ? last!.Content : null));

        if (!followUp)
        {
            // Tool calls of the scenario: "the Nth run of this kind of step asks for these tools" (the engine then really executes them).
            int run = _stepCalls.AddOrUpdate(kind, 1, (_, v) => v + 1);
            List<ToolCall> calls = [.. scenario.ToolCalls.Where(t => t.Kind == kind && t.Run == run)
                .Select((t, i) => new ToolCall { Id = $"call_{kind}_{run}_{i}", Name = t.Tool, Arguments = t.ArgumentsJson })];
            if (calls.Count > 0)
            {
                return LlmResult.Success([new LlmResponse { Content = "", ToolCalls = calls, FinishReason = FinishReason.ToolCalls }], costUsd: scenario.CostPerCallUsd);
            }
        }

        return LlmResult.Success([new LlmResponse { Content = Answer(kind, n, user), FinishReason = FinishReason.Stop }], costUsd: scenario.CostPerCallUsd);
    }

    public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public int EstimateTokenCount(string text) => text.Length / 4;

    public int GetMaxContextTokens(string? model = null) => 8192;

    /// <summary>The model name of a role is a marker in config.json (MODEL_CODER...), which is what tells the roles apart.</summary>
    private static OddCall Classify(string model, string user) => model switch
    {
        "MODEL_TRIAGE" => OddCall.Authorize,
        "MODEL_EXPLORER" when user.Contains("Recupera de la memoria", StringComparison.Ordinal) => OddCall.Recall,
        "MODEL_EXPLORER" when user.Contains("Haz tu primera pasada", StringComparison.Ordinal) => OddCall.Scout,
        "MODEL_EXPLORER" when user.Contains("repositorio de documentos md", StringComparison.Ordinal) => OddCall.ExploreDocs,
        "MODEL_EXPLORER" when user.Contains("el código en ", StringComparison.Ordinal) => OddCall.ExploreCode,
        "MODEL_EXPLORER" when user.Contains("los tests en ", StringComparison.Ordinal) => OddCall.ExploreTests,
        "MODEL_EXPLORER" => OddCall.AnswerReadonly,
        "MODEL_PLANNER" when user.Contains("Hallazgos de los exploradores", StringComparison.Ordinal) => OddCall.Frame,
        "MODEL_PLANNER" => OddCall.Plan,
        "MODEL_SCRIBE" when user.Contains("Guarda la memoria del turno", StringComparison.Ordinal) => OddCall.Remember,
        "MODEL_SCRIBE" when user.Contains("Escribe el documento de tarea", StringComparison.Ordinal) => OddCall.CreateDoc,
        "MODEL_SCRIBE" => OddCall.SyncDoc,
        "MODEL_CODER" when user.StartsWith("Fase RED", StringComparison.Ordinal) => OddCall.CoderRed,
        "MODEL_CODER" => OddCall.CoderGreen,
        "MODEL_VERIFIER" => OddCall.Verifier,
        "MODEL_REPORTER" => OddCall.Close,
        _ => OddCall.Unknown
    };

    private string Answer(OddCall kind, int n, string user)
    {
        switch (kind)
        {
            case OddCall.Authorize:
                return new JObject
                {
                    ["intent"] = Intent(n),
                    ["reason"] = "(scripted)",
                    ["question"] = Intent(n) == "ambiguous" ? OddScenario.AmbiguousQuestion : "",
                    ["isNewRequest"] = n > 1 ? scenario.FollowUpIsNewRequest : scenario.FirstIsNewRequest
                }.ToString();
            case OddCall.Recall:
                return scenario.MemoryNote;
            case OddCall.Scout:
                return new JObject
                {
                    ["summary"] = "Validador de pedidos localizado",
                    ["findings"] = new JArray(scenario.ScoutFindings.Cast<object>().ToArray()),
                    ["uncertainty"] = new JArray("no se ha mirado quién más usa el validador"),
                    ["testRunner"] = scenario.ScoutTestRunner,
                    ["needsFanOut"] = scenario.NeedsFanOut,
                    ["fanOutReason"] = scenario.NeedsFanOut ? "hay que mapear documentos, código y tests" : "basta con lo visto"
                }.ToString();
            case OddCall.Remember:
                return "docs/odd/demo.md — Memoria del turno";
            case OddCall.AnswerReadonly:
                return new JObject
                {
                    ["response"] = OddScenario.ReadonlyAnswer,
                    ["durableFindings"] = new JArray(scenario.ReadonlyFindings.Cast<object>().ToArray())
                }.ToString();
            case OddCall.ExploreDocs:
                return Findings("Decisiones relevantes en docs/", ["docs/decisiones.md"], [], "");
            case OddCall.ExploreCode:
                return Findings("Código afectado", ["src/Pedidos/Validador.cs"], ["lo usa Facturas"], "");
            case OddCall.ExploreTests:
                return Findings("Tests existentes", ["tests/PedidosTests.cs"], [], "dotnet test");
            case OddCall.Frame:
                return new JObject
                {
                    ["needsDecision"] = scenario.NeedsDecision,
                    ["question"] = scenario.NeedsDecision ? OddScenario.DecisionQuestion : "",
                    ["options"] = scenario.NeedsDecision
                        ? new JArray(Option("Rechazar", "Error de validación"), Option("Abono", "Se registra como abono"))
                        : new JArray(),
                    ["assumption"] = scenario.Assumption
                }.ToString();
            case OddCall.Plan:
                return scenario.PlanJsonFor(n).ToString();
            case OddCall.CreateDoc:
                string path = Path.Combine(docsRoot, "tasks", scenario.DocName + ".md");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, scenario.DocText(scenario.PlanJson(), scenario.Message, withLog: !(scenario.DocFailsOnce && n == 1), "\n"));
                return "documento escrito";
            case OddCall.Verifier:
                bool reject = (scenario.VerifierRejectsOnce && n == 1) || n <= scenario.VerifierRejectsTimes;
                return new JObject
                {
                    ["results"] = new JArray(new JObject
                    {
                        ["spec"] = "S1",
                        ["ok"] = !reject,
                        ["evidence"] = reject ? "el caso borde no se cubre" : "ejemplo ejecutado"
                    }),
                    ["failedTasks"] = reject ? new JArray("T1") : new JArray()
                }.ToString();
            case OddCall.Close:
                return new JObject
                {
                    ["status"] = "done",
                    ["verified"] = new JArray("Tarea con RED y GREEN observados"),
                    ["failedOrPending"] = new JArray(),
                    ["believedNotProven"] = new JArray("comportamiento en Windows no probado"),
                    ["riskLine"] = scenario.Risk == "high" ? "Risk: item 3 (cambia un contrato que otros consumen)" : "Risk: none",
                    ["nextStep"] = "Revisar el diff",
                    ["deliveryQuestion"] = "¿Hago commit y abro PR?"
                }.ToString();
            default:
                return "ok";
        }
    }

    /// <summary>Intent of the n-th classification: the scenario's, or its follow-up from the second one on.</summary>
    private string Intent(int n) => n > 1 && scenario.FollowUpIntent is { } next ? next : scenario.Intent;

    private static JObject Option(string label, string description) => new() { ["label"] = label, ["description"] = description };

    private static string Findings(string summary, string[] files, string[] risks, string runner) => new JObject
    {
        ["summary"] = summary,
        ["files"] = new JArray(files),
        ["risks"] = new JArray(risks),
        ["testRunner"] = runner
    }.ToString();
}
