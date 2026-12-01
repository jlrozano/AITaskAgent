using AITaskAgent.Core.Steps;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;

namespace WorkflowDesigner.Core.Catalog;

/// <summary>An argument of an <see cref="ExecStep"/> as written in the workflow; <see cref="Dynamic"/> when it carries a template (<c>{{</c>).</summary>
public sealed record ExecArgument(string Text, bool Dynamic);

/// <summary>
/// What an <see cref="ExecStep"/> of a workflow would run, as a reviewer has to see it: the literal executable, each argument
/// (dynamic ones marked), the working directory, the NAMES of the environment variables it sets (never their values) and whether
/// it inherits the host's whole environment. <c>stdin</c> is not part of it either.
/// </summary>
/// <param name="StepId">Id of the step.</param>
/// <param name="Executable">The executable, as written (a literal).</param>
/// <param name="Args">The arguments, in order.</param>
/// <param name="WorkingDirectory">The working directory as written; null when the step has none.</param>
/// <param name="WorkingDirectoryDynamic">True when <paramref name="WorkingDirectory"/> carries a template.</param>
/// <param name="EnvNames">Names of the variables the step sets, in alphabetical order.</param>
/// <param name="InheritsAllEnvironment">True for <c>inheritEnvironment: all</c>.</param>
public sealed record ExecCommand(
    string StepId,
    string Executable,
    IReadOnlyList<ExecArgument> Args,
    string? WorkingDirectory,
    bool WorkingDirectoryDynamic,
    IReadOnlyList<string> EnvNames,
    bool InheritsAllEnvironment)
{
    /// <summary>Number of arguments that carry a template.</summary>
    public int DynamicArgumentCount => Args.Count(a => a.Dynamic);
}

/// <summary>
/// Finds the <see cref="ExecStep"/>s of a workflow, nested ones included (containers, steps inserted from templates: whatever
/// <see cref="WorkflowDocument.AllSteps"/> reaches). Shared by the trust of the web host, the CLI's <c>package info</c> and the
/// warnings of <c>run</c>/<c>validate</c>.
/// </summary>
public static class ExecCommands
{
    /// <summary>The commands of <paramref name="document"/>, in document order.</summary>
    public static IReadOnlyList<ExecCommand> Find(WorkflowDocument? document, StepCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (document == null)
        {
            return [];
        }

        List<ExecCommand> commands = [];
        foreach (StepNode step in document.AllSteps())
        {
            if (catalog.Find(step.Type) is { } info && StepCatalog.IsExecStep(info.Type))
            {
                commands.Add(Describe(step));
            }
        }

        return commands;
    }

    private static ExecCommand Describe(StepNode step)
    {
        string? working = Text(step.Properties, "workingDirectory");
        List<ExecArgument> args = [];
        if (Get(step.Properties, "args") is JsonArray array)
        {
            foreach (JsonNode? item in array)
            {
                // A non-string item (a number the user typed) is rendered as text by the framework's reader.
                string text = item is JsonValue v ? v.TryGetValue(out string? s) ? s ?? string.Empty : v.ToJsonString() : item?.ToJsonString() ?? string.Empty;
                args.Add(new ExecArgument(text, IsTemplate(text)));
            }
        }

        string[] env = Get(step.Properties, "env") is JsonObject map ? [.. map.Select(p => p.Key).Order(StringComparer.Ordinal)] : [];
        bool all = string.Equals(Text(step.Properties, "inheritEnvironment"), ExecStep.InheritAll, StringComparison.OrdinalIgnoreCase);
        return new ExecCommand(step.Id, Text(step.Properties, "executable") ?? string.Empty, args, working, working != null && IsTemplate(working), env, all);
    }

    /// <summary>True when the text has a template expression, which is only known when the run renders it.</summary>
    public static bool IsTemplate(string text) => text.Contains("{{", StringComparison.Ordinal);

    private static JsonNode? Get(JsonObject properties, string key)
        => properties.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    private static string? Text(JsonObject properties, string key)
        => Get(properties, key) is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) ? s : null;
}
