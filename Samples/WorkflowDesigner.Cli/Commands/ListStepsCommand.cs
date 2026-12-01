using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;

namespace WorkflowDesigner.Cli.Commands;

/// <summary><c>list-steps [--json]</c>: the step tags the engine registers, with description and containers.</summary>
internal static class ListStepsCommand
{
    private static readonly OptionSpec[] Options = [new("json", false), new("strict", false), new("data", true), new("nuget-cache", true), PluginSummary.Option];

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var parsed = CliArguments.Parse(args, Options);
        if (parsed.HelpRequested)
        {
            await stdout.WriteLineAsync(Help.ForCommand("list-steps [--json] [--plugins <dir>]... [--strict] [--data <dir>] [--nuget-cache <dir>]"));
            return ExitCodes.Success;
        }

        if (parsed.Positionals.Count != 0)
        {
            throw new UsageException("list-steps takes no arguments.");
        }

        // Only the catalog: no workspace is opened (and none is created).
        var options = CliHost.StandaloneOptions(parsed.GetAll("plugins"), parsed.Get("nuget-cache"), data: parsed.Get("data"));
        // The installed plugins load before the catalog is built (from --data or the default data folder, never from a source).
        var packageProblems = await PluginSupport.AttachAndLoadAsync(options, parsed.Get("data"), stderr);
        var stepCatalog = StepCatalog.Create(options);
        var catalog = stepCatalog.Catalog;

        // What could not be loaded goes to stderr; --strict turns it into a failure (the author's check in CI).
        // Steps the catalog could not describe (the plugin service's own problems are already counted in packageProblems).
        var pluginProblems = (catalog.PluginProblems ?? []).Where(p => p.Code == "step-describe-failed").ToList();
        foreach (var problem in pluginProblems)
        {
            await stderr.WriteLineAsync($"warning: step not described ({problem.Code}): {problem.Message} [{problem.Folder}]");
        }

        if (parsed.Has("strict") && (pluginProblems.Count > 0 || packageProblems > 0))
        {
            return ExitCodes.ValidationFailed;
        }

        if (parsed.Has("json"))
        {
            var steps = new JsonArray(catalog.Steps.Select(s => (JsonNode)new JsonObject
            {
                ["tag"] = s.Tag,
                ["plugin"] = s.Plugin == null ? null : JsonSerializer.SerializeToNode(s.Plugin, WorkflowJson.Options),
                ["description"] = s.Description,
                ["category"] = s.Category,
                ["containers"] = JsonSerializer.SerializeToNode(s.Containers, WorkflowJson.Options),
                ["structural"] = JsonSerializer.SerializeToNode(s.Structural, WorkflowJson.Options),
                ["hookSlots"] = JsonSerializer.SerializeToNode(s.HookSlots ?? [], WorkflowJson.Options)
            }).ToArray());
            await stdout.WriteLineAsync(steps.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = WorkflowJson.Options.Encoder }));
            return ExitCodes.Success;
        }

        var width = catalog.Steps.Max(s => s.Tag.Length);
        foreach (var step in catalog.Steps)
        {
            await stdout.WriteLineAsync($"{step.Tag.PadRight(width)}  [{step.Category}]  {step.Description}{(step.Plugin != null ? $"  (plugin {step.Plugin.Id})" : string.Empty)}");
            foreach (var container in step.Containers)
            {
                var execution = container.Execution == "parallel" ? ", parallel" : string.Empty;
                await stdout.WriteLineAsync($"{new string(' ', width)}    container '{container.Name}' ({container.Kind}{execution})");
            }

            if (step.HookSlots is { Count: > 0 } slots)
            {
                await stdout.WriteLineAsync($"{new string(' ', width)}    hook slots: {string.Join(", ", slots.Select(h => h.Name))}");
            }
        }

        return ExitCodes.Success;
    }
}
