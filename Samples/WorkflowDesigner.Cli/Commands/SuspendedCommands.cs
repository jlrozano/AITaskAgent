using AITaskAgent.NugetLoader;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Sessions;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Cli.Commands;

/// <summary>
/// <c>suspended [--data &lt;dir&gt;] [--json] [--discard &lt;runId&gt;]</c>: the suspended runs of a data folder
/// (<c>runs/suspended</c>), or discards one (its record, its snapshot of the package and its stored context).
/// </summary>
internal static class SuspendedCommand
{
    private const string Usage = "suspended [--data <dir>] [--workspace <dir>] [--json] [--discard <runId>]";

    private static readonly OptionSpec[] Options = [new("data", true), new("workspace", true), new("json", false), new("discard", true)];

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var parsed = CliArguments.Parse(args, Options);
        if (parsed.HelpRequested)
        {
            await stdout.WriteLineAsync(Help.ForCommand(Usage));
            return ExitCodes.Success;
        }

        if (parsed.Positionals.Count > 0)
        {
            throw new UsageException("suspended takes no positional arguments.");
        }

        await using var host = CliHost.Open(parsed.Get("workspace"), parsed.Get("data"));
        var runs = host.Services.GetRequiredService<RunManager>();
        // Follows the discard: a session turn suspended on that run becomes cancelled.
        host.Services.GetRequiredService<SessionManager>();

        if (parsed.Get("discard") is { } runId)
        {
            try
            {
                if (!runs.DiscardSuspended(runId))
                {
                    await stderr.WriteLineAsync($"error: there is no suspended run '{runId}' in '{host.DataDirectory}'.");
                    return ExitCodes.Usage;
                }
            }
            catch (SuspendedRunConflictException ex)
            {
                await stderr.WriteLineAsync($"error: {ex.Message}");
                return ExitCodes.Usage;
            }

            await stdout.WriteLineAsync($"discarded {runId}");
            return ExitCodes.Success;
        }

        var suspended = runs.ListSuspended();
        if (parsed.Has("json"))
        {
            await stdout.WriteLineAsync(WorkflowJson.Serialize(suspended, indented: true));
            return ExitCodes.Success;
        }

        if (suspended.Count == 0)
        {
            await stdout.WriteLineAsync("no suspended runs.");
            return ExitCodes.Success;
        }

        foreach (var run in suspended)
        {
            var state = run.Resumable ? "resumable" : "not resumable";
            var message = string.IsNullOrEmpty(run.Message) ? string.Empty : $"  {run.Message}";
            var package = run.PackageName ?? run.Workflow ?? "(unknown package)";
            var missing = run.PackageMissing == true ? " (package gone: resumes from its snapshot)" : string.Empty;
            await stdout.WriteLineAsync(
                $"{run.RunId}  {package}{missing}  step {run.StepId}  {run.SuspendedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {state}{message}");
        }

        return ExitCodes.Success;
    }
}

/// <summary>
/// <c>resume &lt;runId&gt; (--answer-json '&lt;json&gt;' | --answer &lt;file.json&gt;) [--data &lt;dir&gt;] [--package &lt;zip&gt;] [--events ...] [--timeout ...]</c>:
/// resumes a suspended run of the data folder as a new run and follows it like <c>run</c>. The workflow, schemas and
/// prompts come from the snapshot taken when it suspended; the configuration, from the package of the workspace with that
/// id (<c>--package</c> puts a zip there first) or, if there is none, from the snapshot.
/// </summary>
internal static class ResumeCommand
{
    private const string Usage =
        "resume <runId> (--answer-json '<json>' | --answer <file.json>) [--data <dir>] [--workspace <dir>] [--package <zip>] " +
        "[--events text|jsonl|none] [--timeout <seconds>] [--key-file <file> | --key <text>] [--plugins <dir>]...";

    private static readonly OptionSpec[] Options =
    [
        new("data", true), new("workspace", true), new("package", true), new("answer", true), new("answer-json", true),
        new("events", true), new("timeout", true), PluginSummary.Option, .. MasterKey.Options
    ];

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        var parsed = CliArguments.Parse(args, Options);
        if (parsed.HelpRequested)
        {
            await stdout.WriteLineAsync(Help.ForCommand(Usage));
            return ExitCodes.Success;
        }

        if (parsed.Positionals.Count != 1)
        {
            throw new UsageException("resume needs exactly one run id (see 'suspended').");
        }

        var eventsMode = RunCommand.ParseEventsMode(parsed);
        var timeout = RunCommand.ParseTimeout(parsed.Get("timeout"));
        var answer = await ReadAnswerAsync(parsed);
        var key = MasterKey.Resolve(parsed, stderr);
        var runId = parsed.Positionals[0];

        await using var host = CliHost.Open(parsed.Get("workspace"), parsed.Get("data"), key, plugins: parsed.GetAll("plugins"), pluginTrust: NeverTrust.Instance);
        await host.LoadPluginsAsync(stderr);
        if (parsed.Get("package") is { } zip)
        {
            PackageResolver.Import(host, zip, stderr);
        }

        var runs = host.Services.GetRequiredService<RunManager>();
        // Follows the resume: a session turn suspended on that run moves to the new run and is completed by it.
        var sessions = host.Services.GetRequiredService<SessionManager>();

        string newRunId;
        try
        {
            newRunId = await runs.ResumeAsync(runId, answer, cancellation, execTrusted: true);
        }
        catch (KeyNotFoundException)
        {
            await stderr.WriteLineAsync($"error: there is no suspended run '{runId}' in '{host.DataDirectory}'.");
            return ExitCodes.Usage;
        }
        catch (SuspendedRunConflictException ex)
        {
            await stderr.WriteLineAsync($"error: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (WorkflowValidationException ex)
        {
            await ErrorFormatter.WriteAsync(stderr, $"suspended run {runId}", ex.Errors);
            return ExitCodes.ValidationFailed;
        }

        var code = await RunCommand.FollowAsync(runs, newRunId, eventsMode, timeout, host.DataDirectory, null, stdout, stderr, cancellation);
        await sessions.WaitWrittenAsync(newRunId, CancellationToken.None);
        return code;
    }

    private static async Task<JsonNode?> ReadAnswerAsync(CliArguments parsed)
    {
        if (parsed.Has("answer") == parsed.Has("answer-json"))
        {
            throw new UsageException("Give the response with either --answer <file.json> or --answer-json '<json>' (a text is '\"text\"').");
        }

        string json;
        string source;
        if (parsed.Get("answer") is { } file)
        {
            if (!File.Exists(file))
            {
                throw new UsageException($"Answer file '{file}' does not exist.");
            }

            json = await File.ReadAllTextAsync(file);
            source = $"answer file '{file}'";
        }
        else
        {
            json = parsed.Get("answer-json")!;
            source = "--answer-json";
        }

        try
        {
            return JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new UsageException($"The {source} is not valid JSON (a text must be quoted: '\"yes\"'): {ex.Message}");
        }
    }
}
