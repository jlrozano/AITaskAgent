using System.Text;
using System.Text.RegularExpressions;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// The paragraph that goes at the head of the system prompt when the configuration has hints: the equivalence between the tool names
/// the step's instructions use and the ones Claude Code has, where the files are, a note on the paths that are off limits, and the turn
/// budget. All of it comes from the settings; nothing about a project or a report is written here.
/// </summary>
internal static class ClaudeCodeHints
{
    /// <summary>
    /// The system prompt with the hint paragraph in front; unchanged when the settings carry no hints. With <see cref="ToolMode.InProcess"/> and
    /// <see cref="ClaudeCodeSettings.InProcessQualifyToolNames"/>, the tool names of the step's system prompt are written with their prefix first
    /// (<see cref="QualifyToolNames"/>).
    /// </summary>
    public static string Compose(ClaudeCodeSettings settings, string system)
    {
        if (settings.ToolMode == ToolMode.InProcess && settings.InProcessQualifyToolNames)
            system = QualifyToolNames(system, settings.InProcessToolNames.Where(n => !settings.ToolNameHints.ContainsKey(n)), settings.InProcessToolPrefix);
        var hint = Paragraph(settings);
        return hint.Length == 0 ? system : hint + "\n\n---\n\n" + system;
    }

    /// <summary>
    /// Writes each of <paramref name="names"/> found in <paramref name="text"/> with <paramref name="prefix"/> in front, so the instructions name the
    /// tools as the model sees them. Only the step's system prompt goes through here: the prompt carries data (code, history, page content) that
    /// must reach the model as it is.
    /// </summary>
    /// <remarks>
    /// Case-sensitive and whole-identifier: a name inside a longer identifier (<c>include_archived</c>), already prefixed, part of a path or a
    /// file name (<c>src/read_source.cs</c>) or followed by <c>.x</c> is left alone. A name with <c>_</c>, <c>-</c> or a digit is rewritten
    /// wherever it stands; a plain word (<c>include</c>, <c>search</c>) only between backticks, because in prose it is more likely an ordinary
    /// word than the tool. Known limit: a parameter written between backticks with the same name as a tool is rewritten too.
    /// </remarks>
    internal static string QualifyToolNames(string text, IEnumerable<string> names, string prefix)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        foreach (var name in names.Where(IsIdentifier).Distinct(StringComparer.Ordinal).OrderByDescending(n => n.Length))
        {
            if (!text.Contains(name, StringComparison.Ordinal))
                continue;
            var escaped = Regex.Escape(name);
            text = name.Any(c => c is '_' or '-' || char.IsAsciiDigit(c))
                ? Regex.Replace(text, @"(?<![A-Za-z0-9_\-./\\])" + escaped + @"(?![A-Za-z0-9_\-]|\.[A-Za-z0-9])", prefix + name, RegexOptions.CultureInvariant)
                : text.Replace("`" + name + "`", "`" + prefix + name + "`", StringComparison.Ordinal);
        }

        return text;
    }

    private static bool IsIdentifier(string name) =>
        name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static string Paragraph(ClaudeCodeSettings settings)
    {
        var inProcess = settings.ToolMode == ToolMode.InProcess;
        var usesTools = inProcess || settings.Tools.Count > 0 || settings.McpServers.Count > 0 || !string.IsNullOrWhiteSpace(settings.McpConfig);
        var text = new StringBuilder();
        if (inProcess && settings.ToolNameHints.Count == 0)
        {
            // One rule instead of a list: a step may carry many tools, and the prefix is the only difference.
            text.Append("Tool names. In this session every tool of these instructions is called `")
                .Append(settings.InProcessToolPrefix).Append("<name>`: when the instructions or the request mention a tool `name` without that prefix, call `")
                .Append(settings.InProcessToolPrefix).Append("name`, with the same parameters. A name without the prefix does not exist.\n");
        }

        if (settings.ToolNameHints.Count > 0)
        {
            text.Append("Tool names. The instructions below name tools of another environment. In this session they are called as follows ")
                .Append("(use the right-hand tool whenever the instructions mention the left-hand one; the parameters are those of the tool you have, not the ones the instructions describe):\n");
            foreach (var (stepName, sessionName) in settings.ToolNameHints.OrderBy(h => h.Key, StringComparer.Ordinal))
                text.Append("- `").Append(stepName).Append("` -> `").Append(sessionName).Append("`\n");
        }

        if (settings.AddDirs.Count > 0 && usesTools && (settings.ToolNameHints.Count > 0 || settings.DenyReadPaths.Count > 0))
        {
            text.Append("Where the files are: ").Append(string.Join(", ", settings.AddDirs.Select(d => "`" + d + "`")))
                .Append(". Paths in the instructions are relative to the first of them, and `.` as a search path means it: give the tools absolute paths under it.\n");
        }

        if (settings.DenyReadPaths.Count > 0 && usesTools)
        {
            text.Append("Some folders of the repository are out of scope (generated code, third-party libraries, excluded projects). ")
                .Append("They are blocked: a read of them is denied and searches leave them out. Do not look for ways around it, do not cite them, ")
                .Append("and do not count their absence as a finding.\n");
        }

        if (settings.VerifyHint && usesTools)
        {
            text.Append("Verification. The data and code excerpts in the request are leads, not evidence. Before you state a finding, open the code it refers to with your tools and confirm it, ")
                .Append("and look for the callers or sibling code the excerpt does not show. A report written from the excerpts alone, without opening any file, is not acceptable. ")
                .Append("Cite with the complete path relative to the repository root and the exact line range; never abbreviate a path with `...` or a bare file name.\n");
        }

        if (settings.TurnBudgetHint && usesTools && settings.MaxTurns > 0)
        {
            text.Append("Budget. You have at most ").Append(settings.MaxTurns)
                .Append(" model round trips in this session (each batch of tool calls costs one). Stop exploring in time and write the complete final answer before the budget runs out: ")
                .Append("an answer that is never written is worth nothing. Prefer a few well-aimed searches and wide reads over many small reads of the same file.\n");
        }

        return text.ToString().TrimEnd();
    }
}
