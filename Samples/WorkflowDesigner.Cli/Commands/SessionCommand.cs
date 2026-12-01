using AITaskAgent.NugetLoader;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Sessions;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Cli.Commands;

/// <summary>
/// <c>session new|list|show|turn|delete</c>: multi-turn sessions of a data folder (<c>sessions/</c>, architecture §11).
/// Every turn is a new run of the package, as saved, with the session's conversation and memory.
/// </summary>
internal static class SessionCommand
{
    private const string Usage = """
        session new <package.zip | name> [--title <text>] [--data <dir>] [--workspace <dir>] [--json]
               session list [--workflow <name>] [--data <dir>] [--workspace <dir>] [--json]
               session show <id> [--data <dir>] [--workspace <dir>] [--json]
               session turn <id> (--input-json '<json>' | --input <file.json>) [--package <zip>] [--data <dir>] [--workspace <dir>] [--events text|jsonl|none] [--timeout <seconds>] [--json] [--key-file <file> | --key <text>]
               session delete <id> [--conversation] [--data <dir>] [--workspace <dir>]
        """;

    private static readonly OptionSpec[] Options =
    [
        new("workspace", true), new("data", true), new("package", true), new("json", false), new("title", true), new("workflow", true),
        new("input", true), new("input-json", true), new("events", true), new("timeout", true), new("conversation", false),
        .. MasterKey.Options
    ];

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        var parsed = CliArguments.Parse(args, Options);
        if (parsed.HelpRequested || parsed.Positionals.Count == 0)
        {
            await stdout.WriteLineAsync(Help.ForCommand(Usage));
            return parsed.HelpRequested ? ExitCodes.Success : ExitCodes.Usage;
        }

        var action = parsed.Positionals[0];
        var rest = parsed.Positionals.Skip(1).ToList();
        Allow(parsed, action);

        var key = MasterKey.Resolve(parsed, stderr);
        // A turn runs the package: the installed plugins load for it (the other actions never build an engine).
        await using var workspace = CliHost.Open(parsed.Get("workspace"), parsed.Get("data"), key, pluginTrust: action == "turn" ? NeverTrust.Instance : null);
        await workspace.LoadPluginsAsync(stderr);
        var sessions = workspace.Services.GetRequiredService<SessionManager>();
        var json = parsed.Has("json");

