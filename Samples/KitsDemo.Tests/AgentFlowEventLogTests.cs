using System.Text.Json.Nodes;
using KitsDemo.Agents;

namespace KitsDemo.Tests;

/// <summary>The session log on its own: the compaction of deltas, what a reader in the middle of a run gets, and the readers that hold it back.</summary>
public sealed class AgentFlowEventLogTests
{
    private const string Flow = "f1";

    private static readonly string P1 = AgentFlowEventTranslator.PrincipalStream(Flow, 1);
    private static readonly string A1 = AgentFlowEventTranslator.AgentStream(Flow, "writer", "p-1");

    private static long Delta(AgentFlowEventLog log, string stream, string text, string kind = "text.delta") => stream == P1
        ? log.AppendDelta(stream, "principal.event", Flow, ("activation", 1), ("event", new JsonObject { ["type"] = kind, ["text"] = text }))
        : log.AppendDelta(stream, "agent.event", Flow, ("agent", "writer"), ("processId", "p-1"), ("event", new JsonObject { ["type"] = kind, ["text"] = text }));

    private static List<JsonObject> Read(AgentFlowEventLog log, long after = 0, AgentFlowEventLog.Reader? reader = null) =>
        [.. log.ReadAfter(after, reader).Entries.Select(e => Parse(e.Frame))];

    private static JsonObject Parse(string frame)
    {
        string data = frame.Split('\n').Single(l => l.StartsWith("data: ", StringComparison.Ordinal))[6..];
        JsonObject e = (JsonObject)JsonNode.Parse(data)!;
        Assert.StartsWith($"id: {(long)e["seq"]!}\nevent: {(string)e["type"]!}\n", frame, StringComparison.Ordinal);
        return e;
    }

    private static string Text(IEnumerable<JsonObject> events, string type) =>
        string.Concat(events.Where(e => (string)e["type"]! == type && (string)e["event"]!["type"]! == "text.delta").Select(e => (string)e["event"]!["text"]!));

    [Fact]
    public void An_ended_run_of_deltas_becomes_one_event_in_the_place_and_with_the_seq_of_its_first_delta()
    {
        AgentFlowEventLog log = new();
        log.Append("principal.started", Flow, ("activation", 1));
        long first = Delta(log, P1, "Hola");
        Delta(log, A1, "Soy ");
        Delta(log, P1, ", ");
        log.Append("agent.question", Flow, ("agent", "writer"), ("processId", "p-1"));
        Delta(log, A1, "el escritor");
        Delta(log, P1, "mundo");
        long last = log.LastSeq;

        // Nothing is joined while a run is open.
        Assert.Equal(7, log.Count);

        log.EndStreams(P1);
        List<JsonObject> events = Read(log);

        // The three deltas of the principal are one event where the first was, with all the text and the last seq it covers.
        Assert.Equal(5, events.Count);
        JsonObject merged = events[1];
        Assert.Equal(("principal.event", first, "Hola, mundo"), ((string)merged["type"]!, (long)merged["seq"]!, (string)merged["event"]!["text"]!));
        Assert.Equal((last, 3), ((long)merged["merged"]!["to"]!, (int)merged["merged"]!["count"]!));
        // The events of other streams stay where they were; the writer's deltas are still separate (its stream did not end).
        Assert.Equal(["principal.started", "principal.event", "agent.event", "agent.question", "agent.event"], events.Select(e => (string)e["type"]!));
        Assert.Equal(events.Select(e => (long)e["seq"]!).Order(), events.Select(e => (long)e["seq"]!));
        Assert.Null(events[2]["merged"]);
    }

    [Fact]
    public void A_reader_that_comes_back_inside_a_joined_run_gets_the_rest_of_its_text_at_the_first_delta_it_missed()
    {
        AgentFlowEventLog log = new();
        Delta(log, P1, "uno ");
        long second = Delta(log, P1, "dos ");
        long other = log.Append("agent.started", Flow, ("agent", "writer"), ("processId", "p-1"));
        long third = Delta(log, P1, "tres");
        log.EndStreams(P1);

        // It had read "uno " and "dos " before losing the connection.
        List<JsonObject> rest = Read(log, after: second);

        Assert.Equal([other, third], rest.Select(e => (long)e["seq"]!));
        Assert.Equal("tres", (string)rest[1]["event"]!["text"]!);
        Assert.Equal(third, (long)rest[1]["merged"]!["to"]!);

        // One that had read the joined event (seq of the first delta) and then the agent: nothing of the run comes again
        // but a part it drops by its rule (its stream is already seen up to merged.to).
        rest = Read(log, after: other);
        JsonObject again = Assert.Single(rest);
        Assert.Equal((third, third), ((long)again["seq"]!, (long)again["merged"]!["to"]!));
    }

