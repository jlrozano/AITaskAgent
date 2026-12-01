using System.Net;

namespace WorkflowDesignerWeb.Tests;

/// <summary>SSE replay: <c>after</c> and <c>Last-Event-ID</c>, and a client that drops mid-run and reconnects.</summary>
public sealed class SseReplayTests : IClassFixture<WebTestFactory>
{
    private readonly HttpClient _client;

    public SseReplayTests(WebTestFactory factory) => _client = factory.CreateClient();

    private Task<string> HelloAsync() => Pkg.OpenAsync(_client, "hello-script");

    [Fact]
    public async Task After_and_Last_Event_ID_replay_only_what_comes_later()
    {
        var runId = await Http.StartRunAsync(_client, Samples.HelloRunBody(await HelloAsync()));
        await Http.WaitRunAsync(_client, runId);

        var all = await Sse.ReadAllAsync(_client, runId);
        Assert.True(all.Count > 4);

        var byQuery = await Sse.ReadAllAsync(_client, runId, "?after=3");
        Assert.Equal(all.Skip(3).Select(e => e.Seq), byQuery.Select(e => e.Seq));

        var byHeader = await Sse.ReadAllAsync(_client, runId, lastEventId: "3");
        Assert.Equal(byQuery.Select(e => e.Seq), byHeader.Select(e => e.Seq));

        // `after` wins over the header.
        var both = await Sse.ReadAllAsync(_client, runId, "?after=5", lastEventId: "1");
        Assert.Equal(all.Skip(5).Select(e => e.Seq), both.Select(e => e.Seq));

        var pastTheEnd = await Sse.ReadAllAsync(_client, runId, $"?after={all[^1].Seq}");
        Assert.Empty(pastTheEnd);
    }

    [Theory]
    [InlineData("?after=abc")]
    [InlineData("?after=-1")]
    public async Task A_bad_after_is_400(string query)
    {
        var runId = await Http.StartRunAsync(_client, Samples.HelloRunBody(await HelloAsync()));
        await Http.WaitRunAsync(_client, runId);

        using var response = await Sse.OpenAsync(_client, runId, query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Connect_cut_and_reconnect_with_after_gives_every_event_once_in_order()
    {
        var runId = await Http.StartRunAsync(_client, Samples.SlowDocumentRun(await HelloAsync()));

        // First connection: read until the slow step has started, then cut it while the run goes on.
        List<SseMessage> first;
        using (var response = await Sse.OpenAsync(_client, runId))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.StartsWith("text/event-stream", response.Content.Headers.ContentType!.MediaType);
            first = await Sse.ReadAsync(await response.Content.ReadAsStreamAsync(),
                m => m.Type == "step.started" && m.Data["stepId"]!.GetValue<string>() == "wait");
        }

        Assert.NotEmpty(first);
        Assert.NotEqual("run.completed", first[^1].Type);
        var lastSeen = first[^1].Seq;
        Assert.Equal("run.started", first[0].Type);

        // Second connection resumes from the last seq seen and runs to the end of the run.
        var second = await Sse.ReadAllAsync(_client, runId, $"?after={lastSeen}");
        Assert.NotEmpty(second);
        Assert.Equal(lastSeen + 1, second[0].Seq);
        Assert.Equal("run.completed", second[^1].Type);

        var merged = first.Concat(second).ToList();
        Assert.Equal(Enumerable.Range(1, merged.Count).Select(i => (long)i), merged.Select(e => e.Seq));

        // The same stream read from scratch is identical to the two halves together.
        var whole = await Sse.ReadAllAsync(_client, runId);
        Assert.Equal(whole.Select(e => (e.Seq, e.Type)), merged.Select(e => (e.Seq, e.Type)));
    }

    [Fact]
    public async Task A_live_subscriber_receives_the_events_that_arrive_after_connecting()
    {
        var runId = await Http.StartRunAsync(_client, Samples.SlowDocumentRun(await HelloAsync()));

        using var response = await Sse.OpenAsync(_client, runId, "?after=0");
        var events = await Sse.ReadAsync(await response.Content.ReadAsStreamAsync());

        Assert.Equal("run.started", events[0].Type);
        Assert.Equal("run.completed", events[^1].Type);
        Assert.Equal(3, events.Count(e => e.Type == "step.completed"));
    }
}
