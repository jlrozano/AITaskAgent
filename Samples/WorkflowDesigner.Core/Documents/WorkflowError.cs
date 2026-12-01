using System.Text.Json.Serialization;

namespace WorkflowDesigner.Core.Documents;

/// <summary>A problem in a workflow, located in its YAML when possible (<c>{ message, line?, column?, stepId? }</c>).</summary>
/// <param name="Message">What is wrong, as the framework or the designer reports it.</param>
/// <param name="Line">1-based line in the YAML the error refers to (the emitted YAML for a document).</param>
/// <param name="Column">1-based column, when the source gives one.</param>
/// <param name="StepId">Id of the step the line belongs to (the innermost one).</param>
/// <param name="Code">Stable code of the failure when the problem has one (<c>secrets_locked</c>, <c>wrong_master_key</c>, ...); hosts decide on it, never on <paramref name="Message"/>.</param>
/// <param name="File">Other file than the workflow's YAML that <paramref name="Line"/> refers to (<c>csharp/shared.cs</c> of the package's C# unit); null for the YAML.</param>
/// <param name="CodeLine">For a C# step's code: the 1-based line inside the code (<paramref name="Line"/> is the YAML line, <paramref name="Column"/> the column in the code's line).</param>
public sealed record WorkflowError(
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("line")] int? Line = null,
    [property: JsonPropertyName("column")] int? Column = null,
    [property: JsonPropertyName("stepId")] string? StepId = null,
    [property: JsonPropertyName("code")] string? Code = null,
    [property: JsonPropertyName("file")] string? File = null,
    [property: JsonPropertyName("codeLine")] int? CodeLine = null);

/// <summary>The YAML could not be read into a <see cref="WorkflowDocument"/>.</summary>
public sealed class WorkflowYamlException(IReadOnlyList<WorkflowError> errors)
    : FormatException(errors.Count > 0 ? errors[0].Message : "Invalid workflow YAML.")
{
    /// <summary>Every problem found, with line and column.</summary>
    public IReadOnlyList<WorkflowError> Errors { get; } = errors;
}

/// <summary>
/// Where each step lies in a YAML text: the lines of its mapping and of each of its keys. Built by
/// <see cref="YamlEmitter"/> (exact) and by <see cref="YamlReader"/> (from the parser's marks).
/// </summary>
public sealed class YamlLineMap
{
    private readonly List<StepSpan> _spans = [];
    private readonly Dictionary<StepNode, StepSpan> _byNode = new(ReferenceEqualityComparer.Instance);

    /// <summary>A step's lines: <see cref="StartLine"/> (its <c>- id:</c> line) to <see cref="EndLine"/>, both 1-based.</summary>
    public sealed class StepSpan(string stepId, int startLine, int endLine, IReadOnlyDictionary<string, int> keyLines)
    {
        /// <summary>The step's id.</summary>
        public string StepId { get; } = stepId;

        /// <summary>First line of the step's mapping.</summary>
        public int StartLine { get; } = startLine;

        /// <summary>Last line of the step's mapping (children included).</summary>
        public int EndLine { get; internal set; } = endLine;

        /// <summary>Line of each key of the step's mapping.</summary>
        public IReadOnlyDictionary<string, int> KeyLines { get; } = keyLines;
    }

    /// <summary>Spans in document (pre-)order.</summary>
    public IReadOnlyList<StepSpan> Spans => _spans;

    internal void Add(StepNode node, StepSpan span)
    {
        _spans.Add(span);
        _byNode[node] = span;
    }

    /// <summary>Id of the innermost step whose lines contain <paramref name="line"/>, or null (for instance on <c>name:</c>).</summary>
    public string? StepAt(int line)
    {
        StepSpan? best = null;
        foreach (StepSpan span in _spans)
        {
            if (span.StartLine <= line && line <= span.EndLine && (best == null || span.StartLine >= best.StartLine))
            {
                best = span;
            }
        }

        return best?.StepId;
    }

    /// <summary>Line of <paramref name="key"/> in the first step with id <paramref name="stepId"/>, or of the step itself.</summary>
    public int? LineOf(string stepId, string? key = null)
    {
        StepSpan? span = _spans.FirstOrDefault(s => s.StepId == stepId);
        return span == null ? null : key != null && span.KeyLines.TryGetValue(key, out int line) ? line : span.StartLine;
    }

    /// <summary>Line of <paramref name="key"/> in <paramref name="node"/> (by reference), or of the step itself.</summary>
    public int? LineOf(StepNode node, string? key = null)
        => _byNode.TryGetValue(node, out StepSpan? span)
            ? key != null && span.KeyLines.TryGetValue(key, out int line) ? line : span.StartLine
            : null;
}
