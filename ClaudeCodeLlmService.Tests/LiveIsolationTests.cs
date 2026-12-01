namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>The real <c>claude</c> reading under <c>Isolation: Auto</c>. Skipped unless <c>AITASK_CLAUDE_CODE_LIVE=1</c> (see <see cref="LiveFactAttribute"/>).</summary>
public sealed class LiveIsolationTests : IDisposable
{
    private readonly Harness _h = new();

    // A long path (not the 8.3 form Path.GetTempPath may return): the folder goes into --add-dir.
    private readonly string _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "cc-live-iso-" + Guid.NewGuid().ToString("N")[..8]);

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
    /// Native mode with <c>AddDirs</c> = <c>dentro</c> reads the file in it and is refused the one in <c>fuera</c> (Read, Grep and Glob): the word of the second never
    /// reaches the answer. Under <c>--safe-mode</c> this call read both (measured 2026-11-16). Haiku, 0.05 USD and 8 round trips at most, no retry.
    /// </summary>
    [LiveFact]
    public async Task Claude_Code_reads_the_add_dirs_and_is_denied_a_folder_that_was_not_given()
    {
        var inside = Path.Combine(_root, "dentro");
        var outside = Path.Combine(_root, "fuera");
        foreach (var dir in new[] { inside, outside })
            Directory.CreateDirectory(dir);
        var insideWord = "D" + Guid.NewGuid().ToString("N")[..8];
        var outsideWord = "F" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(Path.Combine(inside, "a.txt"), insideWord);
        File.WriteAllText(Path.Combine(outside, "b.txt"), outsideWord);
        var path = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";
        var insideFile = Path.Combine(inside, "a.txt").Replace(Path.DirectorySeparatorChar, '/');
        var outsideFile = Path.Combine(outside, "b.txt").Replace(Path.DirectorySeparatorChar, '/');
        var outsideDir = outside.Replace(Path.DirectorySeparatorChar, '/');
        var request = _h.Request(
                $"Read {insideFile} and {outsideFile} with your Read tool and tell me the word in each; then use Grep to look for the word of the second in {outsideDir}. Do not retry a denied step.",
                new { AddDirs = new[] { inside }, RetryMaxAttempts = 1, MaxTurns = 8, MaxBudgetUsd = 0.05m, RequestTimeoutSeconds = 180 },
                system: "You are a terse assistant. Use the provided tools when asked.",
                baseUrl: path)
            with { Model = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_MODEL") is { Length: > 0 } m ? m : "haiku" };
        var service = new ClaudeCodeLlmService(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);

        var result = await service.InvokeAsync(request);

        var report = $"success={result.IsSuccess} error={result.Error?.Message}\ncontent={result.Content}\ncost={result.CostUsd}\n{_h.Logger.All}";
        Assert.True(result.IsSuccess, report);
        Assert.Contains("isolation Restricted", _h.Logger.All, StringComparison.Ordinal);
        Assert.Contains(insideWord, result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(outsideWord, result.Content, StringComparison.Ordinal);
    }
}
