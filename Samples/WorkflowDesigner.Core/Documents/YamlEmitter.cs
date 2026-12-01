using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WorkflowDesigner.Core.Documents;

/// <summary>YAML emitted from a document and where each step landed in it.</summary>
public sealed record EmittedYaml(string Yaml, YamlLineMap LineMap);

/// <summary>
/// Writes a <see cref="WorkflowDocument"/> as YAML v2. Keys of a step always come in the same order: <c>id</c>,
/// <c>type</c>, <c>dependsOn</c>, <c>inputSchema</c>, <c>outputSchema</c>, the properties (in document order) and the
/// containers (in document order). <see cref="YamlReader"/> reads the result back into the same document.
/// </summary>
/// <remarks>
/// Strings are written plain only when that cannot change their meaning (a conservative character set, never a word or
/// number YAML would resolve to something else); multi-line strings become literal blocks (<c>|</c>, <c>|-</c> or
/// <c>|+</c> depending on the trailing line breaks) when a literal block can hold them exactly, and anything else is
/// double-quoted with escapes. Lists of scalars are written inline (<c>[a, b]</c>) when they fit in a line.
/// </remarks>
public static class YamlEmitter
{
    private const int Indent = 2;
    private const int MaxInlineWidth = 100;

    /// <summary>Emits <paramref name="document"/>.</summary>
    public static string Emit(WorkflowDocument document) => EmitWithMap(document).Yaml;

    /// <summary>Emits <paramref name="document"/> and returns the line of every step and of each of its keys.</summary>
    public static EmittedYaml EmitWithMap(WorkflowDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        Writer writer = new();
        writer.Line(0, "name: " + Scalar(document.Name ?? string.Empty));
        writer.StepList(0, "steps", document.Steps);
        return new EmittedYaml(writer.ToString(), writer.Map);
    }

    /// <summary>Emits a template as <c>template.yaml</c> (specification §7.1): <c>template</c>, <c>description</c>, <c>parameters</c>, <c>steps</c>.</summary>
    public static string EmitTemplate(TemplateDocument template) => EmitTemplateWithMap(template).Yaml;

    /// <summary>Emits a template and returns the line of every step.</summary>
    public static EmittedYaml EmitTemplateWithMap(TemplateDocument template)
    {
        ArgumentNullException.ThrowIfNull(template);

        Writer writer = new();
        writer.Line(0, "template: " + Scalar(template.Name ?? string.Empty));
        if (template.Description != null)
        {
            writer.Entry(0, "description", JsonValue.Create(template.Description));
        }

        if (template.Parameters is { Count: > 0 })
        {
            writer.Entry(0, "parameters", template.Parameters);
        }

        writer.StepList(0, "steps", template.Steps);
        return new EmittedYaml(writer.ToString(), writer.Map);
    }

    private sealed class Writer
    {
        private readonly StringBuilder _text = new();
        private int _lines;
        private string? _pendingPrefix;

        public YamlLineMap Map { get; } = new();

        /// <summary>Number of the line the next <see cref="Line"/> writes.</summary>
        private int NextLine => _lines + 1;

        public override string ToString() => _text.ToString();

        /// <summary>
        /// Writes a line at <paramref name="indent"/>. The first line of a sequence item that is a mapping or a list
        /// replaces its indentation with the pending dashes (<c>- id: a</c>, <c>- - x</c>).
        /// </summary>
        public void Line(int indent, string text)
        {
            if (_pendingPrefix is { } prefix)
            {
                _text.Append(prefix).Append(text);
                _pendingPrefix = null;
            }
            else
            {
                _text.Append(' ', indent).Append(text);
            }

            _text.Append('\n');
            _lines++;
        }

        private void EmptyLine()
        {
            _text.Append('\n');
            _lines++;
        }

        // ── Steps ────────────────────────────────────────────────────────────

        public void StepList(int indent, string key, List<StepNode> steps)
        {
            if (steps.Count == 0)
            {
                Line(indent, Key(key) + ": []");
                return;
            }

            Line(indent, Key(key) + ":");
            foreach (StepNode step in steps)
            {
                StartItem(indent + Indent);
                Step(indent + Indent + Indent, step);
            }
        }

