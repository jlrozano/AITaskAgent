using AITaskAgent.NugetLoader;
using WorkflowDesigner.Core.Engine;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Cli.Commands;

/// <summary>
/// <c>run &lt;package.zip|name|workflow.yaml&gt; [options]</c>: validates, runs and reports. Events go to stderr as text
/// (default), to stdout as JSON lines, or nowhere; the final state of the run (with its result) goes to stdout as JSON.
/// </summary>
internal static class RunCommand
{
    private const string Usage =
        "run <package.zip | name | workflow.yaml> [--data <dir>] [--workspace <dir>] [--source-dir <folder>] " +
        "[--input <file.json> | --input-json '<json>'] [--config <config.json> --schemas <dir> --prompts <dir>] " +
        "[--context <context.json>] [--conversation <id>] [--events text|jsonl|none] [--timeout <seconds>] [--key-file <file> | --key <text>] " +
        "[--nuget-source <folder|url>]... [--nuget-cache <dir>] [--plugins <dir>]... [--script-root <dir>]...";

    private static readonly OptionSpec[] Options =
    [
        new("workspace", true), new("data", true), new("input", true), new("input-json", true),
        new("env", true), new("events", true), new("timeout", true),
        new("context", true), new("conversation", true),
        new("source-dir", true), new("config", true), new("schemas", true), new("prompts", true),
        new("nuget-source", true, null, true), new("nuget-cache", true), PluginSummary.Option, new("script-root", true, null, true),
        .. MasterKey.Options
    ];

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        var parsed = CliArguments.Parse(args, Options);
        if (parsed.HelpRequested)
        {
            await stdout.WriteLineAsync(Help.ForCommand(Usage));
            return ExitCodes.Success;
        }

        if (parsed.Has("env"))
        {
            throw new UsageException("--env no longer exists: run a loose YAML with --config <config.json> [--schemas <dir>] [--prompts <dir>], or use a package (.zip).");
        }

        var sourceDir = parsed.Get("source-dir");
        if (sourceDir != null ? parsed.Positionals.Count != 0 : parsed.Positionals.Count != 1)
        {
            throw new UsageException(sourceDir != null
                ? "run takes either a package or --source-dir <folder>, not both."
                : "run needs exactly one package (a .zip, the name of a workspace package, or a workflow .yaml) or --source-dir <folder>.");
        }

        var eventsMode = ParseEventsMode(parsed);
        var timeout = ParseTimeout(parsed.Get("timeout"));
        var input = await ReadInputAsync(parsed);
        var context = await ReadContextAsync(parsed);
        var key = MasterKey.Resolve(parsed, stderr);

        var target = sourceDir == null ? parsed.Positionals[0] : null;
        var isYaml = target != null && (target.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || target.EndsWith(".yml", StringComparison.OrdinalIgnoreCase));
        if (!isYaml && (parsed.Has("config") || parsed.Has("schemas") || parsed.Has("prompts")))
        {
            throw new UsageException("--config, --schemas and --prompts only go with a loose workflow .yaml: a package carries its own.");
        }

        if (sourceDir != null && !Directory.Exists(sourceDir))
        {
            throw new UsageException($"Folder '{sourceDir}' (--source-dir) does not exist.");
        }

        if (target != null && (isYaml || PackageResolver.IsZipPath(target)) && !File.Exists(target))
        {
            throw new UsageException($"File '{target}' does not exist.");
        }

        await using var host = CliHost.Open(parsed.Get("workspace"), parsed.Get("data"), key, parsed.GetAll("nuget-source"), parsed.Get("nuget-cache"), parsed.GetAll("plugins"), parsed.GetAll("script-root"), NeverTrust.Instance);
        // Installed plugins load from their recorded hash before the catalog exists (under --data, no network).
        await host.LoadPluginsAsync(stderr);
        var reader = host.Services.GetRequiredService<YamlReader>();

