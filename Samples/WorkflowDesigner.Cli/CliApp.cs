using WorkflowDesigner.Cli.Commands;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Cli;

/// <summary>
/// Entry of the CLI without touching the process: arguments in, text on the given writers, exit code out. The
/// executable (<c>Program</c>) wires the console and Ctrl+C to it; the tests call it directly.
/// </summary>
internal static class CliApp
{
    public const string Name = "workflow-designer";

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellation)
    {
        var command = args.Length > 0 ? args[0] : null;
        if (command is null or "-h" or "--help" or "help")
        {
            await stdout.WriteLineAsync(Help.Overview);
            return command == null ? ExitCodes.Usage : ExitCodes.Success;
        }

        var rest = args.Skip(1).ToArray();
        try
        {
            return command switch
            {
                "validate" => await ValidateCommand.RunAsync(rest, stdout, stderr),
                "list-steps" => await ListStepsCommand.RunAsync(rest, stdout, stderr),
                "list-hooks" => await ListHooksCommand.RunAsync(rest, stdout, stderr),
                "plugin" => await PluginCommand.RunAsync(rest, stdout, stderr, cancellation),
                "run" => await RunCommand.RunAsync(rest, stdout, stderr, cancellation),
                "suspended" => await SuspendedCommand.RunAsync(rest, stdout, stderr),
                "resume" => await ResumeCommand.RunAsync(rest, stdout, stderr, cancellation),
                "session" => await SessionCommand.RunAsync(rest, stdout, stderr, cancellation),
                "package" => await PackageCommand.RunAsync(rest, stdout, stderr),
                "migrate" => await MigrateCommand.RunAsync(rest, stdout, stderr),
                "library" => await LibraryCommand.RunAsync(rest, stdout, stderr),
                _ => throw new UsageException($"Unknown command '{command}'.")
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Ctrl+C before the run started.
            await stderr.WriteLineAsync("cancelled.");
            return ExitCodes.Cancelled;
        }
        catch (UsageException ex)
        {
            await stderr.WriteLineAsync($"error: {ex.Message}");
            await stderr.WriteLineAsync($"Run '{Name} --help' for usage.");
            return ExitCodes.Usage;
        }
        catch (InvalidPackageException ex)
        {
            // A zip (or folder) that breaks RN-01..05: nothing was written, nothing ran.
            await stderr.WriteLineAsync($"error: package rejected: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (ApiKeyDecryptionException ex)
        {
            // Specification §5.3. Without the password, or with the wrong one, the command could not even try: exit 2. A value that
            // is altered (or an enc:v1 of another user) is a problem of the package: exit 1. Messages never carry a secret.
            await stderr.WriteLineAsync($"error: {DescribeSecretFailure(ex)}");
            return ex.Reason is SecretFailure.Locked or SecretFailure.WrongMasterKey ? ExitCodes.Usage : ExitCodes.ValidationFailed;
        }
        catch (TemplateParameterException ex)
        {
            foreach (var error in ex.Errors)
            {
                await stderr.WriteLineAsync($"error: parameter{(error.Parameter.Length > 0 ? $" '{error.Parameter}'" : string.Empty)}: {error.Message}");
            }

            return ExitCodes.Usage;
        }
        catch (InvalidTemplateException ex)
        {
            foreach (var error in ex.Errors)
            {
                await stderr.WriteLineAsync($"error: invalid template: {error}");
            }

            return ExitCodes.ValidationFailed;
        }
        catch (EnvironmentValidationException ex)
        {
            foreach (var error in ex.Errors)
            {
                await stderr.WriteLineAsync($"error: invalid configuration: {error}");
            }

            return ExitCodes.ValidationFailed;
        }
        catch (Exception ex) when (ex is DuplicatePackageIdException or PackageNameConflictException or PackageReadOnlyException
                                       or LibraryNameConflictException or InvalidWorkspaceNameException or PackageConflictException)
        {
            await stderr.WriteLineAsync($"error: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await stderr.WriteLineAsync($"error: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The message only: never a stack trace with paths, never anything read from the environment file.
            await stderr.WriteLineAsync($"internal error: {ex.GetType().Name}: {ex.Message}");
            return ExitCodes.Internal;
        }
    }

    /// <summary>The CLI wording of a secret failure (§5.3): where the Core says "the padlock of the interface" the CLI says how to give the password.</summary>
    internal static string DescribeSecretFailure(ApiKeyDecryptionException ex) => ex.Reason switch
    {
        SecretFailure.Locked => "falta la contraseña maestra (WORKFLOW_DESIGNER_KEY, --key-file o --key): las claves del paquete están cifradas con ella"
                                + (ex.Provider.Length > 0 ? $" (proveedor '{ex.Provider}')." : "."),
        SecretFailure.WrongMasterKey => "contraseña maestra incorrecta para este paquete.",
        _ => ex.Message
    };
}

/// <summary>Usage text.</summary>
internal static class Help
{
    public const string Overview = """
        workflow-designer: validate and run AITaskAgent workflow packages (.zip) and YAML workflows.

        Usage:
          workflow-designer validate <package.zip | folder | workflow.yaml> [--config <config.json> --schemas <dir> --prompts <dir>]
          workflow-designer list-steps [--json] [--plugins <dir>]... [--strict] [--data <dir>] [--nuget-cache <dir>]
          workflow-designer plugin list [--plugins <dir>]... [--data <dir>] [--workspace <dir>] [--json]
          workflow-designer plugin info <id | folder | file.nupkg> [--json]
          workflow-designer plugin install <id> [--version <version | range>] [--trust] [--nuget-source <folder|url>]... [--nuget-cache <dir>]
                                   [--data <dir>] [--workspace <dir>] [--json]
          workflow-designer plugin install --file <x.nupkg> [--trust] [--data <dir>] [--workspace <dir>] [--json]
          workflow-designer plugin install --folder <dir> [--id <id>] [--trust] [--data <dir>] [--workspace <dir>] [--json]
          workflow-designer plugin remove <id> [--data <dir>] [--workspace <dir>] [--json]
          workflow-designer plugin rescan | verify <folder | file.nupkg> | trust <id | folder> [options]
          workflow-designer plugin repo add <file.nupkg | folder> | list | remove <id> --version <v> [--data <dir>] [--workspace <dir>] [--json]
          workflow-designer list-hooks [--json]
          workflow-designer run <package.zip | name | workflow.yaml> [options]
          workflow-designer run --source-dir <folder> [options]
          workflow-designer suspended [--data <dir>] [--json] [--discard <runId>]
          workflow-designer resume <runId> (--answer-json '<json>' | --answer <file.json>) [--data <dir>] [--package <zip>]
                                   [--events text|jsonl|none] [--timeout <seconds>]
          workflow-designer session new <package.zip | name> [--title <text>] [--data <dir>] [--json]
          workflow-designer session list [--workflow <name>] [--data <dir>] [--json]
          workflow-designer session show <id> [--data <dir>] [--json]
          workflow-designer session turn <id> (--input-json '<json>' | --input <file.json>) [--package <zip>] [--data <dir>]
                                   [--events text|jsonl|none] [--timeout <seconds>] [--json]
          workflow-designer session delete <id> [--conversation] [--data <dir>]
          workflow-designer package info <package.zip | folder> [--json]
          workflow-designer package unpack <package.zip> -o <folder>
          workflow-designer package pack <folder> -o <package.zip>
          workflow-designer package export-yaml <package.zip | folder> [-o <file.yaml>]
          workflow-designer package new-id <package.zip> [-o <package.zip>]
          workflow-designer package strip-secrets <package.zip | folder> -o <package.zip> [--empty]
          workflow-designer package rekey <package.zip> (--from-v1 | --old-key-file <file> --new-key-file <file>) [-o <package.zip>]
          workflow-designer migrate --workspace <dir> [--dry-run] [--json]
          workflow-designer library list [configs|templates] --workspace <dir> [--json]
          workflow-designer library import configs|templates <file.zip> [--name <name>] --workspace <dir>
          workflow-designer library export configs|templates <name> -o <file.zip> --workspace <dir>
          workflow-designer library template show <name> --workspace <dir> [--json]
          workflow-designer library template instantiate <name> --package <package.zip> [--param k=v ...] [--params-json '<json>']
                                   [--prefix <p>] [--after <stepId> | --into <stepId>[/<container>[/<case>]]] --workspace <dir> [--json]
          workflow-designer library config save [<name>] --from <package.zip> [--strip [--empty]] [--description <text>] [--overwrite] --workspace <dir>
          workflow-designer library config apply <name> --package <package.zip> [--mode replace|merge] [--sections ...] --workspace <dir>
          workflow-designer library config import --source <other.zip> --package <package.zip> [--mode merge|replace] [--sections ...]
                                   [--list-sections] --workspace <dir>

        A package is one .zip: workflow.yaml, config.json (providers, profiles, storage, FileTools, MCP), schemas/, prompts/.
        Executions of a package never leave files next to it: the zip is extracted to a temporary folder that is deleted
        when the command ends (success, failure, suspension, Ctrl+C or timeout).

        run options:
          --data <dir>             Folder of the execution data: suspended runs, sessions and the relative Storage
                                   directories of the package (<data>/packages/<id>/). Default: <workspace>/data when
                                   --workspace is given, else %LOCALAPPDATA%\WorkflowDesigner\data (or ~/.local/share/...).
          --workspace <dir>        Workspace with workflows/<name>.zip: lets 'run <name>' find a package by name or id.
          --source-dir <folder>    Run a folder dumped by 'package unpack' as it is, without packing it (instead of the package).
          --input <file.json>      Input of the first step, from a JSON file.
          --input-json '<json>'    Input of the first step, inline. Not together with --input.
          --config <config.json>   Loose workflow.yaml only: its configuration (replaces the old --env; API keys in clear are
                                   encrypted for this user in the temporary copy). --schemas <dir> and --prompts <dir> add
                                   the *.json schemas and *.md prompts it needs.
          --context <context.json> Initial context: { "metadata": { ... }, "conversationId": "..." }.
          --conversation <id>      Conversation to continue (Storage.Conversation of the package); wins over --context.
          --events text|jsonl|none Events: text on stderr (default), jsonl on stdout, or none.
          --timeout <seconds>      Cancel the run after this time.
          --key-file <file> | --key <text> | WORKFLOW_DESIGNER_KEY
                                   Master password that opens the enc:v2 keys of a package (priority: --key, --key-file, variable).
                                   --key leaves the password in the shell history. Not needed by a workflow without LLM steps.

        Plugins (what brings steps, tools, hooks, templates or settings): a NuGet package or a folder (a 'dotnet publish' output with an optional
        plugin.json). 'plugin install <id>' resolves the package (from the local repository <data>/nuget-repo, --nuget-source, the settings file or
        WORKFLOW_DESIGNER_NUGET_SOURCES; without remote sources only those and the cache are read) and, without --trust, only SHOWS what would be
        loaded (package, sha512, dependencies with hashes, assemblies), loads and records nothing, and exits with 7. 'plugin install --file x.nupkg'
        does the same for a file (id and version come from its nuspec; the file is copied to the local repository first) and 'plugin install --folder
        <dir>' or 'plugin trust <id | folder>' for a folder plugin (the hash is the whole tree's). A folder in --plugins, <workspace>/plugins,
        <workspace>/extensions (legacy: extension.json is read as plugin.json) or <install dir>/plugins is only listed until it is approved. The code
        of a plugin runs in the process of every command that runs a step of it, with that process's permissions, so only --trust (or 'plugin trust')
        approves it, and only that plugin. Installed plugins are recorded in <data>/plugins (--data, as for 'run'; the default data folder for
        validate and list-steps) and loaded by run, validate, list-steps, resume and 'session turn' from the hash approved at install, without
        network: if the content changed, the plugin is reported on stderr and not loaded (approve it again). 'plugin remove' makes the next command
        stop loading it. 'plugin repo add|list|remove' manages the .nupkg files of the local repository (adding installs nothing). A workflow that
        uses a plugin's steps only validates and runs where the plugin is installed.

        Sessions (<data>/sessions/<id>.json): each 'session turn' is a new run of the package, as saved in the workspace,
        with the session's conversation and its memory (the keys scripts store with context.set). A zip given to
        'session new', 'session turn --package' or 'resume --package' is copied into the workspace (workflows/) first.
        'session turn' waits for the turn and prints its answer (a text as is, anything else as JSON; --json prints the
        whole turn); same exit codes as 'run' (6 when it suspends: answer it with 'resume').

        Exit codes:
          0 ok   1 validation failed (also: a key that is altered, 'plugin install' that failed, problems in 'plugin list' or 'list-steps --strict')   3 run failed
          2 usage, I/O error, a package that is rejected, or the master password missing or wrong (secrets_locked, wrong_master_key)
          4 cancelled (Ctrl+C)   5 timeout   6 suspended (a step waits for a response: see 'suspended' and 'resume')
          7 'plugin install' needs approval: nothing was loaded or recorded (repeat with --trust)
        """;

    public static string ForCommand(string usage) => $"Usage: {CliApp.Name} {usage}";
}
