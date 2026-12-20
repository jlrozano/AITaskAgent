using System.Net;
using System.Text.Json.Nodes;

namespace KitsDemo.Tests;

/// <summary>A second flow that builds on the first one: the result store, <c>inputs</c> and <c>present_result</c>.</summary>
public sealed partial class AgentFlowTests
{
    [Fact]
    public async Task Redoing_the_note_as_a_report_hands_the_earlier_results_to_the_writer_and_the_principal_presents_the_report_whole()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        // Flow 1: the usual note (researcher p-1 and writer p-2, which asks the tone).
        string first = await RunFlowAsync(client, sse, "s1");

        // Flow 2: «rehazlo…». The principal reads what flow 1 left and launches the writer with it as inputs.
        (HttpStatusCode status, JsonObject started) = await SendAsync(client, "s1", "Rehazlo como informe con diagramas");
        Assert.Equal(HttpStatusCode.OK, status);
        string second = (string)started["flowId"]!;
        Assert.NotEqual(first, second);
        await sse.WaitAsync(e => (string)e["type"]! == "flow.completed" && (string)e["flowId"]! == second);
        List<JsonObject> events = [.. sse.Seen.Where(e => (string?)e["flowId"] == second)];

        // The writer of flow 2 has a new id of the conversation, and the two results of flow 1 as its inputs (the event
        // carries the task the principal wrote; the coordinator appends the inputs to what the agent receives).
        JsonObject writer = Assert.Single(events, e => (string)e["type"]! == "agent.started");
        Assert.Equal(("writer", "p-3"), ((string)writer["agent"]!, (string)writer["processId"]!));
        Assert.Equal(["p-1", "p-2"], writer["inputs"]!.AsArray().Select(i => (string)i!));
        Assert.DoesNotContain("[Inputs:", (string)writer["task"]!, StringComparison.Ordinal);

        // It loaded the Excalidraw skill and wrote the report with a named scene; it did not ask the tone again.
        Assert.DoesNotContain(events, IsUserQuestion);
        Assert.Contains(events, e => (string)e["type"]! == "agent.event" && (string)e["event"]!["type"]! == "tool.started" && (string)e["event"]!["name"]! == "load_skill");
        string report = Text(events, "agent.event", "writer").Trim();
        Assert.Contains("**Tono:** cercano y directo", report, StringComparison.Ordinal);
        Assert.Contains("- **Hallazgo 1.**", report, StringComparison.Ordinal);
        Assert.Contains("### Cómo se ha elaborado\n\n```excalidraw title=elaboracion-informe.excalidraw\n{", report, StringComparison.Ordinal);

        // The principal's last activation answered with the report itself, after one line of its own: nothing rewritten.
        int lastActivation = events.Where(e => (string)e["type"]! == "principal.started").Max(e => (int)e["activation"]!);
        string answer = StreamTexts(events)[$"{second}|p|{lastActivation}|text.delta"].Trim();
        Assert.StartsWith("Aquí tienes el informe tal como lo ha escrito el redactor", answer, StringComparison.Ordinal);
        Assert.EndsWith("\n\n" + report, answer, StringComparison.Ordinal);
        Assert.Contains(events, e => (string)e["type"]! == "principal.completed" && (int)e["activation"]! == lastActivation && (bool)e["ok"]!);

        // The processes of both flows are in the conversation's folder of the result store.
        string[] files = Directory.GetFiles(Path.Combine(_dir, "App_Data", "agent-results"), "p-*.json", SearchOption.AllDirectories);
        Assert.Equal(["p-1.json", "p-2.json", "p-3.json"], files.Select(Path.GetFileName).Order());
    }
}
