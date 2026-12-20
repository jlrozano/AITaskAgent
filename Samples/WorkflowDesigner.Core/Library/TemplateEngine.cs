using NJsonSchema;
using NJsonSchema.Validation;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Core.Library;

/// <summary>What a template needs from the package it is inserted into, derived from its content (specification §7.5).</summary>
public sealed record TemplateRequirements
{
    /// <summary>LLM profiles named literally by a step's <c>profileName</c>.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("profiles")]
    public IReadOnlyList<string> Profiles { get; init; } = [];

    /// <summary>
    /// Parameters that take an LLM profile (<c>x-editor: profile</c>, or the former <c>x-editor: role</c>): the form offers the
    /// package's profiles.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("profileParameters")]
    public IReadOnlyList<string> ProfileParameters { get; init; } = [];

    /// <summary>Schemas named literally by <c>inputSchema</c> / <c>outputSchema</c> (copied from the template when it carries them).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("schemas")]
    public IReadOnlyList<string> Schemas { get; init; } = [];

    /// <summary>Prompt files of the template that a step uses as <c>systemPrompt</c> / <c>userPrompt</c>.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("prompts")]
    public IReadOnlyList<string> Prompts { get; init; } = [];

    /// <summary>Tools named by <c>tools</c>.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("tools")]
    public IReadOnlyList<string> Tools { get; init; } = [];
}

/// <summary>A value that does not fit the parameters of a template.</summary>
/// <param name="Parameter">The parameter (empty for a problem of the whole object).</param>
/// <param name="Message">What is wrong (Spanish, never a secret).</param>
public sealed record TemplateParameterError(
    [property: System.Text.Json.Serialization.JsonPropertyName("parameter")] string Parameter,
    [property: System.Text.Json.Serialization.JsonPropertyName("message")] string Message);

/// <summary>The values given to insert a template do not validate against its <c>parameters</c> (HTTP 422, <c>invalid_parameters</c>); nothing was inserted.</summary>
public sealed class TemplateParameterException(IReadOnlyList<TemplateParameterError> errors)
    : ArgumentException("Parámetros de la plantilla no válidos: " + string.Join(" ", errors.Select(e => e.Parameter.Length == 0 ? e.Message : $"{e.Parameter}: {e.Message}")))
{
    /// <summary>Each problem.</summary>
    public IReadOnlyList<TemplateParameterError> Errors { get; } = errors;
}

