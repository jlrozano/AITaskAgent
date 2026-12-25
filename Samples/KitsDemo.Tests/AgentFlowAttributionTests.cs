using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AITaskAgent.Agents;
using AITaskAgent.Agents.Events;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using KitsDemo.Agents;
using KitsDemo.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace KitsDemo.Tests;

/// <summary>
/// What a run with a real model showed in the demo: the traffic of two processes of the same agent, attributed each to its
/// process by the step path of its events, and a server that compresses the page without being asked.
/// </summary>
public sealed class AgentFlowAttributionTests
{
    private const string Flow = "f1";
    private const string Root = "agent-flow/Coordinator/r1/";

    private static TemplateLlmStep<StepResult<string>, LlmStringStepResult> Step(string name, SimulatedPersona persona) =>
        new(name, LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = new SimulatedAgentsLlm(persona, TimeSpan.Zero, UiLanguage.Es) }, Model = "simulated" }),
            promptTemplateString: "{{ input }}", systemTemplateString: name);

    private static List<JsonObject> Translate(params IProgressEvent[] events)
    {
        AgentCoordinatorStep coordinator = new("Coordinator", Step("Principal", SimulatedPersona.Principal),
            [new AgentCatalogEntry("researcher", "Researches.", Step("Researcher", SimulatedPersona.Researcher))]);
        AgentFlowEventLog log = new();
        int calls = 0;
        AgentFlowEventTranslator translator = new(log, Flow, coordinator, () => $"c-{++calls}", (_, _) => { }, _ => { }, null, NullLogger.Instance);
        Channel<IProgressEvent> channel = Channel.CreateUnbounded<IProgressEvent>();
        foreach (IProgressEvent e in events)
        {
            Assert.True(channel.Writer.TryWrite(e));
        }

        channel.Writer.Complete();
        translator.PumpAsync(channel.Reader).GetAwaiter().GetResult();
        return [.. log.ReadAfter(0).Entries.Select(e => (JsonObject)JsonNode.Parse(e.Frame.Split('\n').Single(l => l.StartsWith("data: ", StringComparison.Ordinal))[6..])!)];
    }

    private static AgentStartedEvent Started(string processId) => new()
    {
        StepName = "Coordinator", CorrelationId = Flow, StepPath = Root + processId + "/1", ProcessId = processId, AgentName = "researcher", Task = "t", Activation = 1,
    };

    private static LlmResponseEvent Delta(string? processId, string text) => new()
    {
        StepName = "Researcher", CorrelationId = Flow, StepPath = processId is null ? null : Root + processId + "/1/Researcher", Content = text, FinishReason = FinishReason.Streaming,
    };

    [Fact]
    public void With_two_processes_of_one_agent_running_each_agent_event_names_the_process_its_step_path_belongs_to()
    {
        List<JsonObject> events = Translate(
            Started("p-1"),
            Started("p-2"),
            Delta("p-1", "uno "),
            Delta("p-2", "dos "),
            new ToolStartedEvent { StepName = "Researcher", CorrelationId = Flow, StepPath = Root + "p-2/1/Researcher", ToolName = "web_fetch" },
            Delta("p-1", "más"),
            new ToolCompletedEvent { StepName = "Researcher", CorrelationId = Flow, StepPath = Root + "p-2/1/Researcher", ToolName = "web_fetch", Success = true },
            // A sender that sets no path: with two processes running, the process cannot be told.
            Delta(null, "?"),
            new AgentCompletedEvent { StepName = "Coordinator", CorrelationId = Flow, ProcessId = "p-1", AgentName = "researcher", Status = AgentProcessState.Completed },
            new AgentCompletedEvent { StepName = "Coordinator", CorrelationId = Flow, ProcessId = "p-2", AgentName = "researcher", Status = AgentProcessState.Completed });

        List<JsonObject> traffic = [.. events.Where(e => (string)e["type"]! == "agent.event")];
        string TextOf(string? processId) => string.Concat(traffic
            .Where(e => (string?)e["processId"] == processId && (string)e["event"]!["type"]! == "text.delta")
            .Select(e => (string)e["event"]!["text"]!));

        Assert.Equal("uno más", TextOf("p-1"));
        Assert.Equal("dos ", TextOf("p-2"));
        Assert.Equal("?", TextOf(null));
        Assert.Equal(["p-2", "p-2"], traffic.Where(e => ((string)e["event"]!["type"]!).StartsWith("tool.", StringComparison.Ordinal)).Select(e => (string?)e["processId"]));
    }

    [Fact]
    public void A_single_running_process_still_gets_the_traffic_of_events_without_a_step_path()
    {
        List<JsonObject> events = Translate(Started("p-1"), Delta(null, "solo"),
            new AgentCompletedEvent { StepName = "Coordinator", CorrelationId = Flow, ProcessId = "p-1", AgentName = "researcher", Status = AgentProcessState.Completed });

        JsonObject text = Assert.Single(events, e => (string)e["type"]! == "agent.event");
        Assert.Equal("p-1", (string?)text["processId"]);
    }

    /// <summary>A connection that ignores what is written and reads back a canned HTTP response.</summary>
    private sealed class CannedConnection(byte[] response) : Stream
    {
        private readonly MemoryStream _response = new(response);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => _response.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) { }
    }

    [Fact]
    public async Task web_fetch_decompresses_a_gzip_page_the_server_sends_without_being_asked()
    {
        using MemoryStream gzipped = new();
        await using (GZipStream gzip = new(gzipped, CompressionLevel.Optimal, leaveOpen: true))
        {
            await gzip.WriteAsync(Encoding.UTF8.GetBytes("Precio del litio: 10 USD/kg."));
        }

        byte[] body = gzipped.ToArray();
        byte[] head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Encoding: gzip\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        SocketsHttpHandler handler = WebFetcher.CreateHandler();
        Assert.Equal(DecompressionMethods.All, handler.AutomaticDecompression);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.NotNull(handler.ConnectCallback);
        handler.ConnectCallback = (_, _) => ValueTask.FromResult<Stream>(new CannedConnection([.. head, .. body]));
        WebFetcher fetcher = new(handler);

        string page = await fetcher.FetchAsync("http://93.184.216.34/precio", CancellationToken.None);

        Assert.Contains("Precio del litio: 10 USD/kg.", page, StringComparison.Ordinal);
    }
}
