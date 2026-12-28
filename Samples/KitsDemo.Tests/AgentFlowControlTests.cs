using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace KitsDemo.Tests;

/// <summary>A clock that runs as the system's, moved forward on demand (timers stay the system's).</summary>
internal sealed class ShiftedTime : TimeProvider
{
    private long _offsetTicks;

    public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public override long GetTimestamp() =>
        System.GetTimestamp() + (long)(TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks)).TotalSeconds * System.TimestampFrequency);

    public override long TimestampFrequency => System.TimestampFrequency;
}

/// <summary>The stop button of a process, a command while the principal waits for an answer, and how long a session lasts.</summary>
public sealed partial class AgentFlowTests
{
    [Fact]
    public async Task The_stop_of_a_process_cancels_it_in_the_running_flow_and_is_refused_once_it_ended()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        await SendAsync(client, "s1", Request);
        JsonObject question = await sse.WaitAsync(IsUserQuestion);
        string processId = (string)question["processId"]!;

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, "s1/processes/writer/cancel")).Status);
        (HttpStatusCode status, JsonObject body) = await PostAsync(client, $"s1/processes/{processId}/cancel");

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal((true, "cancelled"), ((bool)body["cancelled"]!, (string)body["delivery"]!));
        JsonObject stopped = await sse.WaitAsync(e => (string)e["type"]! == "agent.completed" && (string)e["processId"]! == processId);
        Assert.Equal("cancelled", (string)stopped["status"]!);
        await sse.WaitAsync("flow.completed");

        (HttpStatusCode again, JsonObject error) = await PostAsync(client, $"s1/processes/{processId}/cancel");
        Assert.Equal((HttpStatusCode.Conflict, "flow.none"), (again, (string)error["code"]!));
        Assert.Equal("flow.none", (string)(await PostAsync(client, "nadie/processes/p-1/cancel")).Body["code"]!);
    }

    [Fact]
    public async Task The_stop_of_a_process_of_a_flow_at_rest_resumes_it_with_cancel_and_that_process_ends_cancelled()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        await SendRestingAsync(client, "s1", Request);
        JsonObject question = await sse.WaitAsync(IsUserQuestion);
        await sse.WaitAsync("flow.hibernated");
        string processId = (string)question["processId"]!;

        // A process that is not live in the saved flow is refused without waking it.
        Assert.Equal("process.notFound", (string)(await PostAsync(client, "s1/processes/p-99/cancel")).Body["code"]!);
        Assert.True((bool)(await StateAsync(client, "s1"))["hibernated"]!);

        (HttpStatusCode status, JsonObject body) = await PostAsync(client, $"s1/processes/{processId}/cancel");

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("resumed", (string)body["delivery"]!);
        await sse.WaitAsync("flow.resumed");
        JsonObject command = await sse.WaitAsync("command.completed");
        Assert.Equal(("cancel", "process.cancelled", processId), ((string)command["command"]!, (string)command["code"]!, (string)command["args"]!["processId"]!));
        // The process ends while the command runs: its agent.completed may come before or after command.completed.
        static bool IsStop(JsonObject e, string id) => (string)e["type"]! == "agent.completed" && (string?)e["processId"] == id;
        JsonObject stopped = sse.Seen.SkipWhile(e => (string)e["type"]! != "flow.resumed").FirstOrDefault(e => IsStop(e, processId))
            ?? await sse.WaitAsync(e => IsStop(e, processId));
        Assert.Equal("cancelled", (string)stopped["status"]!);
    }

    [Fact]
    public async Task A_command_while_the_principal_waits_for_an_answer_runs_aside_and_leaves_the_question_open()
    {
        HttpClient client = await StartAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        (_, JsonObject first) = await SendAsync(client, "s1", Request + ", pero antes pregúntame el formato");
        string questionId = (string)(await sse.WaitAsync("principal.question"))["questionId"]!;
        await sse.WaitAsync(e => (string)e["type"]! == "principal.completed" && (string?)e["questionId"] == questionId);

        (_, JsonObject help) = await SendAsync(client, "s1", "/help");
        Assert.Equal(("posted", (string)first["flowId"]!), ((string)help["delivery"]!, (string)help["flowId"]!));
        JsonObject message = await sse.WaitAsync(e => (string)e["type"]! == "user.message" && (string)e["text"]! == "/help");
        Assert.Null(message["questionId"]);
        Assert.Equal("help", (string)(await sse.WaitAsync("command.completed"))["code"]!);
        Assert.Equal(questionId, (string)(await StateAsync(client, "s1"))["principalQuestion"]!["questionId"]!);

        // Neither does a /name that is not one: the question waits for its answer.
        await SendAsync(client, "s1", "/nada");
        Assert.Null((await sse.WaitAsync(e => (string)e["type"]! == "user.message" && (string)e["text"]! == "/nada"))["questionId"]);
        await sse.WaitAsync("command.unknown");
        Assert.Equal(questionId, (string)(await StateAsync(client, "s1"))["principalQuestion"]!["questionId"]!);

        await SendAsync(client, "s1", "Lista de puntos");
        Assert.Equal(questionId, (string)(await sse.WaitAsync(e => (string)e["type"]! == "user.message" && (string)e["text"]! == "Lista de puntos"))["questionId"]!);
        Assert.Null((await StateAsync(client, "s1"))["principalQuestion"]);
        await PostAsync(client, "s1/cancel");
        await sse.WaitAsync("flow.completed");
    }

    [Fact]
    public async Task A_session_unused_for_its_time_is_released_and_reading_its_state_does_not_create_one()
    {
        ShiftedTime time = new();
        HttpClient client = await StartAsync(services: s => s.AddSingleton<TimeProvider>(time));

        // Reading the state of a session that does not exist creates nothing.
        Assert.Equal(0, (long)(await StateAsync(client, "nueva"))["lastSeq"]!);
        await using (SseClient sse = await SseClient.ConnectAsync(client, "s1"))
        {
            await RunFlowAsync(client, sse, "s1");
        }

        await using SseClient watching = await SseClient.ConnectAsync(client, "s2");
        Assert.True((long)(await StateAsync(client, "s1"))["lastSeq"]! > 0);

        // A day later, the next use of any session releases s1 (no flow, nobody reading it); s2 has a reader and stays.
        bool released = false;
        for (int i = 0; i < 50 && !released; i++)
        {
            time.Advance(TimeSpan.FromHours(25));
            await using (await SseClient.ConnectAsync(client, "otra-" + i))
            {
            }

            released = (long)(await StateAsync(client, "s1"))["lastSeq"]! == 0;
            if (!released)
            {
                await Task.Delay(50);
            }
        }

        Assert.True(released);
        await SendAsync(client, "s2", Request);
        await watching.WaitAsync(IsUserQuestion);
        Assert.Equal(1, (long)watching.Seen[0]["seq"]!);
        await PostAsync(client, "s2/cancel");
    }
}
