using AITaskAgent.Agents;
using AITaskAgent.Agents.Events;
using AITaskAgent.Observability;
using System.Diagnostics;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// The event bridge covers the agent events without knowing them: it reads the properties by name, so an agent's
/// lifecycle and its questions reach a trace with the same tags a step or a tool has.
/// </summary>
public sealed class AgentEventTelemetryTests
{
    [Fact]
    public async Task Agent_events_become_spans_with_their_agent_and_duration_and_the_start_marker_does_not()
    {
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "AITaskAgent.Events",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (spans) { spans.Add(activity); } }
        };
        ActivitySource.AddActivityListener(listener);

        var channel = new EventChannel();
        using var bridge = new EventTelemetryBridge(channel);
        string id = "agents-" + Guid.NewGuid().ToString("N");

        await channel.SendAsync(new AgentStartedEvent { StepName = "researcher", CorrelationId = id, ProcessId = "p-1.1", AgentName = "researcher", Task = "secret task" });
        await channel.SendAsync(new AgentCompletedEvent
        {
            StepName = "researcher", CorrelationId = id, ProcessId = "p-1.1", AgentName = "researcher",
            Status = AgentProcessState.Completed, Duration = TimeSpan.FromSeconds(2)
        });
        await channel.SendAsync(new AgentQuestionEvent
        {
            StepName = "researcher", CorrelationId = id, ProcessId = "p-1.1", AgentName = "researcher", QuestionId = "q-1", Question = "secret question"
        });
        // The handler runs on a background loop: wait for the last event of this run to have its span.
        DateTime limit = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < limit && !Snapshot(spans).Any(s => s.OperationName == "Event.agent.question" && s.GetTagItem("correlation.id") as string == id))
        {
            await Task.Delay(10);
        }

        List<Activity> mine = [.. Snapshot(spans).Where(s => s.GetTagItem("correlation.id") as string == id)];

        Assert.DoesNotContain(mine, s => s.OperationName == "Event.agent.started");
        Activity completed = mine.Single(s => s.OperationName == "Event.agent.completed");
        Assert.Equal("researcher", completed.GetTagItem("agent.name"));
        Assert.Equal("p-1.1", completed.GetTagItem("agent.process_id"));
        Assert.Equal("Completed", completed.GetTagItem("event.status"));
        Assert.Equal(2000, completed.Duration.TotalMilliseconds, precision: 0);
        Activity question = mine.Single(s => s.OperationName == "Event.agent.question");
        Assert.Equal("q-1", question.GetTagItem("question.id"));
        // The text of the question is content: not in the span unless the host asks.
        Assert.DoesNotContain(mine.SelectMany(s => s.TagObjects), t => t.Value?.ToString()?.Contains("secret", StringComparison.Ordinal) == true);
    }

    private static List<Activity> Snapshot(List<Activity> spans)
    {
        lock (spans)
        {
            return [.. spans];
        }
    }
}