        private void Step(int indent, StepNode step)
        {
            Dictionary<string, int> keyLines = new(StringComparer.Ordinal);
            int start = NextLine;

            void Entry(string key, JsonNode? value)
            {
                keyLines[key] = NextLine;
                MappingEntry(indent, key, value);
            }

            Entry("id", JsonValue.Create(step.Id ?? string.Empty));
            if (step.Type != null)
            {
                Entry("type", JsonValue.Create(step.Type));
            }

            if (step.DependsOn != null)
            {
                Entry("dependsOn", new JsonArray([.. step.DependsOn.Select(d => (JsonNode?)JsonValue.Create(d))]));
            }

            if (step.InputSchema != null)
            {
                Entry("inputSchema", JsonValue.Create(step.InputSchema));
            }

            if (step.OutputSchema != null)
            {
                Entry("outputSchema", JsonValue.Create(step.OutputSchema));
            }

            if (step.Hooks is { Count: > 0 })
            {
                JsonObject hooks = [];
                foreach ((string slot, string name) in step.Hooks)
                {
                    hooks[slot] = JsonValue.Create(name);
                }

                Entry("hooks", hooks);
            }

            if (step.Validators is { Count: > 0 })
            {
                Entry("validators", new JsonArray([.. step.Validators.Select(v => (JsonNode?)JsonValue.Create(v))]));
            }

            if (step.ResultValidators is { Count: > 0 })
            {
                Entry("resultValidators", new JsonArray([.. step.ResultValidators.Select(v => (JsonNode?)JsonValue.Create(v))]));
            }

            foreach ((string key, JsonNode? value) in step.Properties)
            {
                if (key == StepTimeout.Key && StepTimeout.TryGetSeconds(value, out long seconds))
                {
                    // Seconds in the document, a duration the framework converts in the YAML (what is not valid is written as it is: the validator reports it).
                    keyLines[key] = NextLine;
                    Line(indent, key + ": " + StepTimeout.Format(seconds));
                    continue;
                }

                Entry(key, value);
            }

            // Registered now so the step precedes its children in the map (pre-order); its end is known only later.
            YamlLineMap.StepSpan span = new(step.Id ?? string.Empty, start, _lines, keyLines);
            Map.Add(step, span);
            foreach ((string key, StepContainer container) in step.Containers ?? [])
            {
                keyLines[key] = NextLine;
                if (container.Steps != null)
                {
                    StepList(indent, key, container.Steps);
                }
                else if (container.Map!.Count == 0)
                {
                    Line(indent, Key(key) + ": {}");
                }
                else
                {
                    Line(indent, Key(key) + ":");
                    foreach ((string entry, List<StepNode> steps) in container.Map)
                    {
                        StepList(indent + Indent, entry, steps);
                    }
                }
            }

            span.EndLine = _lines;
        }

        // ── Values ───────────────────────────────────────────────────────────

        /// <summary><c>key: value</c> at <paramref name="indent"/>, nested blocks below it (a header of a template).</summary>
        public void Entry(int indent, string key, JsonNode? value) => MappingEntry(indent, key, value);

        /// <summary><c>key: value</c> at <paramref name="indent"/>, nested blocks below it.</summary>
        private void MappingEntry(int indent, string key, JsonNode? value)
        {
            string head = Key(key) + ":";
            switch (value)
            {
                case JsonObject obj when obj.Count > 0:
                    Line(indent, head);
                    foreach ((string childKey, JsonNode? child) in obj)
                    {
                        MappingEntry(indent + Indent, childKey, child);
                    }

                    break;

                case JsonArray array when array.Count > 0 && Inline(array) is not { } inline:
                    Line(indent, head);
                    foreach (JsonNode? item in array)
                    {
                        SequenceItem(indent + Indent, item);
                    }

                    break;

                default:
                    if (value is JsonValue text && LiteralBlock(text) is { } block)
                    {
                        Line(indent, head + " " + block.Header);
                        WriteBlock(indent + Indent, block);
                    }
                    else
                    {
                        Line(indent, head + " " + Inline(value));
                    }

                    break;
            }
        }

        /// <summary><c>- item</c> at <paramref name="indent"/>; a mapping or list item starts on the dash line.</summary>
        private void SequenceItem(int indent, JsonNode? item)
        {
            switch (item)
            {
                case JsonObject obj when obj.Count > 0:
                    StartItem(indent);
                    foreach ((string key, JsonNode? child) in obj)
                    {
                        MappingEntry(indent + Indent, key, child);
                    }

                    break;

                case JsonArray array when array.Count > 0 && Inline(array) == null:
                    StartItem(indent);
                    foreach (JsonNode? child in array)
                    {
                        SequenceItem(indent + Indent, child);
                    }

                    break;

                default:
                    if (item is JsonValue text && LiteralBlock(text) is { } block)
                    {
                        Line(indent, "- " + block.Header);
                        WriteBlock(indent + Indent, block);
                    }
                    else
                    {
                        Line(indent, "- " + Inline(item));
                    }

                    break;
            }
        }

        /// <summary>The next line starts a sequence item at <paramref name="indent"/> whose content goes two columns right.</summary>
        private void StartItem(int indent) => _pendingPrefix = (_pendingPrefix ?? new string(' ', indent)) + "- ";

