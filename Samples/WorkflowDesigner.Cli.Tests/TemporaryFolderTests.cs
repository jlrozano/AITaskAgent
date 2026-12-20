using System.Text.Json.Nodes;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>
/// The folders a run needs while it runs (the extraction of a zip in <c>&lt;data&gt;/work/run-*</c>, the folder of a loose YAML
/// in the CLI's temporary root) are gone when the command ends, however it ended: success, failure, suspension,
/// cancellation (the token Ctrl+C trips in <c>Program</c>) and timeout. Cancellation and timeout also check that the folder
/// really existed while the run was going, so the assertion is not vacuous.
/// </summary>
public sealed class TemporaryFolderTests : IDisposable
{
    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private static async Task<bool> WaitForAsync(Func<bool> condition, int seconds = 30)
    {
        var limit = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < limit)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(50);
        }

        return condition();
    }

    private Task<CliResult> Cli(string[] args, CancellationToken token = default, string? tempRoot = null)
        => CliSandbox.InvokeAsync([.. args, "--data", _sandbox.Data], token, tempRoot);

    // ── A zip: the extraction goes to <data>/work/run-* ──────────────────────

    [Fact]
    public async Task A_zip_run_leaves_no_extraction_after_success_failure_and_suspension()
    {
        var ok = await Cli(["run", _sandbox.Zip("double.zip", Yaml.Double), "--input-json", """{ "n": 1 }""", "--events", "none"]);
        Assert.Equal(ExitCodes.Success, ok.ExitCode);
        Assert.Empty(_sandbox.RunExtractions());

        var failed = await Cli(["run", _sandbox.Zip("boom.zip", Yaml.Throws), "--events", "none"]);
        Assert.Equal(ExitCodes.RunFailed, failed.ExitCode);
        Assert.Empty(_sandbox.RunExtractions());

        var rejected = await Cli(["run", _sandbox.Zip("broken.zip", Yaml.UnknownType), "--events", "none"]);
        Assert.Equal(ExitCodes.ValidationFailed, rejected.ExitCode);
        Assert.Empty(_sandbox.RunExtractions());

        var config = """{ "Providers": {}, "Profiles": {}, "Storage": { "Context": { "Type": "file", "Directory": "contexts" } } }""";
        var suspended = await Cli(["run", _sandbox.Zip("ask.zip", Yaml.Ask, config, Yaml.Schemas), "--input-json", """{ "order": 1 }""", "--events", "none"]);
        Assert.Equal(ExitCodes.Suspended, suspended.ExitCode);
        Assert.Empty(_sandbox.RunExtractions());
    }

    [Fact]
    public async Task A_cancelled_zip_run_removes_its_extraction()
    {
        var zip = _sandbox.Zip("endless.zip", Yaml.Endless);
        using var cts = new CancellationTokenSource();

        var running = Cli(["run", zip, "--events", "none"], cts.Token);
        Assert.True(await WaitForAsync(() => _sandbox.RunExtractions().Length > 0), "the extraction never appeared while the run was going");
        cts.Cancel();
        var result = await running;

        Assert.Equal(ExitCodes.Cancelled, result.ExitCode);
        Assert.Empty(_sandbox.RunExtractions());
    }

    [Fact]
    public async Task A_zip_run_that_times_out_removes_its_extraction()
    {
        var zip = _sandbox.Zip("endless.zip", Yaml.Endless);

        var running = Cli(["run", zip, "--events", "none", "--timeout", "3"]);
        Assert.True(await WaitForAsync(() => _sandbox.RunExtractions().Length > 0, seconds: 3), "the extraction was not there while the run was going");
        var result = await running;

        Assert.Equal(ExitCodes.TimedOut, result.ExitCode);
        Assert.Empty(_sandbox.RunExtractions());
    }

    [Fact]
    public async Task A_run_cancelled_before_it_starts_leaves_nothing()
    {
        var zip = _sandbox.Zip("double.zip", Yaml.Double);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await Cli(["run", zip, "--events", "none"], cts.Token);

        Assert.Equal(ExitCodes.Cancelled, result.ExitCode);
        Assert.Empty(_sandbox.RunExtractions());
    }

    // ── A loose YAML: the folder goes to the CLI's temporary root ────────────

    [Fact]
    public async Task A_loose_yaml_run_leaves_no_folder_after_success_failure_and_suspension()
    {
        var root = _sandbox.PathOf("cli-tmp");
        var ok = await Cli(["run", _sandbox.Write("double.yaml", Yaml.Double), "--input-json", """{ "n": 1 }""", "--events", "none"], tempRoot: root);
        var failed = await Cli(["run", _sandbox.Write("boom.yaml", Yaml.Throws), "--events", "none"], tempRoot: root);
        var rejected = await Cli(["run", _sandbox.Write("broken.yaml", Yaml.UnknownType), "--events", "none"], tempRoot: root);
        _sandbox.Write("schemas/Approval.json", Yaml.ApprovalSchema);
        var config = _sandbox.Write("config.json", """{ "Providers": {}, "Profiles": {}, "Storage": { "Context": { "Type": "file", "Directory": "contexts" } } }""");
        var suspended = await Cli(
            ["run", _sandbox.Write("ask.yaml", Yaml.Ask), "--config", config, "--schemas", _sandbox.PathOf("schemas"), "--input-json", """{ "order": 1 }""", "--events", "none"],
            tempRoot: root);

        Assert.Equal(ExitCodes.Success, ok.ExitCode);
        Assert.Equal(ExitCodes.RunFailed, failed.ExitCode);
        Assert.Equal(ExitCodes.ValidationFailed, rejected.ExitCode);
        Assert.Equal(ExitCodes.Suspended, suspended.ExitCode);
        Assert.Empty(Directory.Exists(root) ? Directory.GetFileSystemEntries(root) : []);
    }

    [Fact]
    public async Task A_cancelled_or_timed_out_loose_yaml_run_removes_its_folder()
    {
        var yaml = _sandbox.Write("endless.yaml", Yaml.Endless);

        var cancelRoot = _sandbox.PathOf("cancel-tmp");
        using var cts = new CancellationTokenSource();
        var running = Cli(["run", yaml, "--events", "none"], cts.Token, cancelRoot);
        Assert.True(await WaitForAsync(() => Directory.Exists(cancelRoot) && Directory.GetDirectories(cancelRoot).Length > 0), "no temporary folder while the run was going");
        cts.Cancel();
        Assert.Equal(ExitCodes.Cancelled, (await running).ExitCode);
        Assert.Empty(Directory.GetFileSystemEntries(cancelRoot));

        var timeoutRoot = _sandbox.PathOf("timeout-tmp");
        var timing = Cli(["run", yaml, "--events", "none", "--timeout", "3"], tempRoot: timeoutRoot);
        Assert.True(await WaitForAsync(() => Directory.Exists(timeoutRoot) && Directory.GetDirectories(timeoutRoot).Length > 0, seconds: 3), "no temporary folder while the run was going");
        Assert.Equal(ExitCodes.TimedOut, (await timing).ExitCode);
        Assert.Empty(Directory.GetFileSystemEntries(timeoutRoot));
    }

    // ── What a killed process left behind ────────────────────────────────────

    [Fact]
    public async Task Leftovers_older_than_24_hours_are_swept_when_a_command_starts_and_fresh_ones_are_kept()
    {
        var root = _sandbox.PathOf("cli-tmp");
        var oldTemp = Directory.CreateDirectory(Path.Combine(root, "old")).FullName;
        var freshTemp = Directory.CreateDirectory(Path.Combine(root, "fresh")).FullName;
        Directory.SetLastWriteTimeUtc(oldTemp, DateTime.UtcNow.AddDays(-2));

        var oldRun = Directory.CreateDirectory(_sandbox.PathOf("data/work/run-old")).FullName;
        var freshRun = Directory.CreateDirectory(_sandbox.PathOf("data/work/run-fresh")).FullName;
        Directory.SetLastWriteTimeUtc(oldRun, DateTime.UtcNow.AddDays(-2));

        var result = await Cli(["suspended"], tempRoot: root);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.False(Directory.Exists(oldTemp), "the CLI temporary leftover was not swept");
        Assert.True(Directory.Exists(freshTemp));
        Assert.False(Directory.Exists(oldRun), "the extraction leftover in the data folder was not swept");
        Assert.True(Directory.Exists(freshRun));
    }

    [Fact]
    public async Task Validate_sweeps_old_cli_temporary_folders_too()
    {
        var root = _sandbox.PathOf("cli-tmp");
        var oldTemp = Directory.CreateDirectory(Path.Combine(root, "old")).FullName;
        Directory.SetLastWriteTimeUtc(oldTemp, DateTime.UtcNow.AddDays(-3));

        var result = await CliSandbox.InvokeAsync(["validate", _sandbox.Zip("good.zip", Yaml.Double)], tempRoot: root);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.False(Directory.Exists(oldTemp));
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }
}
