using AITaskAgent.LLM.Support;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AITaskAgent.Agents;

/// <summary>
/// A workflow of <see cref="AgentCoordinatorOptions.WorkflowsDirectory"/>: a plan written beforehand, in the shape of a
/// YAML workflow of the framework, that the principal runs by name with <see cref="AgentToolNames.RunPlan"/>.
/// </summary>
/// <param name="Name">Its name: the <c>name</c> of the file, or the file name without its extension.</param>
/// <param name="Description">What it does, for the principal (the <c>description</c> of the file).</param>
/// <param name="Root">Its steps, as a sequence.</param>
/// <param name="File">The file it was read from.</param>
public sealed record AgentWorkflow(string Name, string Description, AgentPlanStep Root, string File);

/// <summary>
/// Reads the workflows of a directory: every <c>*.yaml</c> and <c>*.yml</c> file of it (not of its subdirectories) is
/// one workflow, with <c>name</c> (optional), <c>description</c> and <c>steps</c>; each step is an <c>AgentStep</c>
/// (<c>agent</c>, <c>task</c>), a <c>GroupStep</c> (<c>steps</c>) or a <c>ParallelStep</c> (<c>branches</c>), as in a
/// plan of the principal. A file that is not valid, or that has any other step type, is left out with a warning that
/// says why: one bad file does not take the others with it.
/// </summary>
public static partial class AgentWorkflowLoader
{
    private const int MaxFileCharacters = 256 * 1024;
    private const int MaxYamlDepth = 32;
    private static readonly string[] TopKeys = ["name", "description", "steps"];

    /// <summary>The workflows of <paramref name="directory"/>, sorted by name; none (with a warning) when it does not exist.</summary>
    /// <param name="directory">The directory.</param>
    /// <param name="logger">Where a file left out, or a missing directory, is reported.</param>
    public static IReadOnlyList<AgentWorkflow> Load(string directory, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        return Load(directory, warning => logger.LogWarning("{Warning}", warning));
    }

    /// <summary>As <see cref="Load(string, ILogger)"/>, with each warning handed to <paramref name="warn"/>.</summary>
    internal static IReadOnlyList<AgentWorkflow> Load(string directory, Action<string> warn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string folder = Path.GetFullPath(directory);
        if (!Directory.Exists(folder))
        {
            warn($"Agent workflows: the directory '{folder}' does not exist; no workflow is offered.");
            return [];
        }

        Dictionary<string, AgentWorkflow> workflows = new(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> files = Directory.EnumerateFiles(folder, "*.yaml").Concat(Directory.EnumerateFiles(folder, "*.yml"))
            .Order(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            if (!TryRead(file, out AgentWorkflow? workflow, out string? problem))
            {
                warn($"Agent workflows: '{file}' is left out: {problem}");
                continue;
            }

            if (!workflows.TryAdd(workflow!.Name, workflow))
            {
                warn($"Agent workflows: '{file}' is left out: the workflow '{workflow.Name}' is already defined by '{workflows[workflow.Name].File}'.");
            }
        }

        return [.. workflows.Values.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>One workflow file; false with the reason when it is not valid.</summary>
    public static bool TryRead(string file, out AgentWorkflow? workflow, out string? problem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        workflow = null;
        try
        {
            string text = File.ReadAllText(file, Encoding.UTF8);
            JObject document = MarkdownFrontmatter.ReadFields(text, MaxFileCharacters, MaxYamlDepth, (message, inner) => new FormatException(message, inner));
            return TryParse(document, Path.GetFileNameWithoutExtension(file), file, out workflow, out problem);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            problem = ex.Message.Replace("frontmatter", "workflow", StringComparison.Ordinal);
            return false;
        }
    }

    /// <summary>A workflow from its document (the YAML file read as JSON); false with the reason when it is not valid.</summary>
    internal static bool TryParse(JObject document, string defaultName, string file, out AgentWorkflow? workflow, out string? problem)
    {
        workflow = null;
        if (document.Properties().FirstOrDefault(p => !TopKeys.Contains(p.Name, StringComparer.Ordinal)) is { } unknown)
        {
            problem = $"'{unknown.Name}' is not a key of a workflow; it takes {string.Join(", ", TopKeys)}.";
            return false;
        }

        string name = document.Value<string>("name")?.Trim() is { Length: > 0 } given ? given : defaultName;
        if (!ValidName().IsMatch(name))
        {
            problem = $"'{name}' is not a valid workflow name: letters, digits, '-' and '_', starting with a letter or a digit.";
            return false;
        }

        if (!AgentPlanParser.TryParseSteps(document["steps"], out AgentPlanStep? root, out string? error))
        {
            problem = error;
            return false;
        }

        workflow = new AgentWorkflow(name, document.Value<string>("description")?.Trim() ?? string.Empty, root!, file);
        problem = null;
        return true;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidName();
}