        private void WriteBlock(int indent, Block block)
        {
            foreach (string line in block.Lines)
            {
                if (line.Length == 0)
                {
                    EmptyLine();
                }
                else
                {
                    Line(indent, line);
                }
            }

            for (int i = 0; i < block.ExtraEmptyLines; i++)
            {
                EmptyLine();
            }
        }
    }

    // ── Scalars ──────────────────────────────────────────────────────────────

    private sealed record Block(string Header, IReadOnlyList<string> Lines, int ExtraEmptyLines);

    /// <summary>
    /// A literal block for a multi-line string a literal block can hold exactly: no carriage returns or control
    /// characters, no whitespace-only lines, and a first line that does not start with a space; null otherwise.
    /// </summary>
    private static Block? LiteralBlock(JsonValue value)
    {
        if (value.GetValueKind() != JsonValueKind.String)
        {
            return null;
        }

        string text = value.GetValue<string>();
        if (!text.Contains('\n'))
        {
            return null;
        }

        int trailing = text.Length - text.TrimEnd('\n').Length;
        string body = text[..^trailing];
        if (body.Length == 0 || body.Any(c => c != '\n' && c != '\t' && IsSpecial(c)))
        {
            return null;
        }

        string[] lines = body.Split('\n');
        if (lines.Any(l => l.Length > 0 && string.IsNullOrWhiteSpace(l))
            || lines.First(l => l.Length > 0) is var first && (first[0] == ' ' || first[0] == '\t'))
        {
            return null;
        }

        string header = trailing switch { 0 => "|-", 1 => "|", _ => "|+" };
        return new Block(header, lines, Math.Max(0, trailing - 1));
    }

    /// <summary>A value on one line: a scalar, or an inline list of scalars; null for a non-empty object or a list that cannot be inline.</summary>
    private static string? Inline(JsonNode? value)
    {
        switch (value)
        {
            case null:
                return "null";

            case JsonObject obj:
                return obj.Count == 0 ? "{}" : null;

            case JsonArray array:
                if (array.Any(i => i is JsonObject { Count: > 0 } or JsonArray))
                {
                    return array.Count == 0 ? "[]" : null;
                }

                string inline = "[" + string.Join(", ", array.Select(Inline)) + "]";
                return inline.Length <= MaxInlineWidth || array.Count == 0 ? inline : null;

            case JsonValue scalar:
                return scalar.GetValueKind() switch
                {
                    JsonValueKind.String => Scalar(scalar.GetValue<string>()),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Null => "null",
                    _ => Number(scalar)
                };

            default:
                return Scalar(value.ToJsonString());
        }
    }

    private static string Number(JsonValue value)
    {
        string text = value.ToJsonString();
        // JSON numbers are YAML numbers, except for the rare exponent without sign/fraction forms; keep them numeric either way.
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? text : Scalar(text);
    }

    /// <summary>A mapping key: plain when safe, otherwise double-quoted.</summary>
    private static string Key(string key) => Scalar(key);

    /// <summary>A string as a single-line scalar: plain when that keeps it a string with the same text, else double-quoted.</summary>
    internal static string Scalar(string text) => IsPlainSafe(text) ? text : Quote(text);

    /// <summary>
    /// Plain words the engine's reader (YAML 1.2 core schema, as <c>YamlJson</c>) would not read as text. YAML 1.1's
    /// <c>yes</c>/<c>no</c>/<c>on</c>/<c>off</c> are text there, so they stay plain (<c>on:</c> is SwitchStep's key).
    /// </summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "null", "true", "false", "~"
    };

    private static bool IsPlainSafe(string text)
    {
        if (text.Length == 0 || Reserved.Contains(text) || !(char.IsLetter(text[0]) || text[0] == '_') || text[^1] == ' ')
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or ' ' or '(' or ')' or '+' or '@' or '$' or '=' or ';')
                || char.IsSurrogate(c) || IsSpecial(c))
            {
                return false;
            }
        }

        return true;
    }

    private static string Quote(string text)
    {
        StringBuilder sb = new(text.Length + 2);
        sb.Append('"');
        foreach (char c in text)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default:
                    if (IsSpecial(c))
                    {
                        sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        return sb.Append('"').ToString();
    }

    /// <summary>Characters YAML does not allow raw (C0/C1 controls, DEL, BOM, line/paragraph separators).</summary>
    private static bool IsSpecial(char c)
        => c < 0x20 || c == 0x7F || (c >= 0x80 && c <= 0x9F) || c == 0xFEFF || c == 0x2028 || c == 0x2029;
}