    [Fact]
    public void A_connected_reader_receives_every_delta_and_the_run_is_joined_once_it_has_read_it()
    {
        AgentFlowEventLog log = new();
        using AgentFlowEventLog.Reader reader = log.OpenReader(0);
        Delta(log, P1, "a");
        Assert.Single(Read(log, 0, reader));
        Delta(log, P1, "b");
        Delta(log, P1, "c");
        log.EndStreams(P1);

        // It has not read "b" and "c" yet: they are kept as they were sent.
        Assert.Equal(3, log.Count);
        List<JsonObject> next = Read(log, 1, reader);
        Assert.Equal(["b", "c"], next.Select(e => (string)e["event"]!["text"]!));

        // Now it has: the next reader from the start gets one event.
        JsonObject joined = Assert.Single(Read(log));
        Assert.Equal("abc", (string)joined["event"]!["text"]!);
    }

    [Fact]
    public void A_reader_that_leaves_lets_the_run_be_joined()
    {
        AgentFlowEventLog log = new();
        AgentFlowEventLog.Reader reader = log.OpenReader(0);
        Delta(log, P1, "a");
        Delta(log, P1, "b");
        log.EndStreams(P1);
        Assert.Equal(2, log.Count);
        Assert.Equal(1, log.Readers);

        reader.Dispose();

        Assert.Equal(0, log.Readers);
        Assert.Equal(1, log.Count);
    }

    [Fact]
    public void Reasoning_and_text_are_runs_of_their_own_and_the_order_between_them_is_kept()
    {
        AgentFlowEventLog log = new();
        Delta(log, P1, "pienso ", "thinking.delta");
        Delta(log, P1, "más", "thinking.delta");
        Delta(log, P1, "Respuesta ");
        Delta(log, P1, "final");

        // As the translator does: any other event of a stream ends its run.
        log.EndStreams(P1);
        log.Append("principal.event", Flow, ("activation", 1), ("event", new JsonObject { ["type"] = "tool.started", ["callId"] = "tc1", ["name"] = "x" }));
        Delta(log, P1, "Tras la herramienta");
        log.EndStreams(Flow + "|");

        List<JsonObject> events = Read(log);
        Assert.Equal([("thinking.delta", "pienso más"), ("text.delta", "Respuesta final"), ("tool.started", null), ("text.delta", "Tras la herramienta")],
            events.Select(e => ((string)e["event"]!["type"]!, (string?)e["event"]!["text"])));
    }

    [Fact]
    public void A_long_answer_is_joined_in_pieces_and_a_small_log_keeps_all_of_it()
    {
        // 40 events kept: without joining, a reload of these 1000 deltas would only see the last 40.
        AgentFlowEventLog log = new(capacity: 40);
        log.Append("principal.started", Flow, ("activation", 1));
        string expected = string.Concat(Enumerable.Range(0, 1000).Select(i => $"{i} "));
        for (int i = 0; i < 1000; i++)
        {
            Delta(log, P1, $"{i} ");
        }

        log.EndStreams(P1);
        log.Append("principal.completed", Flow, ("activation", 1), ("ok", true));

        Assert.True(log.Count < 40, $"{log.Count} events");
        List<JsonObject> events = Read(log);
        Assert.Equal("principal.started", (string)events[0]["type"]!);
        Assert.Equal(expected, Text(events, "principal.event"));
    }

    [Fact]
    public void A_run_whose_first_deltas_were_trimmed_is_joined_with_the_ones_still_kept()
    {
        AgentFlowEventLog log = new(capacity: 3);

        // A reader that does not read holds the run back, and meanwhile the log keeps only its last three deltas.
        AgentFlowEventLog.Reader reader = log.OpenReader(0);
        Delta(log, P1, "a");
        Delta(log, P1, "b");
        Delta(log, P1, "c");
        Delta(log, P1, "d");
        Delta(log, P1, "e");
        log.EndStreams(P1);
        Assert.Equal(3, log.Count);
        Assert.Equal(["c", "d", "e"], Read(log, 0, reader).Select(e => (string)e["event"]!["text"]!));
        reader.Dispose();

        JsonObject joined = Assert.Single(Read(log));
        Assert.Equal((3L, "cde", 5L), ((long)joined["seq"]!, (string)joined["event"]!["text"]!, (long)joined["merged"]!["to"]!));
    }
}