/// <summary>A template that cannot be saved or read (HTTP 422, <c>invalid_template</c>): ids, <c>dependsOn</c>, parameters or <c>${{ }}</c> references (§7.1).</summary>
public sealed class InvalidTemplateException(IReadOnlyList<string> errors)
    : ArgumentException("Plantilla no válida: " + string.Join(" ", errors))
{
    /// <summary>Each problem.</summary>
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>The selection to save as a template is not one step (with its subtree) or consecutive siblings of one list (HTTP 422).</summary>
public sealed class InvalidTemplateSelectionException(string message) : ArgumentException(message);

/// <summary>The parts of a template: parsing of <c>${{ params.x }}</c>, validation, requirements, substitution and id remapping (specification §7).</summary>
internal static partial class TemplateEngine
{
    /// <summary>Names a parameter cannot have: they are keys of a step.</summary>
    public static readonly IReadOnlySet<string> ReservedParameterNames = new HashSet<string>(StringComparer.Ordinal) { "id", "type", "steps" };

    [GeneratedRegex(@"\G\$\{\{\s*params\.([A-Za-z_][A-Za-z0-9_]*)\s*\}\}")]
    private static partial Regex ParamToken();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex ParameterName();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_.-]*$")]
    private static partial Regex PrefixName();

    /// <summary>True for a valid parameter name.</summary>
    public static bool IsParameterName(string name) => ParameterName().IsMatch(name) && !ReservedParameterNames.Contains(name);

    /// <summary>True for a valid instance prefix (a step id start).</summary>
    public static bool IsPrefix(string prefix) => PrefixName().IsMatch(prefix) && prefix.Length <= 60;

    /// <summary>A piece of text: literal or a reference to a parameter.</summary>
    public abstract record Part;

    /// <summary>Literal text (the escape <c>$${{</c> already turned into <c>${{</c>).</summary>
    public sealed record Literal(string Text) : Part;

    /// <summary>A <c>${{ params.name }}</c> reference.</summary>
    public sealed record Reference(string Name) : Part;

    /// <summary>
    /// Splits <paramref name="text"/> into literals and parameter references. <c>$${{</c> is the literal <c>${{</c>; any other
    /// <c>${{</c> that is not a well-formed <c>${{ params.name }}</c> is a problem (and stays literal).
    /// </summary>
    public static List<Part> Parse(string text, List<string>? problems = null)
    {
        List<Part> parts = [];
        System.Text.StringBuilder literal = new();
        int i = 0;
        while (i < text.Length)
        {
            if (string.CompareOrdinal(text, i, "$${{", 0, 4) == 0)
            {
                literal.Append("${{");
                i += 4;
                continue;
            }

            if (string.CompareOrdinal(text, i, "${{", 0, 3) == 0)
            {
                Match match = ParamToken().Match(text, i);
                if (match.Success)
                {
                    if (literal.Length > 0)
                    {
                        parts.Add(new Literal(literal.ToString()));
                        literal.Clear();
                    }

                    parts.Add(new Reference(match.Groups[1].Value));
                    i += match.Length;
                }
                else
                {
                    problems?.Add($"'${{{{' mal formado en «{Shorten(text, i)}»: se espera ${{{{ params.nombre }}}} (o $${{{{ para escribirlo literal).");
                    literal.Append("${{");
                    i += 3;
                }

                continue;
            }

            literal.Append(text[i++]);
        }

        if (literal.Length > 0)
        {
            parts.Add(new Literal(literal.ToString()));
        }

        return parts;
    }

    private static string Shorten(string text, int at)
    {
        string piece = text[at..Math.Min(text.Length, at + 30)].Replace('\n', ' ');
        return piece;
    }

    /// <summary>Escapes literal <c>${{</c> as <c>$${{</c> (what saving existing steps as a template does so they come back unchanged).</summary>
    public static string Escape(string text) => text.Replace("${{", "$${{", StringComparison.Ordinal);

    // ── Walking ──────────────────────────────────────────────────────────────

    /// <summary>Every string of a step (properties and their object keys, schema names, container map keys) with a description of where it is.</summary>
    public static IEnumerable<(string Where, string Text)> Strings(StepNode step)
    {
        foreach ((string key, JsonNode? value) in step.Properties)
        {
            foreach ((string where, string text) in Strings(value, $"{step.Id}.{key}"))
            {
                yield return (where, text);
            }
        }

        if (step.InputSchema != null)
        {
            yield return ($"{step.Id}.inputSchema", step.InputSchema);
        }

        if (step.OutputSchema != null)
        {
            yield return ($"{step.Id}.outputSchema", step.OutputSchema);
        }

        foreach ((string key, StepContainer container) in step.Containers ?? [])
        {
            if (container.Map != null)
            {
                foreach (string name in container.Map.Keys)
                {
                    yield return ($"{step.Id}.{key}", name);
                }
            }
        }
    }

    private static IEnumerable<(string Where, string Text)> Strings(JsonNode? node, string where)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach ((string key, JsonNode? value) in obj)
                {
                    yield return (where, key);
                    foreach ((string w, string t) in Strings(value, $"{where}.{key}"))
                    {
                        yield return (w, t);
                    }
                }

                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    foreach ((string w, string t) in Strings(item, where))
                    {
                        yield return (w, t);
                    }
                }

                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                yield return (where, value.GetValue<string>());
                break;
        }
    }

    /// <summary>A deep copy of a step (properties, schemas, containers).</summary>
    public static StepNode Clone(StepNode step) => new()
    {
        Id = step.Id,
        Type = step.Type,
        DependsOn = step.DependsOn == null ? null : [.. step.DependsOn],
        InputSchema = step.InputSchema,
        OutputSchema = step.OutputSchema,
        Hooks = step.Hooks == null ? null : new OrderedDictionary<string, string>(step.Hooks),
        Validators = step.Validators == null ? null : [.. step.Validators],
        ResultValidators = step.ResultValidators == null ? null : [.. step.ResultValidators],
        Properties = (JsonObject)step.Properties.DeepClone(),
        Containers = step.Containers == null ? null : CloneContainers(step.Containers)
    };

    private static OrderedDictionary<string, StepContainer> CloneContainers(OrderedDictionary<string, StepContainer> containers)
    {
        OrderedDictionary<string, StepContainer> copy = [];
        foreach ((string key, StepContainer container) in containers)
        {
            copy[key] = container.Steps != null
                ? StepContainer.FromList([.. container.Steps.Select(Clone)])
                : StepContainer.FromMap(CloneMap(container.Map!));
        }

        return copy;
    }

    private static OrderedDictionary<string, List<StepNode>> CloneMap(OrderedDictionary<string, List<StepNode>> map)
    {
        OrderedDictionary<string, List<StepNode>> copy = [];
        foreach ((string key, List<StepNode> steps) in map)
        {
            copy[key] = [.. steps.Select(Clone)];
        }

        return copy;
    }

    // ── Validation (§7.1) ────────────────────────────────────────────────────

    /// <summary>
    /// The problems of a template: ids (empty, with <c>/</c>, repeated), <c>dependsOn</c>, parameters (names, shape, a schema
    /// NJsonSchema cannot read, <c>required</c> naming undeclared parameters) and every <c>${{ }}</c> of the steps and the
    /// prompts (malformed, or naming a parameter that is not declared). Warnings: unused parameters and schemas the template
    /// names without carrying them.
    /// </summary>
    public static async Task<(List<string> Errors, List<string> Warnings)> ValidateAsync(
        TemplateDocument template, IReadOnlyDictionary<string, string> prompts, IReadOnlyCollection<string> bundledSchemas)
    {
        List<string> errors = [];
        List<string> warnings = [];
        if (template.Steps.Count == 0)
        {
            errors.Add("La plantilla no tiene ningún step.");
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (StepNode step in template.AllSteps())
        {
            if (string.IsNullOrWhiteSpace(step.Id))
            {
                errors.Add("Un step no tiene id.");
            }
            else if (step.Id.Contains('/'))
            {
                errors.Add($"El id '{step.Id}' no puede contener '/'.");
            }
            else if (!ids.Add(step.Id))
            {
                errors.Add($"El id '{step.Id}' está repetido: dentro de una plantilla los ids son únicos.");
            }

            if (step.DependsOn is { Count: > 0 })
            {
                errors.Add($"El step '{step.Id}' usa dependsOn: las plantillas no lo admiten (el orden es el de la lista).");
            }

            if (Parse(step.Id ?? string.Empty).Any(p => p is Reference) || (step.Id ?? string.Empty).Contains("${{", StringComparison.Ordinal)
                || (step.Type?.Contains("${{", StringComparison.Ordinal) ?? false))
            {
                errors.Add($"El id y el type de un step no admiten parámetros (step '{step.Id}').");
            }
        }

        HashSet<string> declared = new(StringComparer.Ordinal);
        if (template.Parameters != null)
        {
            await CheckParametersAsync(template.Parameters, declared, errors);
        }

        HashSet<string> used = new(StringComparer.Ordinal);
        void Scan(string where, string text)
        {
            List<string> problems = [];
            foreach (Part part in Parse(text, problems))
            {
                if (part is Reference reference)
                {
                    used.Add(reference.Name);
                    if (!declared.Contains(reference.Name))
                    {
                        errors.Add($"{where}: usa ${{{{ params.{reference.Name} }}}} pero la plantilla no declara el parámetro '{reference.Name}'.");
                    }
                }
            }

            errors.AddRange(problems.Select(p => $"{where}: {p}"));
        }

        foreach (StepNode step in template.AllSteps())
        {
            foreach ((string where, string text) in Strings(step))
            {
                Scan(where, text);
            }
        }

        foreach ((string name, string text) in prompts.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Scan($"prompts/{name}.md", text);
        }

        warnings.AddRange(declared.Where(d => !used.Contains(d)).Order(StringComparer.Ordinal).Select(d => $"El parámetro '{d}' no se usa en ningún step ni prompt."));
        HashSet<string> carried = new(bundledSchemas, StringComparer.OrdinalIgnoreCase);
        foreach (string schema in template.AllSteps().SelectMany(s => new[] { s.InputSchema, s.OutputSchema }).OfType<string>().Where(n => !n.Contains("${{", StringComparison.Ordinal)).Distinct().Order(StringComparer.Ordinal))
        {
            if (!carried.Contains(schema))
            {
                warnings.Add($"El schema '{schema}' no va dentro de la plantilla: tiene que existir en el paquete donde se inserte.");
            }
        }

        return (errors, warnings);
    }

    private static async Task CheckParametersAsync(JsonObject parameters, HashSet<string> declared, List<string> errors)
    {
        if (EnvironmentJsonGet(parameters, "type") is { } type && type != "object")
        {
            errors.Add("parameters debe ser un JSON Schema de tipo object.");
        }

        if (parameters["properties"] is JsonObject properties)
        {
            foreach ((string name, JsonNode? value) in properties)
            {
                if (!IsParameterName(name))
                {
                    errors.Add($"El parámetro '{name}' no es válido: usa letras, dígitos y '_' (sin empezar por dígito) y no puede llamarse id, type ni steps.");
                }
                else if (value is not JsonObject)
                {
                    errors.Add($"El parámetro '{name}' debe describirse con un objeto de JSON Schema.");
                }
                else
                {
                    declared.Add(name);
                }
            }
        }
        else if (parameters["properties"] != null)
        {
            errors.Add("parameters.properties debe ser un objeto.");
        }

        if (parameters["required"] is JsonArray required)
        {
            foreach (JsonNode? item in required)
            {
                if (item is not JsonValue v || !v.TryGetValue(out string? name) || !declared.Contains(name))
                {
                    errors.Add($"parameters.required nombra '{item?.ToJsonString()}', que no es un parámetro declarado.");
                }
            }
        }
        else if (parameters["required"] != null)
        {
            errors.Add("parameters.required debe ser una lista de nombres.");
        }

        if (errors.Count == 0)
        {
            try
            {
                _ = await JsonSchema.FromJsonAsync(parameters.ToJsonString());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"parameters no es un JSON Schema válido: {ex.Message}");
            }
        }
    }

    private static string? EnvironmentJsonGet(JsonObject obj, string key)
        => obj[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    // ── Requirements (§7.5) ──────────────────────────────────────────────────

    /// <summary>What the template needs from the package, derived from its content.</summary>
    public static TemplateRequirements Requirements(TemplateDocument template, IReadOnlyCollection<string> bundledPrompts)
    {
        SortedSet<string> profiles = new(StringComparer.Ordinal);
        SortedSet<string> schemas = new(StringComparer.Ordinal);
        SortedSet<string> prompts = new(StringComparer.Ordinal);
        SortedSet<string> tools = new(StringComparer.Ordinal);
        foreach (StepNode step in template.AllSteps())
        {
            if (StringProperty(step, "profileName") is { } profile && !HasReference(profile))
            {
                profiles.Add(profile);
            }

            foreach (string? schema in new[] { step.InputSchema, step.OutputSchema })
            {
                if (schema != null && !HasReference(schema))
                {
                    schemas.Add(schema);
                }
            }

            foreach (string key in new[] { "systemPrompt", "userPrompt" })
            {
                if (StringProperty(step, key) is { } prompt && bundledPrompts.Contains(prompt.Trim(), StringComparer.Ordinal))
                {
                    prompts.Add(prompt.Trim());
                }
            }

            if (step.Properties["tools"] is JsonArray array)
            {
                foreach (JsonNode? tool in array)
                {
                    if (tool is JsonValue v && v.TryGetValue(out string? name) && !string.IsNullOrWhiteSpace(name) && !HasReference(name))
                    {
                        tools.Add(name.Trim());
                    }
                }
            }
        }

        List<string> profileParameters = [];
        if (template.Parameters?["properties"] is JsonObject properties)
        {
            profileParameters = [.. properties.Where(p => p.Value is JsonObject o && EnvironmentJsonGet(o, "x-editor") is "profile" or "role").Select(p => p.Key)];
        }

        return new TemplateRequirements { Profiles = [.. profiles], ProfileParameters = profileParameters, Schemas = [.. schemas], Prompts = [.. prompts], Tools = [.. tools] };
    }

    private static bool HasReference(string text) => text.Contains("${{", StringComparison.Ordinal);

    /// <summary>The text of a step property, or null when it is absent or not text.</summary>
    public static string? StringProperty(StepNode step, string key)
        => step.Properties[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    // ── Parameters (§7.3) ────────────────────────────────────────────────────

    /// <summary>
    /// The values for inserting: those given, the <c>default</c> of the rest, validated against the template's JSON Schema. A
    /// parameter that is optional, has no default and was not given is left out (the returned absent set).
    /// </summary>
    /// <exception cref="TemplateParameterException">A value does not fit (wrong type, missing required, unknown parameter...).</exception>
    public static async Task<(Dictionary<string, JsonNode?> Values, HashSet<string> Absent)> ResolveParametersAsync(TemplateDocument template, JsonObject? given)
    {
        JsonObject properties = template.Parameters?["properties"] as JsonObject ?? [];
        List<TemplateParameterError> errors = [];
        foreach ((string name, _) in given ?? [])
        {
            if (!properties.ContainsKey(name))
            {
                errors.Add(new TemplateParameterError(name, "parámetro desconocido: la plantilla no lo declara."));
            }
        }

        JsonObject merged = [];
        Dictionary<string, JsonNode?> values = new(StringComparer.Ordinal);
        HashSet<string> absent = new(StringComparer.Ordinal);
        foreach ((string name, JsonNode? definition) in properties)
        {
            if (given?[name] is { } supplied)
            {
                merged[name] = supplied.DeepClone();
            }
            else if (definition is JsonObject def && def["default"] is { } fallback)
            {
                merged[name] = fallback.DeepClone();
            }
        }

        if (template.Parameters != null && errors.Count == 0)
        {
            JsonSchema schema = await JsonSchema.FromJsonAsync(template.Parameters.ToJsonString());
            foreach (ValidationError error in schema.Validate(merged.ToJsonString()))
            {
                string parameter = error.Property ?? string.Empty;
                errors.Add(new TemplateParameterError(parameter, Describe(error.Kind)));
            }
        }

        if (errors.Count > 0)
        {
            throw new TemplateParameterException(errors);
        }

        foreach ((string name, _) in properties)
        {
            if (merged[name] is { } value)
            {
                values[name] = value.DeepClone();
            }
            else
            {
                absent.Add(name);
            }
        }

        return (values, absent);
    }

    private static string Describe(ValidationErrorKind kind) => kind switch
    {
        ValidationErrorKind.PropertyRequired => "es obligatorio.",
        ValidationErrorKind.IntegerExpected => "debe ser un número entero.",
        ValidationErrorKind.NumberExpected => "debe ser un número.",
        ValidationErrorKind.StringExpected => "debe ser un texto.",
        ValidationErrorKind.BooleanExpected => "debe ser verdadero o falso.",
        ValidationErrorKind.ArrayExpected => "debe ser una lista.",
        ValidationErrorKind.ObjectExpected => "debe ser un objeto.",
        ValidationErrorKind.NumberTooSmall => "es menor que el mínimo.",
        ValidationErrorKind.NumberTooBig => "es mayor que el máximo.",
        ValidationErrorKind.StringTooShort => "es demasiado corto.",
        ValidationErrorKind.StringTooLong => "es demasiado largo.",
        ValidationErrorKind.PatternMismatch => "no cumple el formato esperado.",
        ValidationErrorKind.NotInEnumeration => "no es uno de los valores permitidos.",
        ValidationErrorKind.NoAdditionalPropertiesAllowed => "parámetro desconocido: la plantilla no lo declara.",
        _ => $"no es válido ({kind})."
    };

    // ── Substitution (§7.3) ──────────────────────────────────────────────────

    /// <summary>Replaces <c>${{ params.x }}</c> in texts and in the tree of a step; typed when the whole value is one reference.</summary>
    public sealed class Substituter(IReadOnlyDictionary<string, JsonNode?> values, ISet<string> absent, List<string> warnings)
    {
        private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

        /// <summary>The text with every reference replaced by its text form (an absent parameter is empty, with a warning).</summary>
        /// <exception cref="InvalidOperationException">A <c>${{</c> that is not a reference (cannot happen with a validated template).</exception>
        public string Text(string text)
        {
            List<string> problems = [];
            List<Part> parts = Parse(text, problems);
            if (problems.Count > 0)
            {
                throw new InvalidOperationException(problems[0]);
            }

            if (parts.Count == 1 && parts[0] is Literal only)
            {
                return only.Text;
            }

            System.Text.StringBuilder sb = new();
            foreach (Part part in parts)
            {
                switch (part)
                {
                    case Literal literal:
                        sb.Append(literal.Text);
                        break;
                    case Reference reference:
                        sb.Append(Render(reference.Name));
                        break;
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// The transformed node. A string that is exactly one reference becomes the parameter's JSON value with its type; when the
        /// parameter is absent the node is removed (false).
        /// </summary>
        public bool TryTransform(JsonNode? node, out JsonNode? result)
        {
            switch (node)
            {
                case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                    string text = value.GetValue<string>();
                    List<Part> parts = Parse(text);
                    if (parts is [Reference whole])
                    {
                        if (absent.Contains(whole.Name) || !values.TryGetValue(whole.Name, out JsonNode? typed) || typed == null)
                        {
                            result = null;
                            return false;
                        }

                        result = typed.DeepClone();
                        return true;
                    }

                    result = JsonValue.Create(Text(text));
                    return true;

                case JsonObject obj:
                    JsonObject copy = [];
                    foreach ((string key, JsonNode? child) in obj)
                    {
                        if (TryTransform(child, out JsonNode? transformed))
                        {
                            copy[Text(key)] = transformed;
                        }
                    }

                    result = copy;
                    return true;

                case JsonArray array:
                    JsonArray items = [];
                    foreach (JsonNode? item in array)
                    {
                        if (TryTransform(item, out JsonNode? transformed))
                        {
                            items.Add(transformed);
                        }
                    }

                    result = items;
                    return true;

                default:
                    result = node?.DeepClone();
                    return true;
            }
        }

        /// <summary>Transforms a step in place (and its children): properties, schema names and container map keys.</summary>
        public void Step(StepNode step)
        {
            JsonObject properties = [];
            foreach ((string key, JsonNode? value) in step.Properties)
            {
                if (TryTransform(value, out JsonNode? transformed))
                {
                    properties[key] = transformed;
                }
            }

            step.Properties = properties;
            step.InputSchema = step.InputSchema == null ? null : Text(step.InputSchema);
            step.OutputSchema = step.OutputSchema == null ? null : Text(step.OutputSchema);
            if (step.Containers != null)
            {
                OrderedDictionary<string, StepContainer> containers = [];
                foreach ((string key, StepContainer container) in step.Containers)
                {
                    if (container.Steps != null)
                    {
                        container.Steps.ForEach(Step);
                        containers[key] = container;
                    }
                    else
                    {
                        OrderedDictionary<string, List<StepNode>> map = [];
                        foreach ((string name, List<StepNode> steps) in container.Map!)
                        {
                            steps.ForEach(Step);
                            map[Text(name)] = steps;
                        }

                        containers[key] = StepContainer.FromMap(map);
                    }
                }

                step.Containers = containers;
            }
        }

        private string Render(string name)
        {
            if (absent.Contains(name) || !values.TryGetValue(name, out JsonNode? value) || value == null)
            {
                if (_warned.Add(name))
                {
                    warnings.Add($"El parámetro opcional '{name}' no tiene valor ni defecto: se ha insertado vacío dentro de un texto.");
                }

                return string.Empty;
            }

            return value is JsonValue scalar
                ? scalar.GetValueKind() == JsonValueKind.String ? scalar.GetValue<string>() : scalar.ToJsonString(WorkflowJson.Options)
                : value.ToJsonString(WorkflowJson.Options);
        }
    }

    // ── Ids (§7.4) ───────────────────────────────────────────────────────────

    /// <summary>
    /// Gives every step of <paramref name="steps"/> (pre-order, nested ones included) an id free in <paramref name="taken"/>:
    /// <c>prefix_id</c> when there is a prefix, then the smallest <c>_n</c> with n ≥ 2 that is free. Returns old id → new id and
    /// adds the new ids to <paramref name="taken"/>.
    /// </summary>
    public static Dictionary<string, string> RemapIds(IEnumerable<StepNode> steps, string? prefix, ISet<string> taken)
    {
        Dictionary<string, string> map = new(StringComparer.Ordinal);
        foreach (StepNode step in steps.SelectMany(s => s.SelfAndDescendants()))
        {
            string original = step.Id;
            string candidate = string.IsNullOrEmpty(prefix) ? original : $"{prefix}_{original}";
            string final = candidate;
            for (int n = 2; taken.Contains(final); n++)
            {
                final = $"{candidate}_{n.ToString(CultureInfo.InvariantCulture)}";
            }

            taken.Add(final);
            map[original] = final;
            step.Id = final;
        }

        return map;
    }

    // ── Identity of a template's content ─────────────────────────────────────

    /// <summary>
    /// SHA-256 (hex) of a template's content: every entry but the manifest, by name, with <c>template.yaml</c> replaced by
    /// <paramref name="normalizedYaml"/> (the template emitted with an empty name, so that formatting and the name do not count). It
    /// does not change when the template is renamed (the manifest and the <c>template:</c> key are out), only when its description,
    /// steps, parameters, layout, schemas or prompts do.
    /// </summary>
    public static string ContentHash(PackageContents contents, string normalizedYaml)
    {
        using System.Security.Cryptography.IncrementalHash hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach ((string name, byte[] bytes) in contents.Entries.Where(e => e.Key != PackageFormat.ManifestEntry).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(name + "\n"));
            hash.AppendData(System.Security.Cryptography.SHA256.HashData(name == PackageFormat.TemplateEntry ? System.Text.Encoding.UTF8.GetBytes(normalizedYaml) : bytes));
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}
