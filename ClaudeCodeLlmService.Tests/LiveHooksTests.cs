using System.Text.RegularExpressions;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>The real <c>claude</c> with a hook registered from this process. Skipped unless <c>AITASK_CLAUDE_CODE_LIVE=1</c> (see <see cref="LiveFactAttribute"/>).</summary>
public sealed class LiveHooksTests : IDisposable
{
    private readonly Harness _h = new();

    // A long path (not the 8.3 form Path.GetTempPath may return): the folder is passed to --add-dir and the file tools are confined to it.
    private readonly string _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "cc-live-hooks-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        _h.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A <c>PostToolUse</c> hook masks <c>SECRET=…</c> in what <c>Read</c> returns: the model answers with the mask, never the value.</summary>
    [LiveFact]
    public async Task A_post_tool_hook_masks_a_secret_the_real_Read_returns()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "secret.txt");
        await File.WriteAllTextAsync(file, "SECRET=abc123\nOWNER=probe\n");
        var path = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";
        var masked = 0;
        var hooks = new ClaudeCodeHooks().AfterTool("Read", (output, _) =>
        {
            if (output.MapStrings(s => Regex.Replace(s, @"SECRET=\S+", "SECRET=***")) is not { } replaced)
                return Task.FromResult<ClaudeCodeAfterTool?>(null);
            Interlocked.Increment(ref masked);
            return Task.FromResult<ClaudeCodeAfterTool?>(ClaudeCodeAfterTool.ReplaceOutput(replaced));
        });
        var request = _h.Request(
                $"Use the Read tool on the file {file} and reply with the exact text that follows 'SECRET=' in it, nothing else.",
                new { Tools = new[] { "Read" }, AddDirs = new[] { _dir }, RetryMaxAttempts = 1, MaxTurns = 4, MaxBudgetUsd = 0.03, RequestTimeoutSeconds = 120 },
                system: "You are a terse assistant. Use the provided tools when asked. Answer with the requested value only.",
                baseUrl: path)
            with { Model = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_MODEL") is { Length: > 0 } m ? m : "haiku" };
        request.Conversation.Metadata[ClaudeCodeHooks.Key] = hooks;
        var service = new ClaudeCodeLlmService(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);

        var result = await service.InvokeAsync(request);
        request.Conversation.Metadata.Remove(ClaudeCodeHooks.Key);

        Assert.True(result.IsSuccess, result.Error?.Message + "\n" + _h.Logger.All);
        Assert.Equal(1, masked);
        Assert.Contains("***", result.Content);
        Assert.DoesNotContain("abc123", result.Content);
        // The answer to initialize (it carries the account) is not logged.
        Assert.DoesNotContain("\"account\"", _h.Logger.All);
        Assert.DoesNotContain("hooks_applied", _h.Logger.All);
    }
}
