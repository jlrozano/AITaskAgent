using System.Collections.Concurrent;

namespace WorkflowDesignerWeb.Api;

/// <summary>
/// Logs the problems of a tool listing (a tool with the name of another, an MCP server that did not answer) once per process and message:
/// the listing runs for every open package and every validation, and a plugin that carries its own copy of FileTools would otherwise repeat one
/// line per tool each time. The listing itself (<c>GET /api/packages/{id}/tools</c>, the catalog's <c>pluginProblems</c>) still carries every
/// problem with its source; a repeat is only written at Debug level.
/// </summary>
public static class ToolProblemLog
{
    private static readonly ConcurrentDictionary<string, byte> Seen = new(StringComparer.Ordinal);

    /// <summary>Writes each problem the first time this process sees it (Information when it says it is informative, else Warning); later ones at Debug.</summary>
    public static void Write(ILogger logger, IEnumerable<string> problems)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(problems);
        foreach (var problem in problems)
        {
            var first = Seen.TryAdd(problem, 0);
            var level = !first ? LogLevel.Debug : problem.Contains("(informative", StringComparison.Ordinal) ? LogLevel.Information : LogLevel.Warning;
            logger.Log(level, "Tools: {Problem}", problem);
        }
    }
}
