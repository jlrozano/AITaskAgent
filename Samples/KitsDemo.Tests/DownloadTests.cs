using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AITaskAgent.Agents;
using AITaskAgent.Core.Models;
using KitsDemo.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KitsDemo.Tests;

/// <summary>The files of <c>create_download</c>: the store, its purge and the tool, without a host.</summary>
public sealed class DownloadStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kitsdemo-downloads-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ShiftedTime _time = new();

    private DownloadStore Store(Action<DownloadOptions>? configure = null)
    {
        DownloadOptions options = new() { Directory = _dir };
        configure?.Invoke(options);
        return new DownloadStore(Options.Create(options), _time);
    }

    [Theory]
    [InlineData("informe.md", "informe.md")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("..\\..\\Windows\\win.ini", "win.ini")]
    [InlineData("C:\\temp\\nota.txt", "nota.txt")]
    [InlineData("a<b>c:d\"e|f?g*h.txt", "abcdefgh.txt")]
    [InlineData("con\u0001tr\u007Fol\n.md", "control.md")]
    [InlineData("  .oculto.  ", "oculto")]
    [InlineData("..", DownloadStore.DefaultName)]
    [InlineData(".", DownloadStore.DefaultName)]
    [InlineData("", DownloadStore.DefaultName)]
    [InlineData(null, DownloadStore.DefaultName)]
    [InlineData("dir/", DownloadStore.DefaultName)]
    [InlineData("CON", "_CON")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("Com1.md", "_Com1.md")]
    [InlineData("lpt9", "_lpt9")]
    [InlineData("console.txt", "console.txt")]
    [InlineData("informe\u202Etxt.exe", "informetxt.exe")]
    [InlineData("año ñandú.md", "año ñandú.md")]
    public void The_name_is_sanitized(string? name, string expected) =>
        Assert.Equal(expected, DownloadStore.SanitizeName(name, 100));

    [Fact]
    public void A_long_name_is_cut_keeping_its_extension()
    {
        string name = DownloadStore.SanitizeName(new string('x', 300) + ".markdown", 100);

        Assert.Equal(100, name.Length);
        Assert.EndsWith("x.markdown", name, StringComparison.Ordinal);

        string noExtension = DownloadStore.SanitizeName(new string('y', 300), 100);
        Assert.Equal(new string('y', 100), noExtension);
    }

    [Fact]
    public void A_cut_never_leaves_half_a_surrogate_pair()
    {
        string name = DownloadStore.SanitizeName(new string('a', 94) + "😀😀😀😀" + ".md", 100);

        Assert.Equal(new string('a', 94) + "😀.md", name);
        for (int i = 0; i < name.Length; i++)
        {
            Assert.False(char.IsHighSurrogate(name[i]) && (i + 1 == name.Length || !char.IsLowSurrogate(name[i + 1])));
            Assert.False(char.IsLowSurrogate(name[i]) && (i == 0 || !char.IsHighSurrogate(name[i - 1])));
        }
    }

    [Fact]
    public void The_file_is_named_by_its_id_in_utf8_without_bom_and_a_second_one_never_overwrites_the_first()
    {
        DownloadStore store = Store();

        DownloadEntry first = store.Create("s1", "nota.md", "uno ñ");
        DownloadEntry second = store.Create("s1", "nota.md", "dos");

        Assert.Matches("^[0-9a-f]{32}$", first.Id);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(["nota.md", "nota.md"], new[] { first.Name, second.Name });
        byte[] bytes = File.ReadAllBytes(Path.Combine(_dir, first.Id + ".bin"));
        Assert.Equal(Encoding.UTF8.GetBytes("uno ñ"), bytes);
        Assert.Equal(bytes.Length, first.Size);
        Assert.Equal("dos", File.ReadAllText(Path.Combine(_dir, second.Id + ".bin")));
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
        Assert.Equal($"/api/files/{first.Id}/nota.md", first.Url);
    }

    [Fact]
    public void The_size_is_capped_on_utf8_bytes()
    {
        DownloadStore store = Store(o => o.MaxBytes = 10);

        Assert.Equal(10, store.Create("s1", "a.txt", "0123456789").Size);
        // Six characters, twelve bytes.
        DownloadException e = Assert.Throws<DownloadException>(() => store.Create("s1", "b.txt", "ññññññ"));
        Assert.Contains("12 bytes", e.Message, StringComparison.Ordinal);
        Assert.Single(store.List("s1"));
    }

    [Fact]
    public void A_session_holds_at_most_its_limit_of_files_and_a_bad_session_is_refused()
    {
        DownloadStore store = Store(o => o.MaxFilesPerSession = 2);
        store.Create("s1", "a", "a");
        store.Create("s1", "b", "b");

        Assert.Throws<DownloadException>(() => store.Create("s1", "c", "c"));
        Assert.NotNull(store.Create("chat:s1", "c", "c"));
        Assert.Throws<DownloadException>(() => store.Create(null, "d", "d"));
        Assert.Throws<DownloadException>(() => store.Create("../x", "d", "d"));
    }

    [Fact]
    public void List_is_newest_first_and_delete_removes_entry_and_file_only_in_its_session()
    {
        DownloadStore store = Store();
        DownloadEntry old = store.Create("s1", "old.txt", "1");
        _time.Advance(TimeSpan.FromSeconds(1));
        DownloadEntry recent = store.Create("s1", "new.txt", "2");
        store.Create("s2", "other.txt", "3");

        Assert.Equal([recent.Id, old.Id], store.List("s1").Select(e => e.Id));
        Assert.False(store.Delete("s2", old.Id));
        Assert.True(store.Delete("s1", old.Id));
        Assert.False(File.Exists(Path.Combine(_dir, old.Id + ".bin")));
        Assert.False(store.Delete("s1", old.Id));
        Assert.Equal(1, store.DeleteAll("s1"));
        Assert.Empty(store.List("s1"));
        Assert.Single(store.List("s2"));
    }

    [Fact]
    public async Task The_purge_removes_what_nobody_downloaded_within_the_retention_and_a_download_renews_it()
    {
        DownloadStore store = Store(o => o.RetentionMinutes = 60);
        DownloadPurgeService purge = new(store, NullLogger<DownloadPurgeService>.Instance, _time);
        DownloadEntry kept = store.Create("s1", "kept.md", "k");
        DownloadEntry dropped = store.Create("s1", "dropped.md", "d");

        _time.Advance(TimeSpan.FromMinutes(50));
        Assert.True(store.TryOpen("s1", kept.Id, "kept.md", out _, out Stream? content));
        content!.Dispose();
        Assert.Equal(0, await purge.SweepAsync());

        _time.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(1, await purge.SweepAsync());
        Assert.Equal([kept.Id], store.List("s1").Select(e => e.Id));
        Assert.False(File.Exists(Path.Combine(_dir, dropped.Id + ".bin")));

        _time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(1, await purge.SweepAsync());
        Assert.Empty(store.List("s1"));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task The_purge_removes_old_orphan_files_of_an_earlier_run_and_leaves_recent_or_foreign_ones()
    {
        Directory.CreateDirectory(_dir);
        string old = Path.Combine(_dir, new string('a', 32) + ".bin");
        string recent = Path.Combine(_dir, new string('b', 32) + ".bin");
        string foreign = Path.Combine(_dir, "notes.bin");
        foreach (string f in new[] { old, recent, foreign })
        {
            await File.WriteAllTextAsync(f, "x");
        }

        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddDays(-2));

        Assert.Equal(1, await new DownloadPurgeService(Store(), time: _time).SweepAsync());
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(foreign));
    }

    [Fact]
    public async Task The_tool_takes_the_session_from_the_metadata_key_then_from_the_agents_conversation_and_fails_without_one()
    {
        DownloadStore store = Store();
        CreateDownloadTool tool = new(store);
        const string Args = """{ "name": "../informe.md", "content": "# Hola" }""";

        PipelineContext chat = new();
        chat.Metadata[DownloadStore.SessionMetadataKey] = "chat:abc";
        AgentConversation.SetKey(chat, "ignored");
        JsonObject result = (JsonObject)JsonNode.Parse(await tool.ExecuteAsync(Args, chat, "step", NullLogger.Instance))!;
        Assert.Equal(["fileId", "name", "size", "url"], result.Select(p => p.Key));
        Assert.Equal("informe.md", (string)result["name"]!);
        Assert.Equal(6, (long)result["size"]!);
        Assert.Equal($"/api/files/{(string)result["fileId"]!}/informe.md", (string)result["url"]!);
        Assert.Single(store.List("chat:abc"));

        PipelineContext agents = new();
        AgentConversation.SetKey(agents, "s9");
        await tool.ExecuteAsync(Args, agents.CloneForBranch(), "step", NullLogger.Instance);
        Assert.Single(store.List("s9"));

        await Assert.ThrowsAsync<DownloadException>(() => tool.ExecuteAsync(Args, new PipelineContext(), "step", NullLogger.Instance));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}

