using System.Net;
using System.Text.Json.Nodes;

namespace KitsDemo.Tests;

/// <summary>Stopping agents: asked to the principal in words (cancel_agent in the simulated script), and the cancel of the whole flow.</summary>
public sealed partial class AgentFlowTests
{
    private static bool IsCompletedOf(JsonObject e, string processId) =>
        (string)e["type"]! == "agent.completed" && (string)e["processId"]! == processId;

    [Fact]
    public async Task Asking_the_principal_to_stop_an_agent_stops_it_with_cancel_agent_and_the_flow_ends_with_what_it_has()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        await SendAsync(client, "s1", Request);
        JsonObject question = await sse.WaitAsync(IsUserQuestion);
        string processId = (string)question["processId"]!;

        (HttpStatusCode status, JsonObject posted) = await SendAsync(client, "s1", "Para al writer, ya no lo necesito");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("posted", (string)posted["delivery"]!);
        JsonObject stopped = await sse.WaitAsync(e => IsCompletedOf(e, processId));
        Assert.Equal(("writer", "cancelled"), ((string)stopped["agent"]!, (string)stopped["status"]!));
        Assert.Equal("cancelled by the coordinator: lo ha pedido el usuario", (string)stopped["error"]!);
        await sse.WaitAsync("flow.completed");
        Assert.Contains($"He detenido a writer ({processId}), como pediste", Text(sse.Seen, "principal.event"));
        Assert.DoesNotContain(sse.Seen, e => (string)e["type"]! == "agent.answered");
    }

    [Fact]
    public async Task A_stop_as_the_first_message_of_a_flow_finds_nothing_to_stop_and_launches_nothing()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (_, JsonObject started) = await SendAsync(client, "s1", "Detén la investigación");

        Assert.Equal("started", (string)started["delivery"]!);
        await sse.WaitAsync("flow.completed");
        Assert.Contains("No hay ningún proceso de «researcher» en este flujo", Text(sse.Seen, "principal.event"));
        Assert.DoesNotContain(sse.Seen, e => (string)e["type"]! == "agent.started");
    }

    [Fact]
    public async Task A_request_that_starts_with_para_is_not_a_stop()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        await RunFlowAsync(client, sse, "s1", "Para mañana, prepara una nota breve sobre el café");

        Assert.Contains(sse.Seen, e => (string)e["type"]! == "agent.started" && (string)e["agent"]! == "researcher");
        Assert.DoesNotContain("detener", Text(sse.Seen, "principal.event"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancelling_the_flow_cancels_the_agents_that_run_and_those_that_wait()
    {
        // With a delay the researcher is still in its long turn when the writer asks the user.
        HttpClient client = await StartAsync(simulatedDelayMs: 150);
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        await SendAsync(client, "s1", Request);
        JsonObject question = await sse.WaitAsync(IsUserQuestion);
        static bool IsResearcherStart(JsonObject e) => (string)e["type"]! == "agent.started" && (string)e["agent"]! == "researcher";
        string researcher = (string)(sse.Seen.FirstOrDefault(IsResearcherStart) ?? await sse.WaitAsync(IsResearcherStart))["processId"]!;
        Assert.DoesNotContain(sse.Seen, e => IsCompletedOf(e, researcher));

        Assert.True((bool)(await PostAsync(client, "s1/cancel")).Body["cancelled"]!);

        JsonObject completed = await sse.WaitAsync("flow.completed");
        Assert.Equal("cancelled", (string)completed["reason"]!);
        Assert.Equal("cancelled", (string)sse.Seen.Single(e => IsCompletedOf(e, researcher))["status"]!);
        Assert.Equal("cancelled", (string)sse.Seen.Single(e => IsCompletedOf(e, (string)question["processId"]!))["status"]!);
    }

    [Fact]
    public async Task Cancelling_a_flow_at_rest_ends_its_waiting_agents_as_cancelled_before_flow_completed()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        await SendRestingAsync(client, "s1", Request);
        JsonObject question = await sse.WaitAsync(IsUserQuestion);
        await sse.WaitAsync("flow.hibernated");
        string processId = (string)question["processId"]!;

        Assert.True((bool)(await PostAsync(client, "s1/cancel")).Body["cancelled"]!);

        JsonObject completed = await sse.WaitAsync("flow.completed");
        JsonObject stopped = sse.Seen.Single(e => IsCompletedOf(e, processId));
        Assert.Equal(("writer", "cancelled"), ((string)stopped["agent"]!, (string)stopped["status"]!));
        Assert.True((long)stopped["seq"]! < (long)completed["seq"]!);
        Assert.True((long)stopped["seq"]! > (long)sse.Seen.Single(e => (string)e["type"]! == "flow.hibernated")["seq"]!);
        Assert.Single(sse.Seen, e => (string)e["type"]! == "agent.completed" && (string)e["status"]! == "cancelled");
    }
}
