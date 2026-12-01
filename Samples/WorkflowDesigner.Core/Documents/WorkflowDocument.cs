using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WorkflowDesigner.Core.Documents;

/// <summary>
/// A workflow as the designer edits it (architecture §4): the YAML v2 document with the structural keys of each step
/// split from its properties and its child steps. Serializes with System.Text.Json to the shared DTO
/// (<c>WorkflowDocumentDto</c>); see <see cref="WorkflowJson.Options"/>.
/// </summary>
public sealed class WorkflowDocument
{
    /// <summary>Pipeline name (<c>name:</c>).</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Top-level steps in declaration order.</summary>
    [JsonPropertyName("steps")]
    public List<StepNode> Steps { get; set; } = [];

    /// <summary>Every step of the document, nested ones included, in declaration (pre-)order.</summary>
    public IEnumerable<StepNode> AllSteps() => Steps.SelectMany(s => s.SelfAndDescendants());
}

/// <summary>One step of a <see cref="WorkflowDocument"/> (<c>StepNodeDto</c>).</summary>
public sealed class StepNode
{
    /// <summary>Step id, unique in the whole document and without <c>/</c>.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>Step tag; null is an implicit <c>GroupStep</c> (a step with <c>steps</c> and no <c>type</c>).</summary>
    [JsonPropertyName("type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; set; }

    /// <summary>Ids of the top-level steps this one runs after (top level only).</summary>
    [JsonPropertyName("dependsOn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? DependsOn { get; set; }

    /// <summary>Name of a workspace schema the step's input must match.</summary>
    [JsonPropertyName("inputSchema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InputSchema { get; set; }

    /// <summary>Name of a workspace schema the step's output must match.</summary>
    [JsonPropertyName("outputSchema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputSchema { get; set; }

    /// <summary>Hook slot -> registered hook name (<c>hooks:</c>, architecture §14); null when the step binds none.</summary>
    [JsonPropertyName("hooks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrderedDictionary<string, string>? Hooks { get; set; }

    /// <summary>Names of the semantic validators (<c>validators:</c>), in order; null when there are none.</summary>
    [JsonPropertyName("validators")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Validators { get; set; }

    /// <summary>Names of the result validators (<c>resultValidators:</c>, <c>schema:Name</c> included), in order; null when there are none.</summary>
    [JsonPropertyName("resultValidators")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ResultValidators { get; set; }

    /// <summary>Step properties that are not containers, by YAML key (camelCase), in document order.</summary>
    [JsonPropertyName("properties")]
    public JsonObject Properties { get; set; } = [];

    /// <summary>Child steps by container property (<c>steps</c>, <c>branches</c>, <c>cases</c>, <c>default</c>...).</summary>
    [JsonPropertyName("containers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrderedDictionary<string, StepContainer>? Containers { get; set; }

    /// <summary>This step and every step nested in its containers, in declaration (pre-)order.</summary>
    public IEnumerable<StepNode> SelfAndDescendants()
    {
        yield return this;
        foreach (StepNode child in Children().SelectMany(c => c.SelfAndDescendants()))
        {
            yield return child;
        }
    }

    /// <summary>Direct children of this step, in declaration order.</summary>
    public IEnumerable<StepNode> Children()
        => Containers?.Values.SelectMany(c => c.AllSteps()) ?? [];
}

/// <summary>
/// The value of a container property: a list of steps (<see cref="Steps"/>, kind <c>list</c>) or named lists of steps
/// (<see cref="Map"/>, kind <c>map</c>). On the wire it is a JSON array or a JSON object, as in the DTO.
/// </summary>
[JsonConverter(typeof(StepContainerJsonConverter))]
public sealed class StepContainer
{
    private StepContainer(List<StepNode>? steps, OrderedDictionary<string, List<StepNode>>? map)
    {
        Steps = steps;
        Map = map;
    }

    /// <summary>The steps of a list container; null for a map container.</summary>
    public List<StepNode>? Steps { get; }

    /// <summary>The named step lists of a map container; null for a list container.</summary>
    public OrderedDictionary<string, List<StepNode>>? Map { get; }

    /// <summary>True for a map container.</summary>
    public bool IsMap => Map != null;

    /// <summary>A list container.</summary>
    public static StepContainer FromList(List<StepNode> steps) => new(steps ?? throw new ArgumentNullException(nameof(steps)), null);

    /// <summary>A map container.</summary>
    public static StepContainer FromMap(OrderedDictionary<string, List<StepNode>> map) => new(null, map ?? throw new ArgumentNullException(nameof(map)));

    /// <summary>Every step directly in this container, in declaration order.</summary>
    public IEnumerable<StepNode> AllSteps() => Steps ?? Map!.Values.SelectMany(l => l);
}

/// <summary>Reads and writes a <see cref="StepContainer"/> as a JSON array (list) or object (map).</summary>
internal sealed class StepContainerJsonConverter : JsonConverter<StepContainer>
{
    public override StepContainer Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            return StepContainer.FromList(JsonSerializer.Deserialize<List<StepNode>>(ref reader, options) ?? []);
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            OrderedDictionary<string, List<StepNode>> map = [];
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string key = reader.GetString()!;
                reader.Read();
                map[key] = JsonSerializer.Deserialize<List<StepNode>>(ref reader, options) ?? [];
            }

            return StepContainer.FromMap(map);
        }

        throw new JsonException("A container must be an array of steps or an object of step arrays.");
    }

    public override void Write(Utf8JsonWriter writer, StepContainer value, JsonSerializerOptions options)
    {
        if (value.Steps != null)
        {
            JsonSerializer.Serialize(writer, value.Steps, options);
            return;
        }

        writer.WriteStartObject();
        foreach ((string key, List<StepNode> steps) in value.Map!)
        {
            writer.WritePropertyName(key);
            JsonSerializer.Serialize(writer, steps, options);
        }

        writer.WriteEndObject();
    }
}

/// <summary>Serializer settings for the Core's DTOs (camelCase, nulls omitted, relaxed escaping).</summary>
public static class WorkflowJson
{
    /// <summary>Web defaults plus omitted nulls; the DTOs also carry explicit property names.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Serializes <paramref name="value"/> with <see cref="Options"/>.</summary>
    public static string Serialize<T>(T value, bool indented = false)
        => JsonSerializer.Serialize(value, indented ? new JsonSerializerOptions(Options) { WriteIndented = true } : Options);

    /// <summary>Deserializes <paramref name="json"/> with <see cref="Options"/>.</summary>
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}
