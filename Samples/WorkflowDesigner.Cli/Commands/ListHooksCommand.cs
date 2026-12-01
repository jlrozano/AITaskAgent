using System.Text.Json;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;

namespace WorkflowDesigner.Cli.Commands;

/// <summary>
/// <c>list-hooks [--json]</c>: the named hooks and validators a step can bind (<c>hooks:</c>, <c>validators:</c>,
/// <c>resultValidators:</c>). The CLI registers none of its own, so the list is what the engine itself offers (usually nothing:
/// a host or an extension registers them).
/// </summary>
internal static class ListHooksCommand
{
    private static readonly OptionSpec[] Options = [new("json", false)];

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var parsed = CliArguments.Parse(args, Options);
        if (parsed.HelpRequested)
        {
            await stdout.WriteLineAsync(Help.ForCommand("list-hooks [--json]"));
            return ExitCodes.Success;
        }

        if (parsed.Positionals.Count != 0)
        {
            throw new UsageException("list-hooks takes no arguments.");
        }

        var hooks = new HookCatalog(new WorkflowDesignerOptions()).List();
        if (parsed.Has("json"))
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(hooks, new JsonSerializerOptions(WorkflowJson.Options) { WriteIndented = true }));
            return ExitCodes.Success;
        }

        if (hooks.Count == 0)
        {
            await stdout.WriteLineAsync("No hooks or validators are registered.");
            return ExitCodes.Success;
        }

        var width = hooks.Max(h => h.Name.Length);
        foreach (var hook in hooks)
        {
            await stdout.WriteLineAsync($"{hook.Name.PadRight(width)}  [{hook.Kind}]  {hook.Signature}  ({hook.Source}){(hook.Description != null ? "  " + hook.Description : string.Empty)}");
        }

        return ExitCodes.Success;
    }
}
