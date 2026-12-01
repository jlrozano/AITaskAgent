using Microsoft.Extensions.DependencyInjection;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Cli.Commands;

/// <summary>
/// <c>migrate --workspace &lt;dir&gt; [--dry-run] [--json]</c>: converts a workspace of loose workflows
/// (<c>workflows/*.yaml</c>, <c>environment.json</c>) into packages (specification §11). It validates everything before
/// writing; <c>--dry-run</c> only reports. Idempotent.
/// </summary>
internal static class MigrateCommand
{
    private const string Usage = "migrate --workspace <dir> [--dry-run] [--json]";

    private static readonly OptionSpec[] Options = [new("workspace", true), new("dry-run", false), new("json", false)];

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var parsed = CliArguments.Parse(args, Options);
        if (parsed.HelpRequested)
        {
            await stdout.WriteLineAsync(Help.ForCommand(Usage));
            return ExitCodes.Success;
        }

        if (parsed.Positionals.Count != 0)
        {
            throw new UsageException("migrate takes no positional arguments: pass --workspace <dir>.");
        }

        var workspace = parsed.Get("workspace") ?? throw new UsageException("migrate needs --workspace <dir>.");
        if (!Directory.Exists(workspace))
        {
            throw new UsageException($"Workspace '{workspace}' does not exist.");
        }

        // The Core over exactly that folder (its data folder is <workspace>/data, where the sessions and suspended runs go).
        // Opening it creates the folders of an empty workspace (workflows/, data/work, library/...): a dry run must leave none.
        var dryRun = parsed.Has("dry-run");
        var absent = dryRun
            ? new[] { "workflows", "data", "library" }.Select(n => Path.Combine(Path.GetFullPath(workspace), n)).Where(p => !Directory.Exists(p)).ToList()
            : [];
        MigrationReport report;
        await using (var host = CliHost.Open(workspace, data: null))
        {
            report = host.Services.GetRequiredService<WorkspaceMigration>().Run(dryRun);
        }

        foreach (var folder in absent)
        {
            DeleteIfOnlyEmptyFolders(folder);
        }

        if (parsed.Has("json"))
        {
            await stdout.WriteLineAsync(WorkflowJson.Serialize(report, indented: true));
        }
        else
        {
            await WriteTextAsync(report, stdout);
        }

        foreach (var warning in report.Warnings)
        {
            await stderr.WriteLineAsync($"warning: {warning}");
        }

        foreach (var error in report.Errors)
        {
            await stderr.WriteLineAsync($"error: {error}");
        }

        return report.Errors.Count > 0 ? ExitCodes.ValidationFailed : ExitCodes.Success;
    }

    /// <summary>Deletes <paramref name="folder"/> when it holds no file at any depth (what opening an empty workspace left behind).</summary>
    private static void DeleteIfOnlyEmptyFolders(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any())
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (IOException)
        {
            // Left in place: harmless empty folders.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async Task WriteTextAsync(MigrationReport report, TextWriter stdout)
    {
        if (!report.Needed)
        {
            await stdout.WriteLineAsync("nothing to migrate.");
            return;
        }

        var verb = report.DryRun ? "would create" : "created";
        foreach (var package in report.Packages)
        {
            var state = package.Created ? verb : "kept (a zip with that name already exists)";
            var missing = package.MissingSchemas.Count > 0 ? $"  missing schemas: {string.Join(", ", package.MissingSchemas)}" : string.Empty;
            await stdout.WriteLineAsync($"{package.File}: {state}  {package.Schemas.Count} schema(s), {package.Prompts.Count} prompt(s){missing}");
        }

        if (report.ConfigLibrary != null)
        {
            await stdout.WriteLineAsync($"{report.ConfigLibrary}: {verb}");
        }

        await stdout.WriteLineAsync($"{report.Sessions} session(s), {report.SuspendedRuns} suspended run(s) {(report.DryRun ? "would be moved" : "moved")} to the data folder.");
        if (report.LegacyDirectory != null)
        {
            await stdout.WriteLineAsync($"originals {(report.DryRun ? "would go" : "moved")} to {report.LegacyDirectory}");
        }

        if (report.EncryptedKeysPending)
        {
            await stdout.WriteLineAsync("API keys encrypted with the old scheme (enc:v1) were copied as they are: they work on this machine and user; re-encrypt them with 'package rekey' (phase P2).");
        }

        if (report.DryRun)
        {
            await stdout.WriteLineAsync("dry run: nothing was written.");
        }
    }
}