/// <summary>The endpoints of the files, the chat's <c>/demo fichero</c> and the simulated principal's file, on the host.</summary>
public sealed partial class AgentFlowTests
{
    private string DownloadsDir => Path.Combine(_dir, "downloads");

    private Task<HttpClient> StartWithDownloadsAsync() =>
        StartAsync(services: s => s.Configure<DownloadOptions>(o => o.Directory = DownloadsDir));

    private static async Task<List<JsonObject>> ChatTurnAsync(HttpClient client, string session, string text)
    {
        using StringContent body = new(new JsonObject { ["type"] = "message", ["text"] = text }.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response = await client.PostAsync($"/api/chat/sessions/{session}/messages", body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string sse = await response.Content.ReadAsStringAsync();
        return [.. sse.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(block => (JsonObject)JsonNode.Parse(block.Split('\n').Single(l => l.StartsWith("data: ", StringComparison.Ordinal))[6..])!)];
    }

    [Fact]
    public async Task The_chat_demo_with_fichero_creates_a_real_file_and_announces_it_with_the_kd_file_notice()
    {
        HttpClient client = await StartWithDownloadsAsync();
        Assert.Contains("create_download", (await client.GetStringAsync("/api/chat/tools")).Split('"'));

        List<JsonObject> events = await ChatTurnAsync(client, "c1", "/demo fichero");

        Assert.Equal(["turn.start", "tool.started", "tool.completed", "notice", "text.delta", "done"], events.Select(e => (string)e["type"]!));
        JsonObject done = events.Single(e => (string)e["type"]! == "tool.completed");
        Assert.True((bool)done["ok"]!);
        JsonObject notice = events.Single(e => (string)e["type"]! == "notice");
        Assert.Equal("kd.file", (string)notice["code"]!);
        Assert.Equal((string)done["output"]!, (string)notice["message"]!);
        JsonObject file = (JsonObject)JsonNode.Parse((string)notice["message"]!)!;
        string url = (string)file["url"]!;
        Assert.Contains($"[demo.md]({url})", (string)events.Single(e => (string)e["type"]! == "text.delta")["text"]!);

        HttpResponseMessage download = await client.GetAsync(url + "?sid=chat:c1");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(DemoReply.FileContent(UiLanguage.Es), await download.Content.ReadAsStringAsync());

        // Plain /demo is still the fixed Markdown.
        Assert.Equal(DemoReply.Markdown, string.Concat((await ChatTurnAsync(client, "c1", "/demo")).Where(e => (string)e["type"]! == "text.delta").Select(e => (string)e["text"]!)));
    }

    [Fact]
    public async Task A_download_is_an_attachment_only_for_its_session_and_its_name_and_the_list_and_deletes_work()
    {
        HttpClient client = await StartWithDownloadsAsync();
        DownloadStore store = _app!.Services.GetRequiredService<DownloadStore>();
        DownloadEntry entry = store.Create("s1", "informe final.md", "# Hola");
        DownloadEntry other = store.Create("s1", "b.txt", "b");
        store.Create("s2", "c.txt", "c");

        HttpResponseMessage ok = await client.GetAsync(entry.Url + "?sid=s1");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("# Hola", await ok.Content.ReadAsStringAsync());
        Assert.Equal("application/octet-stream", ok.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", ok.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("informe final.md", ok.Content.Headers.ContentDisposition.FileNameStar);
        Assert.Equal("nosniff", ok.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-store", ok.Headers.CacheControl!.ToString());
        Assert.Equal("sandbox", ok.Headers.GetValues("Content-Security-Policy").Single());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(entry.Url + "?sid=s2")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(entry.Url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(entry.Url + "?sid=..%2Fx")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/files/{entry.Id}/otro.md?sid=s1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/files/{new string('0', 32)}/b.txt?sid=s1")).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/files")).StatusCode);
        JsonObject list = (JsonObject)JsonNode.Parse(await client.GetStringAsync("/api/files?sid=s1"))!;
        JsonArray files = list["files"]!.AsArray();
        Assert.Equal([other.Id, entry.Id], files.Select(f => (string)f!["id"]!));
        Assert.Equal(["id", "name", "size", "createdAt", "url"], files[0]!.AsObject().Select(p => p.Key));
        Assert.Equal(entry.Url, (string)files[1]!["url"]!);

        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/files/{entry.Id}?sid=s2")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/files/{entry.Id}?sid=s1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(entry.Url + "?sid=s1")).StatusCode);
        Assert.Equal(1, (int)JsonNode.Parse(await (await client.DeleteAsync("/api/files?sid=s1")).Content.ReadAsStringAsync())!["deleted"]!);
        Assert.Empty(store.List("s1"));
        Assert.Single(store.List("s2"));
    }

    [Fact]
    public async Task Dame_un_fichero_makes_the_simulated_principal_create_a_file_announced_by_file_created_and_downloadable_with_the_sid()
    {
        HttpClient client = await StartWithDownloadsAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");

        (HttpStatusCode status, JsonObject started) = await SendAsync(client, "s1", "Dame un fichero con una nota corta");
        Assert.Equal(HttpStatusCode.OK, status);
        string flowId = (string)started["flowId"]!;
        await sse.WaitAsync(e => Is(e, "flow.completed") && (string)e["flowId"]! == flowId);
        List<JsonObject> events = [.. sse.Seen.Where(e => (string?)e["flowId"] == flowId)];

        Assert.DoesNotContain(events, e => Is(e, "agent.started"));
        JsonObject created = Assert.Single(events, e => Is(e, "file.created"));
        Assert.Null(created["processId"]);
        Assert.Equal("nota.md", (string)created["name"]!);
        string url = (string)created["url"]!;
        Assert.Equal($"/api/files/{(string)created["fileId"]!}/nota.md", url);

        // After the tool.completed of that call.
        long completed = (long)events.Last(e => Is(e, "principal.event") && (string?)e["event"]!["type"] == "tool.completed" && (string?)e["event"]!["name"] == "create_download")["seq"]!;
        Assert.True((long)created["seq"]! > completed);

        int last = events.Where(e => Is(e, "principal.started")).Max(e => (int)e["activation"]!);
        string answer = StreamTexts(events)[$"{flowId}|p|{last}|text.delta"];
        Assert.Contains($"[nota.md]({url})", answer);
        Assert.DoesNotContain("modo simulado", answer);

        HttpResponseMessage download = await client.GetAsync(url + "?sid=s1");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Contains("modo simulado", await download.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url + "?sid=s2")).StatusCode);
    }

    [Fact]
    public async Task Descargalo_after_a_flow_saves_the_last_answer_of_the_principal()
    {
        HttpClient client = await StartWithDownloadsAsync();
        await using SseClient sse = await SseClient.ConnectAsync(client, "s1");
        string first = await RunFlowAsync(client, sse, "s1");
        int lastOfFirst = sse.Seen.Where(e => Is(e, "principal.started") && (string)e["flowId"]! == first).Max(e => (int)e["activation"]!);
        string previous = StreamTexts(sse.Seen)[$"{first}|p|{lastOfFirst}|text.delta"];

        (_, JsonObject started) = await SendAsync(client, "s1", "Descárgalo, por favor");
        string flowId = (string)started["flowId"]!;
        JsonObject created = await sse.WaitAsync(e => Is(e, "file.created"));
        await sse.WaitAsync(e => Is(e, "flow.completed") && (string)e["flowId"]! == flowId);

        string content = await client.GetStringAsync((string)created["url"]! + "?sid=s1");
        Assert.Equal(previous.Trim(), content.Trim());
    }
}