        try
        {
            switch (action)
            {
                case "new":
                    {
                        var package = Single(rest, "session new needs exactly one package (a .zip or the name of a workspace package).");
                        // A zip is copied into the workspace first: sessions run the package of the workspace, by id.
                        var packageId = PackageResolver.IsZipPath(package)
                            ? PackageResolver.Import(workspace, package, stderr)
                            : PackageResolver.FindInWorkspace(workspace, package).Id!;
                        var created = sessions.Create(packageId, parsed.Get("title"));

                        await stdout.WriteLineAsync(json ? WorkflowJson.Serialize(created, indented: true) : created.Id);
                        return ExitCodes.Success;
                    }

                case "list":
                    {
                        if (rest.Count > 0)
                        {
                            throw new UsageException("session list takes no positional arguments.");
                        }

                        var filter = parsed.Get("workflow");
                        var list = sessions.List().Where(s => filter == null
                            || string.Equals(s.Workflow, filter, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(s.PackageId, filter, StringComparison.OrdinalIgnoreCase)).ToList();
                        if (json)
                        {
                            await stdout.WriteLineAsync(WorkflowJson.Serialize(list, indented: true));
                        }
                        else if (list.Count == 0)
                        {
                            await stdout.WriteLineAsync("no sessions.");
                        }
                        else
                        {
                            foreach (var s in list)
                            {
                                var orphan = s.Orphaned == true ? " (package gone)" : string.Empty;
                                await stdout.WriteLineAsync($"{s.Id}  {s.Workflow}{orphan}  {s.Turns} turn(s)  {s.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {s.Title}");
                            }
                        }

                        return ExitCodes.Success;
                    }

                case "show":
                    {
                        var session = sessions.Get(Single(rest, "session show needs exactly one session id."));
                        await stdout.WriteLineAsync(json ? WorkflowJson.Serialize(session, indented: true) : Describe(session));
                        return ExitCodes.Success;
                    }

                case "delete":
                    {
                        var id = Single(rest, "session delete needs exactly one session id.");
                        await sessions.DeleteAsync(id, parsed.Has("conversation"), cancellation);
                        await stdout.WriteLineAsync($"deleted {id}");
                        return ExitCodes.Success;
                    }

                case "turn":
                    return await TurnAsync(parsed, Single(rest, "session turn needs exactly one session id."), sessions, workspace, stdout, stderr, cancellation);

                default:
                    throw new UsageException($"Unknown session action '{action}' (new, list, show, turn, delete).");
            }
        }
        catch (KeyNotFoundException ex)
        {
            await stderr.WriteLineAsync($"error: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (InvalidWorkspaceNameException ex)
        {
            throw new UsageException(ex.Message);
        }
        catch (SessionConflictException ex)
        {
            await stderr.WriteLineAsync($"error: {ex.Message}");
            return ExitCodes.Usage;
        }
    }

    private static async Task<int> TurnAsync(
        CliArguments parsed, string id, SessionManager sessions, CliHost workspace, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        var input = await ReadInputAsync(parsed);
        var eventsMode = RunCommand.ParseEventsMode(parsed);
        var timeout = RunCommand.ParseTimeout(parsed.Get("timeout"));
        var runs = workspace.Services.GetRequiredService<RunManager>();

        if (parsed.Get("package") is { } zip)
        {
            if (sessions.Get(id).PackageId is { } owner && owner != PackageResolver.PeekId(workspace, zip))
            {
                throw new UsageException($"'{zip}' is not the package of session '{id}'.");
            }

            PackageResolver.Import(workspace, zip, stderr);
        }

        TurnStartedDto started;
        try
        {
            started = await sessions.StartTurnAsync(id, input, cancellation, execTrusted: true);
        }
        catch (WorkflowValidationException ex)
        {
            await ErrorFormatter.WriteAsync(stderr, $"session {id}", ex.Errors);
            return ExitCodes.ValidationFailed;
        }
        catch (WorkflowYamlException ex)
        {
            await ErrorFormatter.WriteAsync(stderr, $"session {id}", ex.Errors);
            return ExitCodes.ValidationFailed;
        }
        catch (RunLimitExceededException ex)
        {
            await stderr.WriteLineAsync($"error: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (FileNotFoundException ex)
        {
            await stderr.WriteLineAsync($"error: the session's package is gone ({ex.Message}); pass it with --package <zip>.");
            return ExitCodes.Usage;
        }

        // Prints the events and waits for the run; the result JSON goes nowhere: the turn's answer is printed below.
        var code = await RunCommand.FollowAsync(runs, started.RunId, eventsMode, timeout, workspace.DataDirectory, null, TextWriter.Null, stderr, cancellation, printResult: false);
        var session = await sessions.WaitTurnAsync(id, started.N, CancellationToken.None);
        var turn = session.Items.First(t => t.N == started.N);

        if (parsed.Has("json"))
        {
            await stdout.WriteLineAsync(WorkflowJson.Serialize(turn, indented: true));
        }
        else if (turn.Status == RunStatuses.Completed)
        {
            await stdout.WriteLineAsync(Answer(turn.Output));
        }

        if (turn.Status == RunStatuses.Failed && turn.Error != null && code != ExitCodes.RunFailed)
        {
            await stderr.WriteLineAsync($"error: {turn.Error}");
        }

        return code;
    }

    /// <summary>A text answer as is; anything else as indented JSON.</summary>
    private static string Answer(JsonNode? output)
        => output is JsonValue value && value.TryGetValue(out string? text)
            ? text
            : output?.ToJsonString(new JsonSerializerOptions(WorkflowJson.Options) { WriteIndented = true }) ?? "null";

    private static string Describe(SessionDto session)
    {
        var lines = new List<string>
        {
            $"{session.Id}  {session.Workflow}  {session.Title}",
            $"conversation {session.ConversationId}; memory keys: {(session.Memory.Count == 0 ? "(none)" : string.Join(", ", session.Memory.Select(kv => kv.Key)))}"
        };

        foreach (var turn in session.Items)
        {
            var figures = turn.PromptTokens is null && turn.CompletionTokens is null ? string.Empty : $"  {turn.PromptTokens ?? 0}+{turn.CompletionTokens ?? 0} tokens";
            lines.Add($"#{turn.N} {turn.Status}  run {turn.RunId}{(turn.ResumedFrom != null ? $" (resumed {turn.ResumedFrom})" : string.Empty)}{figures}");
            lines.Add($"  > {OneLine(turn.Input)}");
            if (turn.Output != null)
            {
                lines.Add($"  < {OneLine(turn.Output)}");
            }

            if (turn.Suspension is { } s)
            {
                lines.Add($"  suspended at step '{s.StepId}'{(s.Message is { Length: > 0 } m ? $": {m}" : string.Empty)}");
            }

            if (turn.Error != null)
            {
                lines.Add($"  error: {turn.Error}");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string OneLine(JsonNode? value)
    {
        var text = value is JsonValue v && v.TryGetValue(out string? s) ? s : value?.ToJsonString(WorkflowJson.Options) ?? "null";
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= 120 ? text : text[..119] + "…";
    }

    private static string Single(List<string> rest, string message) => rest.Count == 1 ? rest[0] : throw new UsageException(message);

    /// <summary>Options that do not belong to the action are an error, not something silently ignored.</summary>
    private static void Allow(CliArguments parsed, string action)
    {
        string[] allowed = action switch
        {
            "new" => ["workspace", "data", "json", "title"],
            "list" => ["workspace", "data", "json", "workflow"],
            "show" => ["workspace", "data", "json"],
            "delete" => ["workspace", "data", "conversation"],
            "turn" => ["workspace", "data", "json", "input", "input-json", "events", "timeout", "package", "key", "key-file"],
            _ => throw new UsageException($"Unknown session action '{action}' (new, list, show, turn, delete).")
        };

        foreach (var option in Options.Select(o => o.Name).Where(o => parsed.Has(o) && !allowed.Contains(o)))
        {
            throw new UsageException($"Option '--{option}' does not apply to 'session {action}'.");
        }
    }

    private static async Task<JsonNode?> ReadInputAsync(CliArguments parsed)
    {
        if (parsed.Has("input") == parsed.Has("input-json"))
        {
            throw new UsageException("Give the turn's input with either --input <file.json> or --input-json '<json>' (a text is '\"text\"').");
        }

        string json, source;
        if (parsed.Get("input") is { } file)
        {
            if (!File.Exists(file))
            {
                throw new UsageException($"Input file '{file}' does not exist.");
            }

            json = await File.ReadAllTextAsync(file);
            source = $"input file '{file}'";
        }
        else
        {
            json = parsed.Get("input-json")!;
            source = "--input-json";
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
}
