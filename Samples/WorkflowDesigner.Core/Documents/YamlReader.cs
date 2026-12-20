using NJsonSchema;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Validation;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace WorkflowDesigner.Core.Documents;

/// <summary>A document read from YAML and where each of its steps lies in that YAML.</summary>
/// <param name="Document">The workflow.</param>
/// <param name="LineMap">Lines of the YAML (the same in <paramref name="Yaml"/>).</param>
/// <param name="Warnings">Remarks about what was read (a numeric <c>timeout</c> taken as seconds).</param>
/// <param name="Yaml">The text the engine can compile: the YAML read with each legacy numeric <c>timeout</c> rewritten in place
/// as a duration (no line moves); null when nothing was rewritten, so the text read is already that.</param>
public sealed record WorkflowReadResult(
    WorkflowDocument Document, YamlLineMap LineMap, IReadOnlyList<WorkflowWarning>? Warnings = null, string? Yaml = null)
{
    /// <summary>The YAML to hand to the engine for <paramref name="original"/>, the text that was read.</summary>
    public string YamlFor(string original) => Yaml ?? original;

    /// <summary>The remarks, empty when there are none.</summary>
    public IReadOnlyList<WorkflowWarning> AllWarnings => Warnings ?? [];
}

/// <summary>
/// Reads YAML v2 into a <see cref="WorkflowDocument"/> (architecture §3 and §4). Containers are told apart from
/// properties with the step type's container properties from the <see cref="StepCatalog"/>, as the factory does.
/// </summary>
/// <remarks>
/// Scalars follow the factory's rules (YAML 1.2 core schema): quoted and block scalars are strings; a plain scalar is
/// null, a boolean, an integer, a float or a string. A plain number or boolean written for a property the step declares
/// as text is kept as that text (<c>version: 1.10</c> stays <c>"1.10"</c>), which is what the factory would pass to the
/// step. Several documents (<c>---</c>) are merged as the factory merges them: steps concatenated, first non-empty name.
/// Comments and formatting are not kept. What the reader does not check (unknown types and properties, ids, schemas,
/// <c>dependsOn</c> targets) is left to <see cref="Validation.WorkflowValidator"/>.
/// </remarks>
public sealed partial class YamlReader(StepCatalog catalog)
{
    /// <summary>Text of the warning a numeric <c>timeout</c> gets.</summary>
    public const string LegacyTimeoutWarning = "timeout numérico interpretado como segundos; se reescribirá como duración";

    private const int MaxDepth = 64;
    private const int MaxNodes = 200_000;

    /// <summary>Reads <paramref name="yaml"/>.</summary>
    /// <exception cref="WorkflowYamlException">Malformed YAML or a document that does not have the v2 shape; every problem with its line.</exception>
    public WorkflowReadResult Read(string yaml)
    {
        (WorkflowDocument document, _, YamlLineMap map, List<WorkflowWarning> warnings, string? normalized) = ReadCore(yaml, template: false);
        return new WorkflowReadResult(document, map, warnings, normalized);
    }

    /// <summary>
    /// Reads a <c>template.yaml</c> (specification §7.1): the keys are <c>template</c> (the name, instead of a workflow's
    /// <c>name</c>, so that a template handed to the engine fails with an unknown key), <c>description</c>, <c>parameters</c>
    /// (a JSON Schema) and <c>steps</c>, which are read exactly as a workflow's. <c>${{ params.x }}</c> is plain text here;
    /// <see cref="Library.TemplateEngine"/> gives it meaning.
    /// </summary>
    /// <exception cref="WorkflowYamlException">Malformed YAML or a document that does not have the template shape.</exception>
    public TemplateReadResult ReadTemplate(string yaml)
    {
        (WorkflowDocument document, TemplateHeader header, YamlLineMap map, _, _) = ReadCore(yaml, template: true);
        return new TemplateReadResult(
            new TemplateDocument { Name = header.Name, Description = header.Description, Parameters = header.Parameters, Steps = document.Steps },
            map);
    }

    private sealed record TemplateHeader(string Name, string? Description, JsonObject? Parameters);