        // What runs, the label of its errors, and the configuration it brings (for the warnings).
        LooseYamlPackage? loose = null;
        string? snapshot = null;
        string label;
        RunRequest request;
        JsonObject config;
        string? workflowYaml;
        string? sharedCSharp = null;
        PackageManifest? nugetManifest = null;
        string? nugetLock = null;
        PackageScriptInfo? scriptInfo = null;
        try
        {
            if (sourceDir != null)
            {
                // The Core's folder runs create schemas/ and prompts/ in the folder they open: run a copy, so the user's folder stays as it is.
                var contents = PackageArchive.FromDirectory(Path.GetFullPath(sourceDir));
                snapshot = TempFolders.NewPath();
                PackageArchive.ExtractTo(contents, snapshot);
                config = ConfigJson.Of(contents);
                workflowYaml = contents.TryGetText(PackageFormat.WorkflowEntry);
                sharedCSharp = contents.TryGetText(PackageFormat.SharedCSharpEntry);
                (nugetManifest, nugetLock) = (contents.Manifest, contents.TryGetText(PackageFormat.NugetLockEntry));
                scriptInfo = ScriptSummary.Of(host.Options, contents);
                label = Path.Combine(sourceDir, PackageFormat.WorkflowEntry);
                // Whoever launches decides: the CLI never asks, it prints what the package will execute (below) and sets ExecTrusted.
                request = new RunRequest { PackageDirectory = snapshot, Input = input, Context = context, ExecTrusted = true };
            }
            else if (isYaml)
            {
                loose = LooseYamlPackage.Create(target!, parsed.Get("config"), parsed.Get("schemas"), parsed.Get("prompts"));
                config = loose.Config;
                workflowYaml = await File.ReadAllTextAsync(target!, cancellation);
                label = target!;
                request = new RunRequest { PackageDirectory = loose.Directory, Input = input, Context = context, ExecTrusted = true };
            }
            else if (PackageResolver.IsZipPath(target!))
            {
                var contents = PackageArchive.Read(target!, reader);
                config = ConfigJson.Of(contents);
                workflowYaml = contents.TryGetText(PackageFormat.WorkflowEntry);
                sharedCSharp = contents.TryGetText(PackageFormat.SharedCSharpEntry);
                (nugetManifest, nugetLock) = (contents.Manifest, contents.TryGetText(PackageFormat.NugetLockEntry));
                scriptInfo = ScriptSummary.Of(host.Options, contents);
                label = $"{target}!{PackageFormat.WorkflowEntry}";
                request = new RunRequest { PackageFile = Path.GetFullPath(target!), Input = input, Context = context, ExecTrusted = true };
            }
            else
            {
                var package = PackageResolver.FindInWorkspace(host, target!);
                var saved = host.Packages.ReadSaved(package.Id!);
                config = ConfigJson.Of(saved);
                workflowYaml = saved.TryGetText(PackageFormat.WorkflowEntry);
                sharedCSharp = saved.TryGetText(PackageFormat.SharedCSharpEntry);
                (nugetManifest, nugetLock) = (saved.Manifest, saved.TryGetText(PackageFormat.NugetLockEntry));
                scriptInfo = ScriptSummary.Of(host.Options, saved);
                label = $"{package.File}!{PackageFormat.WorkflowEntry}";
                request = new RunRequest { PackageId = package.Id, Source = PackageSource.Saved, Input = input, Context = context, ExecTrusted = true };
            }

            var summary = ConfigSummary.Of(config);
            foreach (var warning in summary.StdioWarnings())
            {
                await stderr.WriteLineAsync(warning);
            }

            foreach (var warning in ExecSummary.Warnings(ExecSummary.Of(workflowYaml, reader, host.Services.GetRequiredService<StepCatalog>())))
            {
                await stderr.WriteLineAsync(warning);
            }

            foreach (var warning in CSharpSummary.Warnings(CSharpSummary.Of(workflowYaml, sharedCSharp, reader, host.Services.GetRequiredService<StepCatalog>())))
            {
                await stderr.WriteLineAsync(warning);
            }

            // JavaScript: libraries run sandboxed; the host functions a package asks for are what the run grants (the CLI always trusts the package it is given).
            foreach (var warning in scriptInfo == null ? [] : ScriptSummary.Warnings(scriptInfo))
            {
                await stderr.WriteLineAsync(warning);
            }

            // NuGet packages load into this process too: one line per locked package (the run itself uses the cache, or fetches by the pinned hash).
            foreach (var warning in nugetManifest == null ? [] : NugetSummary.Warnings(nugetManifest, nugetLock))
            {
                await stderr.WriteLineAsync(warning);
            }

            // Plugin code runs in this process too: one line per plugin this package's steps use.
            var pluginCatalog = host.Services.GetRequiredService<StepCatalog>();
            // The plugin service already reported its problems at load; only steps that could not be described are left to say.
            foreach (var problem in (pluginCatalog.Catalog.PluginProblems ?? []).Where(p => p.Code == "step-describe-failed"))
            {
                await stderr.WriteLineAsync($"warning: step not described ({problem.Code}): {problem.Message} [{problem.Folder}]");
            }

            foreach (var warning in PluginSummary.Warnings(PluginSummary.Of(workflowYaml, reader, pluginCatalog)))
            {
                await stderr.WriteLineAsync(warning);
            }

            var runs = host.Services.GetRequiredService<RunManager>();
            string runId;
            try
            {
                runId = await runs.StartAsync(request, cancellation);
            }
            catch (WorkflowValidationException ex)
            {
                await ErrorFormatter.WriteAsync(stderr, label, ex.Errors);
                return ExitCodes.ValidationFailed;
            }
            catch (WorkflowYamlException ex)
            {
                await ErrorFormatter.WriteAsync(stderr, label, ex.Errors);
                return ExitCodes.ValidationFailed;
            }
            catch (ArgumentException ex) when (ex is not InvalidWorkspaceNameException)
            {
                // An invalid --context / --conversation (conversation id that is not a workspace name, reserved key).
                throw new UsageException(ex.Message);
            }

            return await FollowAsync(runs, runId, eventsMode, timeout, host.DataDirectory, summary.ContextStorage, stdout, stderr, cancellation);
        }
        finally
        {
            // The folder of a loose YAML goes with the run, however it ended; the extraction of a zip is the Core's and is
            // already gone when the run reports its end.
            loose?.Dispose();
            if (snapshot != null)
            {
                TempFolders.TryDelete(snapshot);
            }
        }
    }

    /// <summary>
    /// Prints the events of a started run, waits for it and writes its final state; returns the exit code of its status.
    /// A suspended run says how to resume it, or why another process cannot (memory storage).
    /// </summary>
    /// <remarks><c>contextStorage</c> is the package's <c>Storage.Context.Type</c>, or null when unknown (a resume: it was resumable).</remarks>
    internal static async Task<int> FollowAsync(
        RunManager runs, string runId, string eventsMode, TimeSpan? timeout, string dataDirectory, string? contextStorage,
        TextWriter stdout, TextWriter stderr, CancellationToken cancellation, bool printResult = true)
    {
        var timedOut = false;
        using var timeoutSource = timeout is { } limit ? new CancellationTokenSource(limit) : null;
        using var timeoutRegistration = timeoutSource?.Token.Register(() =>
        {
            timedOut = true;
            runs.Cancel(runId);
        });
        using var cancelRegistration = cancellation.Register(() => runs.Cancel(runId));

        var printer = PrintEventsAsync(runs.GetEvents(runId)!, eventsMode, stdout, stderr);
        var info = await runs.WaitAsync(runId, CancellationToken.None);
        await printer;

        if (printResult)
        {
            await WriteResultAsync(stdout, info, eventsMode == "jsonl");
        }

        if (info.Status == RunStatuses.Suspended)
        {
            await ExplainSuspensionAsync(info, dataDirectory, contextStorage, stderr);
        }

        return info.Status switch
        {
            RunStatuses.Completed => ExitCodes.Success,
            RunStatuses.Suspended => ExitCodes.Suspended,
            RunStatuses.Cancelled => timedOut ? ExitCodes.TimedOut : ExitCodes.Cancelled,
            _ => ExitCodes.RunFailed
        };
    }

    private static async Task ExplainSuspensionAsync(RunInfo info, string dataDirectory, string? contextStorage, TextWriter stderr)
    {
        var suspension = info.Suspension!;
        await stderr.WriteLineAsync($"suspended at step '{suspension.StepId}'" + (suspension.Message is { Length: > 0 } m ? $": {m}" : string.Empty));
        if (suspension.RejectionReason != null)
        {
            await stderr.WriteLineAsync($"the response was rejected: {suspension.RejectionReason}");
        }

        if (contextStorage == "memory")
        {
            await stderr.WriteLineAsync("warning: Storage.Context is 'memory': no other process can resume this run. Set Storage.Context to 'file' in config.json.");
            return;
        }

        await stderr.WriteLineAsync($"resume it with: {CliApp.Name} resume {info.RunId} --data \"{dataDirectory}\" --answer-json '<json>'");
    }

    internal static string ParseEventsMode(CliArguments parsed)
    {
        var eventsMode = parsed.Get("events") ?? "text";
        return eventsMode is "text" or "jsonl" or "none"
            ? eventsMode
            : throw new UsageException($"--events must be text, jsonl or none, not '{eventsMode}'.");
    }

    /// <summary><c>--context</c> (a JSON file <c>{ metadata?, conversationId? }</c>) and <c>--conversation</c>, which wins.</summary>
    private static async Task<RunContextRequest?> ReadContextAsync(CliArguments parsed)
    {
        RunContextRequest? context = null;
        if (parsed.Get("context") is { } file)
        {
            if (!File.Exists(file))
            {
                throw new UsageException($"Context file '{file}' does not exist.");
            }

            try
            {
                context = JsonSerializer.Deserialize<RunContextRequest>(await File.ReadAllTextAsync(file), WorkflowJson.Options)
                          ?? throw new UsageException($"Context file '{file}' must contain a JSON object.");
            }
            catch (JsonException ex)
            {
                throw new UsageException($"Context file '{file}' is not a valid context (an object with 'metadata' and/or 'conversationId'): {ex.Message}");
            }
        }

        if (parsed.Get("conversation") is { } conversation)
        {
            context = (context ?? new RunContextRequest()) with { ConversationId = conversation };
        }

        return context;
    }

    internal static TimeSpan? ParseTimeout(string? value)
    {
        if (value == null)
        {
            return null;
        }

        if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            || seconds <= 0 || double.IsInfinity(seconds) || seconds > TimeSpan.MaxValue.TotalSeconds / 2)
        {
            throw new UsageException($"--timeout must be a positive number of seconds, not '{value}'.");
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private static async Task<JsonNode?> ReadInputAsync(CliArguments parsed)
    {
        if (parsed.Has("input") && parsed.Has("input-json"))
        {
            throw new UsageException("Use either --input or --input-json, not both.");
        }

        string? json = null;
        string source = "--input-json";
        if (parsed.Get("input") is { } file)
        {
            if (!File.Exists(file))
            {
                throw new UsageException($"Input file '{file}' does not exist.");
            }

            json = await File.ReadAllTextAsync(file);
            source = $"input file '{file}'";
        }
        else if (parsed.Get("input-json") is { } inline)
        {
            json = inline;
        }

        if (json == null)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new UsageException($"The {source} is not valid JSON: {ex.Message}");
        }
    }

    private static async Task PrintEventsAsync(RunEventLog log, string mode, TextWriter stdout, TextWriter stderr)
    {
        var (replay, live) = log.Subscribe(0);
        using (live)
        {
            if (mode == "none")
            {
                // Drain so the subscription does not hold events; nothing is printed.
                await foreach (var _ in live.Reader.ReadAllAsync())
                {
                }

                return;
            }

            foreach (var evt in replay)
            {
                await WriteEventAsync(evt, mode, stdout, stderr);
            }

            await foreach (var evt in live.Reader.ReadAllAsync())
            {
                await WriteEventAsync(evt, mode, stdout, stderr);
            }
        }
    }

    private static Task WriteEventAsync(RunEventDto evt, string mode, TextWriter stdout, TextWriter stderr)
        => mode == "jsonl"
            ? stdout.WriteLineAsync(WorkflowJson.Serialize(evt))
            : stderr.WriteLineAsync(EventFormatter.Format(evt));

    /// <summary>The final state: indented JSON on stdout; in jsonl mode one more line with <c>"type": "result"</c>.</summary>
    private static Task WriteResultAsync(TextWriter stdout, RunInfo info, bool jsonl)
    {
        if (!jsonl)
        {
            return stdout.WriteLineAsync(WorkflowJson.Serialize(info, indented: true));
        }

        var node = (JsonObject)JsonSerializer.SerializeToNode(info, WorkflowJson.Options)!;
        var line = new JsonObject { ["type"] = "result" };
        foreach (var (key, value) in node.ToList())
        {
            node.Remove(key);
            line[key] = value;
        }

        return stdout.WriteLineAsync(line.ToJsonString(WorkflowJson.Options));
    }
}

/// <summary>One text line per event.</summary>
internal static class EventFormatter
{
    public static string Format(RunEventDto evt)
    {
        var where = evt.StepPath ?? evt.StepId;
        var level = evt.Level is "warning" or "error" ? $" [{evt.Level}]" : string.Empty;
        var step = where != null ? $" {where}" : string.Empty;
        var message = string.IsNullOrEmpty(evt.Message) ? string.Empty : $"  {evt.Message}";
        if (evt.Data?.GetValueOrDefault("errorType") is { } errorType && errorType.GetValueKind() == System.Text.Json.JsonValueKind.String)
        {
            message += $" ({errorType.GetValue<string>()})";
        }

        return $"{evt.Ts.ToLocalTime():HH:mm:ss.fff} {evt.Type,-15}{level}{step}{message}";
    }
}
