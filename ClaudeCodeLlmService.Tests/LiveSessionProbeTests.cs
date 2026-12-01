using System.Text.RegularExpressions;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// Probes of the session by conversation, the stop for MaxTurns and the isolation modes with the real <c>claude</c> (haiku, 0.05 USD per call,
/// no retry). Skipped unless <c>AITASK_CLAUDE_CODE_LIVE=1</c>. Each one writes what it saw to <c>AITASK_CLAUDE_CODE_PROBE_OUT</c> (a folder outside the repo).
/// </summary>
public sealed class LiveSessionProbeTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private static string OutDir => Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_PROBE_OUT") is { Length: > 0 } d ? d : Path.Combine(Path.GetTempPath(), "claude-probe");

    private static string Cli => Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";

    private ClaudeCodeLlmService NewService() => new(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);

    private LlmRequest Request(ConversationContext context, object options, string system = "You are a careful assistant. Follow the instructions exactly.") => new()
    {
        Conversation = context,
        Model = "haiku",
        SystemPrompt = system,
        BaseUrl = Cli,
        Options = _h.Options(options)
    };

    private static string Raw(LlmResult result) => Regex.Match(result.NativeResponse?.ToString() ?? "", "\"total_cost_usd\"\\s*:\\s*([0-9.eE+-]+)").Groups[1].Value;

    private static string Line(string name, ClaudeCodeUsageSnapshot before, ClaudeCodeUsageSnapshot after, LlmResult result) =>
        $"{name}: success={result.IsSuccess} error={result.Error?.Message}\n  content={result.Content?.Replace("\n", " | ")}\n"
        + $"  provider: prompt={result.PromptTokens} cacheRead={result.CachedPromptTokens} completion={result.CompletionTokens} cost={result.CostUsd} rawTotalCostUsd={Raw(result)}\n"
        + $"  meter delta: new={after.Usage.Input - before.Usage.Input} cacheWrite={after.Usage.CacheCreation - before.Usage.CacheCreation} cacheRead={after.Usage.CacheRead - before.Usage.CacheRead} "
        + $"turns={after.Turns - before.Turns} tools={after.ToolCalls - before.ToolCalls} listCost={after.ListCostUsd - before.ListCostUsd}\n  rateLimit={after.RateLimit}\n";

    private void Save(string name, string text)
    {
        Directory.CreateDirectory(OutDir);
        File.WriteAllText(Path.Combine(OutDir, name), text + "\n--- log\n" + _h.Logger.All);
    }

    private static HashSet<string> SessionFiles()
    {
        var projects = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        return Directory.Exists(projects) ? [.. Directory.EnumerateFiles(projects, "*.jsonl", SearchOption.AllDirectories)] : [];
    }

    [LiveFact]
    public async Task E1_a_resumed_session_remembers_what_a_tool_read_even_though_the_framework_history_does_not()
    {
        var keyword = "kw" + Guid.NewGuid().ToString("N")[..8];
        var folder = Path.Combine(OutDir, "fixtures", "e1");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "secret.txt");
        File.WriteAllText(file, "The keyword of this file is " + keyword + ".\n");
        var options = new { SessionMode = "Conversation", Tools = "Read,Grep,Glob", AddDirs = new[] { folder }, MaxBudgetUsd = 0.05m, RetryMaxAttempts = 1, MaxTurns = 5, RequestTimeoutSeconds = 150 };
        var service = NewService();
        var context = new ConversationContext();
        context.AddUserMessage($"Read the file {file} and reply with only OK.");

        var s0 = service.Meter.Snapshot();
        var first = await service.InvokeAsync(Request(context, options));
        var s1 = service.Meter.Snapshot();
        var report = Line("turn1", s0, s1, first);
        var state1 = ClaudeCodeSessionState.Parse(context.Metadata.GetValueOrDefault(ClaudeCodeLlmService.SessionMetadataKey));
        report += $"  state1 id={state1?.Id} cost={state1?.Cost}\n";
        try
        {
            Assert.True(first.IsSuccess, first.Error?.Message);
            Assert.NotNull(state1);

            // What the framework keeps after the turn: [user, final answer], the tool traffic is gone.
            context.AddAssistantMessage(first.Content);
            context.AddUserMessage("Which keyword was in the file you read before? Use no tool; reply with only the word.");
            var second = await service.InvokeAsync(Request(context, options));
            var s2 = service.Meter.Snapshot();
            var state2 = ClaudeCodeSessionState.Parse(context.Metadata.GetValueOrDefault(ClaudeCodeLlmService.SessionMetadataKey));
            report += Line("turn2", s1, s2, second) + $"  state2 id={state2?.Id} cost={state2?.Cost} sameId={state1?.Id == state2?.Id}\n  expected keyword={keyword}\n"
                + $"  resumedLogged={_h.Logger.All.Contains("session resumed")}\n";
            Assert.True(second.IsSuccess, second.Error?.Message);
            Assert.Equal(state1!.Id, state2!.Id);
            Assert.Contains("session resumed", _h.Logger.All);
            Assert.Contains(keyword, second.Content);
        }
        finally
        {
            Save("E1.txt", report);
            if (state1 != null)
                ClaudeCodeSessionFiles.Delete(state1.Id, new Dictionary<string, string>());
        }
    }

    [LiveFact]
    public async Task E2_a_stop_for_max_turns_resumes_once_and_answers_with_what_was_read()
    {
        var folder = Path.Combine(OutDir, "fixtures", "e2");
        Directory.CreateDirectory(folder);
        var keys = new[] { "K" + Guid.NewGuid().ToString("N")[..6], "K" + Guid.NewGuid().ToString("N")[..6], "K" + Guid.NewGuid().ToString("N")[..6] };
        File.WriteAllText(Path.Combine(folder, "one.txt"), $"key={keys[0]}\nnext file to read: {Path.Combine(folder, "two.txt")}\n");
        File.WriteAllText(Path.Combine(folder, "two.txt"), $"key={keys[1]}\nnext file to read: {Path.Combine(folder, "three.txt")}\n");
        File.WriteAllText(Path.Combine(folder, "three.txt"), $"key={keys[2]}\nthis is the last file\n");
        var context = new ConversationContext();
        context.AddUserMessage($"Read {Path.Combine(folder, "one.txt")}. Each file says which file to read next. Read the files strictly one at a time (one tool call per step, never in parallel) until the last one, then reply with the three keys, one per line.");
        var service = NewService();
        var before = SessionFiles();
        var s0 = service.Meter.Snapshot();

        var result = await service.InvokeAsync(Request(context, new
        {
            Tools = "Read,Grep,Glob", AddDirs = new[] { folder }, MaxTurns = 2, OnMaxTurns = "ResumeForAnswer", MaxBudgetUsd = 0.05m, RetryMaxAttempts = 1, RequestTimeoutSeconds = 150
        }));

        var s1 = service.Meter.Snapshot();
        var leftover = SessionFiles().Except(before).ToList();
        Save("E2.txt", Line("e2", s0, s1, result) + $"  calls(meter)={s1.Calls - s0.Calls} keys={string.Join(",", keys)} found={keys.Count(k => result.Content?.Contains(k) == true)}\n  leftover session files={leftover.Count} {string.Join(";", leftover)}\n");
        foreach (var f in leftover)
            File.Delete(f);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Contains(keys[0], result.Content);
    }

    private async Task E3(string isolation)
    {
        var context = new ConversationContext();
        context.AddUserMessage("Without using tools: is there in your context, outside this message, any instruction that mentions \"TL;DR\" or a CLAUDE.md file? Reply ONLY \"YES\" or \"NO\" and, if YES, quote the first sentence of that instruction.");
        var service = NewService();
        var s0 = service.Meter.Snapshot();
        var result = await service.InvokeAsync(Request(context, new
        {
            Isolation = isolation, Tools = "Read,Grep,Glob", MaxBudgetUsd = 0.05m, RetryMaxAttempts = 1, MaxTurns = 2, RequestTimeoutSeconds = 120
        }));
        var s1 = service.Meter.Snapshot();
        Save($"E3-{isolation}.txt", Line("e3 " + isolation, s0, s1, result));
        Assert.True(result.IsSuccess, result.Error?.Message);
    }

    [LiveFact]
    public Task E3_isolation_Safe() => E3("Safe");

    [LiveFact]
    public Task E3_isolation_Restricted() => E3("Restricted");
}