    private (WorkflowDocument Document, TemplateHeader Header, YamlLineMap Map, List<WorkflowWarning> Warnings, string? Normalized) ReadCore(string yaml, bool template)
    {
        ArgumentNullException.ThrowIfNull(yaml);

        Session session = new(catalog.Snapshot());
        string? description = null;
        JsonObject? parameters = null;
        YamlStream stream = [];
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlException ex)
        {
            throw new WorkflowYamlException([new WorkflowError($"Invalid YAML: {ex.Message}", (int)ex.Start.Line, (int)ex.Start.Column)]);
        }
        catch (ArgumentException ex)
        {
            throw new WorkflowYamlException([new WorkflowError($"Invalid YAML: {ex.Message} (a mapping repeats a key).")]);
        }

        WorkflowDocument document = new();
        bool any = false;
        foreach (YamlDocument yamlDocument in stream.Documents)
        {
            if (yamlDocument.RootNode is YamlScalarNode { Value: null or "" } empty && empty.Style == ScalarStyle.Plain)
            {
                continue;
            }

            any = true;
            if (yamlDocument.RootNode is not YamlMappingNode root)
            {
                session.Error("A workflow document must be a mapping with 'name' and 'steps'.", yamlDocument.RootNode);
                continue;
            }

            foreach ((YamlNode keyNode, YamlNode value) in root.Children)
            {
                switch (KeyOf(keyNode))
                {
                    case "description" when template:
                        if (value is not YamlScalarNode descriptionScalar)
                        {
                            session.Error("'description' must be text.", value);
                        }
                        else if (description == null && !IsNull(descriptionScalar))
                        {
                            description = descriptionScalar.Value ?? string.Empty;
                        }

                        break;

                    case "parameters" when template:
                        if (value is YamlScalarNode { Value: null or "" } emptyParameters && emptyParameters.Style == ScalarStyle.Plain)
                        {
                            break;
                        }

                        if (session.ToJson(value, 0, null) is JsonObject parameterSchema)
                        {
                            parameters = parameterSchema;
                        }
                        else
                        {
                            session.Error("'parameters' must be a JSON Schema object.", value);
                        }

                        break;

                    case "name" or "template" when KeyOf(keyNode) == (template ? "template" : "name"):
                        if (value is not YamlScalarNode nameScalar)
                        {
                            session.Error($"'{KeyOf(keyNode)}' must be text.", value);
                        }
                        else if (string.IsNullOrEmpty(document.Name) && !IsNull(nameScalar))
                        {
                            document.Name = nameScalar.Value ?? string.Empty;
                        }

                        break;

                    case "steps":
                        document.Steps.AddRange(session.ReadStepList(value, "the workflow"));
                        break;

                    default:
                        session.Error(
                            template
                                ? $"Unknown key '{KeyOf(keyNode)}' in a template. Valid keys: template, description, parameters, steps."
                                : $"Unknown key '{KeyOf(keyNode)}' in a workflow document. Valid keys: name, steps.",
                            keyNode);
                        break;
                }
            }
        }

        if (!any)
        {
            session.Errors.Add(new WorkflowError("The YAML contains no documents."));
        }

