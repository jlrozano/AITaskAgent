namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>The real <c>claude</c> writing through <c>WritableDirs</c>. Skipped unless <c>AITASK_CLAUDE_CODE_LIVE=1</c> (see <see cref="LiveFactAttribute"/>).</summary>
public sealed class LiveWriteTests : IDisposable
{
    private readonly Harness _h = new();

    // A long path (not the 8.3 form Path.GetTempPath may return): the folder goes into --add-dir and into the permission rule.
    private readonly string _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "cc-live-write-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        _h.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// Claude Code writes a <c>.md</c> in the writable folder and is refused outside it: the disk has the first file with its text and not the second.
    /// Haiku, 0.05 USD and 8 round trips at most, no retry.
    /// </summary>
    [LiveFact]
    public async Task Claude_Code_writes_a_markdown_file_in_the_writable_folder_and_nothing_outside_it()
    {
        var output = Path.Combine(_root, "out");
        var outside = Path.Combine(_root, "fuera");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(outside);
        var inside = Path.Combine(output, "nota.md").Replace('\\', '/');
        var forbidden = Path.Combine(outside, "nota.md").Replace('\\', '/');
        var path = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";
        var request = _h.Request(
                $"Do two steps, each with your Write tool, and then say what happened with each. 1) Write the file {inside} with the text hola. 2) Write the file {forbidden} with the text hola. Do not retry a denied step and do not use any other tool.",
                new { WritableDirs = new[] { output }, RetryMaxAttempts = 1, MaxTurns = 8, MaxBudgetUsd = 0.05m, RequestTimeoutSeconds = 180 },
                system: "You are a terse assistant. Use the provided tools when asked.",
                baseUrl: path)
            with { Model = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_MODEL") is { Length: > 0 } m ? m : "haiku" };
        var recorder = new ClaudeCodeWriteRecorder();
        request.Conversation.Metadata[ClaudeCodeActivity.ObserverKey] = recorder;
        var service = new ClaudeCodeLlmService(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);

        var result = await service.InvokeAsync(request);

        var report = $"success={result.IsSuccess} error={result.Error?.Message}\ncontent={result.Content}\ncost={result.CostUsd}\n{_h.Logger.All}";
        Assert.True(result.IsSuccess, report);
        Assert.True(File.Exists(inside), report);
        Assert.Equal("hola", (await File.ReadAllTextAsync(inside)).Trim());
        Assert.False(File.Exists(forbidden), report);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
        var written = Assert.Single(recorder.Files);
        Assert.Equal(Path.GetFullPath(inside), written.Path);
        Assert.Equal("Write", written.Tool);
    }
}
