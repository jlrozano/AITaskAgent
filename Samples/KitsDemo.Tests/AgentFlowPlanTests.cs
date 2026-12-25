using System.Net;
using System.Text.Json.Nodes;

namespace KitsDemo.Tests;

/// <summary>
/// A plan of the principal (<c>run_plan</c>) in the simulated mode: proposed to the user with the coordinator's
/// <c>ask_user</c>, run by the coordinator (the pros and the cons at the same time, then the report, then its review) and
/// presented; and a plan the user does not approve.
/// </summary>
public sealed partial class AgentFlowTests
{
    private const string PlanRequest = "Prepara un informe técnico sobre la computación sin servidor, investigando pros y contras";

    private static bool Is(JsonObject e, string type, string? processId = null) =>
        (string)e["type"]! == type && (processId is null || (string?)e["processId"] == processId);

    [Fact]
    public async Task A_plan_is_proposed_with_its_steps_runs_when_the_user_chooses_Ejecutar_and_the_principal_presents_its_report()
    {
        // The overlap of the two researchers is checked below. With no delay a researcher's turn is only yields, and under the load
        // of the full suite the first one could end before the thread pool started the second; with 20 ms per pause each turn of a
        // researcher takes some hundreds of milliseconds, far more than that start can lag.
        HttpClient client = await StartAsync(simulatedDelayMs: 20);
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (HttpStatusCode status, JsonObject started) = await SendAsync(client, "s1", PlanRequest);
        Assert.Equal(HttpStatusCode.OK, status);
        string flowId = (string)started["flowId"]!;

        // The proposal: the question of the principal with the options of the demo and the plan's tree.
        JsonObject question = await sse.WaitAsync("principal.question");
        Assert.Equal(["Ejecutar", "Cambiar…"], question["options"]!.AsArray().Select(o => (string)o!));
        string text = (string)question["question"]!;
        Assert.StartsWith("Plan: Informe técnico de pros y contras\n1a. researcher (en paralelo): ", text, StringComparison.Ordinal);
        Assert.Contains("\n2. writer: ", text, StringComparison.Ordinal);
        Assert.EndsWith("\n¿Lo ejecuto?", text, StringComparison.Ordinal);
        Assert.Equal("p-1", (string)question["plan"]!["processId"]!);
        Assert.Equal("ParallelStep", (string)question["plan"]!["root"]!["steps"]![0]!["type"]!);
        Assert.DoesNotContain(sse.Seen, e => Is(e, "agent.started"));

        (HttpStatusCode answered, _) = await SendAsync(client, "s1", "Ejecutar");
        Assert.Equal(HttpStatusCode.OK, answered);
        await sse.WaitAsync(e => Is(e, "flow.completed") && (string)e["flowId"]! == flowId);
        List<JsonObject> events = [.. sse.Seen.Where(e => (string?)e["flowId"] == flowId)];

        // The plan's process, then its steps as processes of their own under it (the reviewer asks the coordinator, so it
        // has two activations).
        JsonObject plan = Assert.Single(events, e => Is(e, "plan.started"));
        Assert.True((bool)plan["confirmed"]!);
        Assert.Equal(["p-1", "p-1.1", "p-1.2", "p-1.3", "p-1.4"],
            events.Where(e => Is(e, "agent.started")).Select(e => (string)e["processId"]!).Distinct().Order(StringComparer.Ordinal));
        Assert.All(events.Where(e => Is(e, "agent.started") && (string)e["processId"]! != "p-1"), e => Assert.Equal("p-1", (string)e["planId"]!));

        // The pros and the cons at the same time; the report after both; the review after the report.
        long Seq(string type, string processId) => (long)events.First(e => Is(e, type, processId))["seq"]!;
        Assert.True(Seq("agent.started", "p-1.2") < Seq("agent.completed", "p-1.1") && Seq("agent.started", "p-1.1") < Seq("agent.completed", "p-1.2"));
        Assert.True(Seq("agent.started", "p-1.3") > Math.Max(Seq("agent.completed", "p-1.1"), Seq("agent.completed", "p-1.2")));
        Assert.True(Seq("agent.started", "p-1.4") > Seq("agent.completed", "p-1.3"));
        Assert.All(events.Where(e => Is(e, "agent.completed")), e => Assert.Equal("completed", (string)e["status"]!));

        // The principal presents the writer's report whole, with the reviewer's verdict in its intro.
        string report = Text(events.Where(e => (string?)e["processId"] == "p-1.3"), "agent.event", "writer").Trim();

        // The two researchers return the same findings: the report lists each one once. Its «Encargo» is the user's
        // request, not the plan's internal brief.
        string[] findings = [.. report.Split('\n').Where(l => l.StartsWith("- **Hallazgo", StringComparison.Ordinal))];
        Assert.Equal(3, findings.Length);
        Assert.Equal(findings.Length, findings.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains($"**Encargo:** {PlanRequest}\n", report, StringComparison.Ordinal);
        Assert.DoesNotContain("[Brief of the plan]", report, StringComparison.Ordinal);
        Assert.DoesNotContain("[Your step]", report, StringComparison.Ordinal);
        int last =events.Where(e => Is(e, "principal.started")).Max(e => (int)e["activation"]!);
        string answer = StreamTexts(events)[$"{flowId}|p|{last}|text.delta"].Trim();
        Assert.StartsWith("Aquí tienes el informe del plan p-1, tal como lo ha escrito el redactor. La revisión: ", answer, StringComparison.Ordinal);
        Assert.EndsWith("\n\n" + report, answer, StringComparison.Ordinal);

        // Every process of the plan, the plan too, is in the result store under its own id.
        string[] files = Directory.GetFiles(Path.Combine(_dir, "App_Data", "agent-results"), "p-*.json", SearchOption.AllDirectories);
        Assert.Equal(["p-1.1.json", "p-1.2.json", "p-1.3.json", "p-1.4.json", "p-1.json"], files.Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_plan_the_user_does_not_approve_does_not_run_and_the_principal_asks_what_to_change()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (_, JsonObject started) = await SendAsync(client, "s1", PlanRequest);
        string flowId = (string)started["flowId"]!;
        await sse.WaitAsync("principal.question");

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "s1", "Cambiar…")).Status);
        await sse.WaitAsync(e => Is(e, "flow.completed") && (string)e["flowId"]! == flowId);
        List<JsonObject> events = [.. sse.Seen.Where(e => (string?)e["flowId"] == flowId)];

        Assert.DoesNotContain(events, e => Is(e, "plan.started") || Is(e, "agent.started"));
        int last = events.Where(e => Is(e, "principal.started")).Max(e => (int)e["activation"]!);
        Assert.StartsWith("De acuerdo, no lo ejecuto.", StreamTexts(events)[$"{flowId}|p|{last}|text.delta"].Trim(), StringComparison.Ordinal);
    }
}