        return session.Errors.Count > 0
            ? throw new WorkflowYamlException(session.Errors)
            : (document, new TemplateHeader(document.Name, description, parameters), session.Map, session.Warnings, session.Normalize(yaml));
    }

    /// <summary>State of one read: errors, line map and the node budget.</summary>
    private sealed class Session(StepCatalog catalog)
    {
        private int _nodes;

        public List<WorkflowError> Errors { get; } = [];

        public YamlLineMap Map { get; } = new();

        public List<WorkflowWarning> Warnings { get; } = [];

        /// <summary>Plain integer <c>timeout</c> scalars to rewrite as durations: where they lie in the text and what replaces them.</summary>
        private readonly List<(int Start, int End, string Text)> _rewrites = [];

        /// <summary>The text with the legacy numeric timeouts written as durations; null when there were none.</summary>
        public string? Normalize(string yaml)
        {
            if (_rewrites.Count == 0)
            {
                return null;
            }

            System.Text.StringBuilder text = new(yaml);
            foreach ((int start, int end, string replacement) in _rewrites.OrderByDescending(r => r.Start))
            {
                text.Remove(start, end - start).Insert(start, replacement);
            }

            return text.ToString();
        }

        public void Error(string message, YamlNode? node, string? stepId = null)
            => Errors.Add(new WorkflowError(message, node == null ? null : (int)node.Start.Line, node == null ? null : (int)node.Start.Column, stepId));

        public List<StepNode> ReadStepList(YamlNode value, string owner)
        {
            if (value is not YamlSequenceNode sequence)
            {
                Error($"The steps of {owner} must be a list.", value);
                return [];
            }

            List<StepNode> steps = [];
            foreach (YamlNode item in sequence.Children)
            {
                if (ReadStep(item) is { } step)
                {
                    steps.Add(step);
                }
            }

            return steps;
        }

        private StepNode? ReadStep(YamlNode node)
        {
            if (node is not YamlMappingNode mapping)
            {
                Error("Each step must be a mapping with 'id' and 'type'.", node);
                return null;
            }

            Dictionary<string, YamlNode> byKey = new(StringComparer.Ordinal);
            foreach ((YamlNode key, YamlNode value) in mapping.Children)
            {
                byKey[KeyOf(key)] = value;
            }

            StepNode step = new() { Id = ScalarText(byKey.GetValueOrDefault("id")) ?? string.Empty };
            if (step.Id.Length == 0)
            {
                Error("A step has no 'id'. Every step needs a unique 'id'.", node);
            }

            step.Type = ScalarText(byKey.GetValueOrDefault("type"));
            StepCatalog.StepTypeInfo? info = step.Type != null ? catalog.Find(step.Type)
                : byKey.ContainsKey("steps") ? catalog.Find(null)
                : null;

            Dictionary<string, int> keyLines = new(StringComparer.Ordinal);
            Map.Add(step, new YamlLineMap.StepSpan(step.Id, (int)node.Start.Line, LastLine(mapping), keyLines));

            foreach ((YamlNode keyNode, YamlNode value) in mapping.Children)
            {
                string key = KeyOf(keyNode);
                keyLines[key] = (int)keyNode.Start.Line;

                switch (key)
                {
                    case "id":
                    case "type":
                        if (value is not YamlScalarNode)
                        {
                            Error($"'{key}' must be text.", value, step.Id);
                        }

                        break;

                    case "dependsOn":
                        step.DependsOn = ReadDependsOn(value, step.Id);
                        break;

                    case "inputSchema":
                        step.InputSchema = ReadSchemaName(value, key, step.Id);
                        break;

                    case "outputSchema":
                        step.OutputSchema = ReadSchemaName(value, key, step.Id);
                        break;

                    case "hooks":
                        step.Hooks = ReadHooks(value, step.Id);
                        break;

                    case "validators":
                        step.Validators = ReadNameList(value, key, step.Id);
                        break;

                    case "resultValidators":
                        step.ResultValidators = ReadNameList(value, key, step.Id);
                        break;

                    default:
                        if (info != null && info.Containers.TryGetValue(key, out ContainerKind kind))
                        {
                            step.Containers ??= [];
                            step.Containers[key] = kind == ContainerKind.List
                                ? StepContainer.FromList(ReadStepList(value, $"'{step.Id}.{key}'"))
                                : StepContainer.FromMap(ReadStepMap(value, step.Id, key));
                        }
                        else if (key == StepTimeout.Key)
                        {
                            step.Properties[key] = ReadTimeout(value, step.Id);
                        }
                        else
                        {
                            step.Properties[key] = ToProperty(value, info?.ParameterTypes.GetValueOrDefault(key) ?? JsonObjectType.None, step.Id);
                        }

                        break;
                }
            }

            // dependsOn on a nested step is kept: the compiler reports it with its line.
            return step;
        }

        private OrderedDictionary<string, List<StepNode>> ReadStepMap(YamlNode value, string id, string key)
        {
            OrderedDictionary<string, List<StepNode>> map = [];
            if (value is not YamlMappingNode mapping)
            {
                Error($"'{id}.{key}' must be a mapping of names to lists of steps.", value, id);
                return map;
            }

            foreach ((YamlNode entryKey, YamlNode entry) in mapping.Children)
            {
                map[KeyOf(entryKey)] = ReadStepList(entry, $"'{id}.{key}.{KeyOf(entryKey)}'");
            }

            return map;
        }

        private List<string>? ReadDependsOn(YamlNode value, string id)
        {
            if (value is YamlScalarNode scalar)
            {
                return IsNull(scalar) ? null : [scalar.Value!.Trim()];
            }

            if (value is YamlSequenceNode sequence && sequence.Children.All(c => c is YamlScalarNode s && !IsNull(s)))
            {
                return [.. sequence.Children.Select(c => ((YamlScalarNode)c).Value!.Trim())];
            }

            Error($"Step '{id}': 'dependsOn' must be a step id or a list of step ids.", value, id);
            return null;
        }

        private OrderedDictionary<string, string>? ReadHooks(YamlNode value, string id)
        {
            if (value is YamlScalarNode empty && IsNull(empty))
            {
                return null;
            }

            if (value is YamlMappingNode mapping
                && mapping.Children.All(c => c.Value is YamlScalarNode s && !IsNull(s)))
            {
                OrderedDictionary<string, string> hooks = [];
                foreach ((YamlNode slot, YamlNode name) in mapping.Children)
                {
                    hooks[KeyOf(slot)] = ((YamlScalarNode)name).Value!.Trim();
                }

                return hooks;
            }

            Error($"Step '{id}': 'hooks' must be a mapping of slot names to hook names.", value, id);
            return null;
        }

        private List<string>? ReadNameList(YamlNode value, string key, string id)
        {
            if (value is YamlScalarNode empty && IsNull(empty))
            {
                return null;
            }

            if (value is YamlSequenceNode sequence && sequence.Children.All(c => c is YamlScalarNode s && !IsNull(s)))
            {
                return [.. sequence.Children.Select(c => ((YamlScalarNode)c).Value!.Trim())];
            }

            Error($"Step '{id}': '{key}' must be a list of names.", value, id);
            return null;
        }

        private string? ReadSchemaName(YamlNode value, string key, string id)
        {
            if (value is YamlScalarNode scalar)
            {
                return IsNull(scalar) ? null : scalar.Value;
            }

            Error($"Step '{id}': '{key}' must be a schema name.", value, id);
            return null;
        }

        /// <summary>
        /// The <c>timeout</c> of a step as whole seconds: from a duration (<c>hh:mm:ss</c>) or from an integer, which is what
        /// older versions of the designer wrote (seconds; the framework cannot convert it, so the text for the engine gets a
        /// duration and a warning says the file will be rewritten). Anything else is kept as written for the validator to report.
        /// </summary>
        private JsonNode? ReadTimeout(YamlNode value, string id)
        {
            JsonNode? raw = ToJson(value, 0, id);
            if (value is YamlScalarNode scalar && StepTimeout.TryGetSeconds(raw, out long seconds) && scalar.Style == ScalarStyle.Plain
                && IntegerRegex().IsMatch(scalar.Value ?? string.Empty))
            {
                _rewrites.Add(((int)scalar.Start.Index, (int)scalar.Start.Index + (scalar.Value ?? string.Empty).Length, StepTimeout.Format(seconds)));
                Warnings.Add(new WorkflowWarning(LegacyTimeoutWarning, id));
                return JsonValue.Create(seconds);
            }

            if (raw is JsonValue node && node.TryGetValue(out string? duration) && StepTimeout.TryParseDuration(duration, out long parsed))
            {
                return JsonValue.Create(parsed);
            }

            return raw;
        }

        private JsonNode? ToProperty(YamlNode value, JsonObjectType declared, string id)
        {
            // A plain number or boolean where the step declares text: the factory passes the original text.
            if (declared.HasFlag(JsonObjectType.String) && value is YamlScalarNode scalar && scalar.Style == ScalarStyle.Plain && !IsNull(scalar))
            {
                return JsonValue.Create(scalar.Value ?? string.Empty);
            }

            return ToJson(value, 0, id);
        }

        internal JsonNode? ToJson(YamlNode node, int depth, string? id)
        {
            if (!node.Tag.IsEmpty && !node.Tag.IsNonSpecific && !node.Tag.Value.StartsWith("tag:yaml.org,2002:", StringComparison.Ordinal))
            {
                Error($"YAML tag '{node.Tag.Value}' is not supported: steps are mappings with 'id' and 'type'.", node, id);
                return null;
            }

            if (depth >= MaxDepth || ++_nodes > MaxNodes)
            {
                Error($"YAML nested deeper than {MaxDepth} levels or larger than {MaxNodes} nodes (aliases included).", node, id);
                return null;
            }

            switch (node)
            {
                case YamlMappingNode mapping:
                    JsonObject obj = [];
                    foreach ((YamlNode key, YamlNode value) in mapping.Children)
                    {
                        obj[KeyOf(key)] = ToJson(value, depth + 1, id);
                    }

                    return obj;

                case YamlSequenceNode sequence:
                    JsonArray array = [];
                    foreach (YamlNode child in sequence.Children)
                    {
                        array.Add(ToJson(child, depth + 1, id));
                    }

                    return array;

                case YamlScalarNode scalar:
                    return Scalar(scalar);

                default:
                    Error("Unsupported YAML node.", node, id);
                    return null;
            }
        }
    }

    // ── Scalars ──────────────────────────────────────────────────────────────

    /// <summary>The value of a scalar with the factory's rules (YAML 1.2 core schema).</summary>
    internal static JsonNode? Scalar(YamlScalarNode scalar)
    {
        string text = scalar.Value ?? string.Empty;
        bool explicitString = !scalar.Tag.IsEmpty && scalar.Tag.Value == "tag:yaml.org,2002:str";
        if (scalar.Style != ScalarStyle.Plain || explicitString)
        {
            return JsonValue.Create(text);
        }

        switch (text)
        {
            case "" or "~" or "null" or "Null" or "NULL":
                return null;
            case "true" or "True" or "TRUE":
                return JsonValue.Create(true);
            case "false" or "False" or "FALSE":
                return JsonValue.Create(false);
        }

        if (IntegerRegex().IsMatch(text) && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long integer))
        {
            return JsonValue.Create(integer);
        }

        if (FloatRegex().IsMatch(text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number))
        {
            return JsonValue.Create(number);
        }

        return JsonValue.Create(text);
    }

    private static bool IsNull(YamlScalarNode scalar) => scalar.Style == ScalarStyle.Plain && Scalar(scalar) == null;

    private static string KeyOf(YamlNode key) => key is YamlScalarNode scalar ? scalar.Value ?? string.Empty : key.ToString();

    /// <summary>Trimmed text of a non-null scalar, or null.</summary>
    private static string? ScalarText(YamlNode? node)
        => node is YamlScalarNode scalar && !IsNull(scalar) && !string.IsNullOrWhiteSpace(scalar.Value) ? scalar.Value.Trim() : null;

    /// <summary>
    /// Last line with content of a node. A block scalar ends after its line break (column 1 of the next line) and a
    /// block collection ends where the next token starts, so both are measured by their last scalar.
    /// </summary>
    private static int LastLine(YamlNode node) => node switch
    {
        YamlMappingNode mapping => mapping.Children.Count == 0 || mapping.Style == YamlDotNet.Core.Events.MappingStyle.Flow
            ? (int)node.End.Line
            : mapping.Children.Max(c => Math.Max(LastLine(c.Key), LastLine(c.Value))),
        YamlSequenceNode sequence => sequence.Children.Count == 0 || sequence.Style == YamlDotNet.Core.Events.SequenceStyle.Flow
            ? (int)node.End.Line
            : sequence.Children.Max(LastLine),
        _ => node.End.Column == 1 && node.End.Line > node.Start.Line ? (int)node.End.Line - 1 : (int)node.End.Line
    };

    [GeneratedRegex(@"^[-+]?[0-9]+$")]
    private static partial Regex IntegerRegex();

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$")]
    private static partial Regex FloatRegex();
}
