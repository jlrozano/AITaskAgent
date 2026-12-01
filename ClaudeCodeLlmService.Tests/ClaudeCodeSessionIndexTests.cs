using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>The index of the sessions the provider creates, the retention sweep and the host's way to forget one.</summary>
public sealed class ClaudeCodeSessionIndexTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private string Config => Path.Combine(_h.Dir, "claude-config");

    private string TempFolder => Path.Combine(_h.Dir, "tmp");

    private string SessionFile(string id)
    {
        var folder = Path.Combine(Config, "projects", "p");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, id + ".jsonl");
        File.WriteAllText(file, "{}");
        return file;
    }

    [Fact]
    public void The_sweep_deletes_an_expired_indexed_session_keeps_a_recent_one_and_never_touches_one_that_is_not_indexed()
    {
        var now = new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
        var clock = now;
        var index = new ClaudeCodeSessionIndex(TempFolder, now: () => clock);
        var (old, recent, foreign) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        var (oldFile, recentFile, foreignFile) = (SessionFile(old), SessionFile(recent), SessionFile(foreign));

        clock = now.AddDays(-10);
        index.Touch(old, Config);
        clock = now.AddDays(-1);
        index.Touch(recent, Config);
        clock = now;

        index.SweepIfDue(TimeSpan.FromHours(168), new Dictionary<string, string>());

        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(recentFile));
        Assert.True(File.Exists(foreignFile));
        Assert.Equal([recent], index.Read().Select(s => s.Id));
    }

    [Fact]
    public void A_corrupt_index_is_an_empty_one_and_is_rewritten_by_the_next_record()
    {
        Directory.CreateDirectory(TempFolder);
        File.WriteAllText(Path.Combine(TempFolder, ClaudeCodeSessionIndex.FileName), "{ not json");
        var logger = new ListLogger();
        var index = new ClaudeCodeSessionIndex(TempFolder, logger);

        Assert.Empty(index.Read());
        index.Touch(Guid.NewGuid().ToString(), null);

        Assert.Single(index.Read());
        Assert.Contains("not readable", logger.All);
    }

    [Fact]
    public async Task A_failed_call_still_indexes_its_new_session_so_the_sweep_can_delete_the_file_it_may_have_left()
    {
        var context = new ConversationContext();
        context.AddUserMessage("hola");
        var result = await _h.Service.InvokeAsync(new LlmRequest
        {
            Conversation = context,
            Model = "sonnet",
            SystemPrompt = "[[fake:auth]]",
            BaseUrl = Harness.FakeExe,
            Options = _h.Options(new { SessionMode = "Conversation", Env = new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = Config } })
        });

        Assert.False(result.IsSuccess);
        Assert.False(context.Metadata.ContainsKey(ClaudeCodeLlmService.SessionMetadataKey));
        Assert.Single(new ClaudeCodeSessionIndex(TempFolder).Read());
    }

    [Fact]
    public async Task Forget_deletes_the_session_file_the_index_entry_and_the_metadata_key()
    {
        var context = new ConversationContext();
        context.AddUserMessage("hola");
        var result = await _h.Service.InvokeAsync(new LlmRequest
        {
            Conversation = context,
            Model = "sonnet",
            SystemPrompt = "[[fake:session]]",
            BaseUrl = Harness.FakeExe,
            Options = _h.Options(new { SessionMode = "Conversation", Env = new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = Config } })
        });
        Assert.True(result.IsSuccess, result.Error?.Message);
        var id = ClaudeCodeSessionState.Parse(context.Metadata[ClaudeCodeLlmService.SessionMetadataKey])!.Id;
        var file = SessionFile(id); // the fake may not save one: make sure there is a file to delete
        var index = new ClaudeCodeSessionIndex(TempFolder);
        Assert.Equal([id], index.Read().Select(s => s.Id));

        Assert.True(ClaudeCodeSessions.Forget(context, TempFolder));

        Assert.False(File.Exists(file));
        Assert.Empty(index.Read());
        Assert.False(context.Metadata.ContainsKey(ClaudeCodeLlmService.SessionMetadataKey));
        Assert.False(ClaudeCodeSessions.Forget(context, TempFolder)); // no state: no effect
    }
}
