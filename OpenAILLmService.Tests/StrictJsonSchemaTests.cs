using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using AITaskAgent.Core.Execution;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using Newtonsoft.Json.Linq;
using NJsonSchema;

namespace OpenAILLmService.Tests;

/// <summary>
/// The strict mode of structured outputs answers HTTP 400 to a schema with a property that is not in <c>required</c>. A result type with a
/// nullable property, which the framework leaves out of it, could not be used with JsonSupport.
/// </summary>
public class StrictJsonSchemaTests
{
    private enum Level { Low, High }

    private sealed record Part
    {
        public string Name { get; init; } = "";
        public string? Note { get; init; }
    }

    private sealed record Answer
    {
        [Required] public string Title { get; init; } = "";
        [Description("Why.")] public string? Reason { get; init; }
        [DefaultValue(3)] public int Times { get; init; } = 3;
        public Level? Level { get; init; }
        public Part? Main { get; init; }
        public List<Part> Parts { get; init; } = [];
    }

    private sealed record WithMap
    {
        public string? Name { get; init; }
        public Dictionary<string, int> Counts { get; init; } = [];
    }

    private static LlmRequest Request(JsonSchema schema) => new()
    {
        Model = "test-model",
        Conversation = new ConversationContext(),
        ResponseFormat = new ResponseFormatOptions { Type = ResponseFormatType.JsonObject, JsonSchema = schema },
    };

    /// <summary>The format both protocols send, brought to the same shape.</summary>
    private static JObject[] Sent(JsonSchema schema) =>
    [
        (JObject)OpenAILlmService.BuildRequestBody(Request(schema))["response_format"]!["json_schema"]!,
        (JObject)OpenAIResponsesLlmService.BuildResponsesRequestBody(Request(schema))["text"]!["format"]!,
    ];

    [Fact]
    public void Every_property_is_required_and_the_optional_ones_admit_null()
    {
        foreach (JObject format in Sent(ResponseSchemaBuilder.Build<Answer>()!))
        {
            Assert.True((bool)format["strict"]!);
            JObject schema = (JObject)format["schema"]!;
            foreach (JObject node in schema.DescendantsAndSelf().OfType<JObject>().Where(n => n["properties"] is JObject && n["additionalProperties"] is not null))
            {
                Assert.Equal(((JObject)node["properties"]!).Properties().Select(p => p.Name), node["required"]!.Select(r => (string)r!));
                Assert.False((bool)node["additionalProperties"]!);
            }

            JToken properties = schema["properties"]!;
            Assert.Equal("string", (string?)properties["title"]!["type"]);
            Assert.Equal(["string", "null"], properties["reason"]!["type"]!.Select(t => (string)t!));
            Assert.Equal("Why.", (string?)properties["reason"]!["description"]);
            Assert.Equal(["integer", "null"], properties["times"]!["type"]!.Select(t => (string)t!));
            Assert.Null(properties["times"]!["default"]);
            Assert.Equal(["Low", "High", null], properties["level"]!["enum"]!.Select(t => (string?)t));
            Assert.Equal(["object", "null"], properties["main"]!["type"]!.Select(t => (string)t!));
            Assert.Equal(["string", "null"], properties["parts"]!["items"]!["properties"]!["note"]!["type"]!.Select(t => (string)t!));
        }
    }

    [Fact]
    public void The_schema_of_the_step_does_not_change()
    {
        JsonSchema schema = ResponseSchemaBuilder.Build<Answer>()!;
        string before = schema.ToJson();

        Sent(schema);

        Assert.Equal(before, schema.ToJson());
    }

    [Fact]
    public async Task A_schema_strict_mode_cannot_express_is_sent_as_it_is_and_without_it()
    {
        JsonSchema[] schemas =
        [
            ResponseSchemaBuilder.Build<WithMap>()!,
            await JsonSchema.FromJsonAsync("""{ "type": "object" }"""),
            await JsonSchema.FromJsonAsync("""{ "type": "object", "properties": { "free": { "type": "object" } } }"""),
        ];

        foreach (JsonSchema schema in schemas)
        {
            Assert.All(Sent(schema), format =>
            {
                Assert.False((bool)format["strict"]!);
                Assert.True(JToken.DeepEquals(JObject.Parse(schema.ToJson()), format["schema"]));
            });
        }
    }

    [Fact]
    public async Task A_schema_written_by_hand_is_closed_through_its_references()
    {
        JsonSchema schema = await JsonSchema.FromJsonAsync("""
            { "type": "object", "properties": { "a": { "type": "string" }, "b": { "$ref": "#/definitions/B" } }, "required": ["a"],
              "definitions": { "B": { "type": "object", "properties": { "c": { "type": ["integer", "null"] } } } } }
            """);

        foreach (JObject format in Sent(schema))
        {
            Assert.True((bool)format["strict"]!);
            JToken sent = format["schema"]!;
            Assert.Equal(["a", "b"], sent["required"]!.Select(r => (string)r!));
            Assert.Equal("null", (string?)sent["properties"]!["b"]!.SelectToken("anyOf[1].type"));
            Assert.Equal(["c"], sent["definitions"]!["B"]!["required"]!.Select(r => (string)r!));
            Assert.Equal(["integer", "null"], sent["definitions"]!["B"]!["properties"]!["c"]!["type"]!.Select(t => (string)t!));
        }
    }
}
