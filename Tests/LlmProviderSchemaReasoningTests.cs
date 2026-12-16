using AITaskAgent.LLM.Configuration;
using Newtonsoft.Json.Linq;
using NJsonSchema;

namespace AITaskAgent.Tests;

/// <summary>The reasoning mark of a provider schema (<see cref="LlmProviderSchema.MarkReasoning"/>): one option per schema, its levels.</summary>
public sealed class LlmProviderSchemaReasoningTests
{
    private static JsonSchema Schema()
    {
        JsonSchema schema = LlmProviderSchema.Create("test");
        schema.AddOption("effort", JsonObjectType.String, "Effort.");
        schema.AddOption("think", JsonObjectType.Boolean, "Think.");
        schema.AddOption("budget", JsonObjectType.Integer, "Budget.");
        return schema;
    }

    [Fact]
    public void A_schema_without_a_mark_has_no_reasoning_option()
    {
        Assert.Null(LlmProviderSchema.ReasoningKeyOf(Schema()));
    }

    [Fact]
    public void Marking_with_levels_keeps_their_order_and_closed_adds_the_enum()
    {
        JsonSchema schema = Schema();
        JsonSchemaProperty open = schema.MarkReasoning("effort", ["low", "high"]);
        Assert.Equal("effort", LlmProviderSchema.ReasoningKeyOf(schema));
        Assert.Equal(["low", "high"], LlmProviderSchema.ReasoningLevelsOf(open));
        Assert.Empty(open.Enumeration);

        JsonSchemaProperty closed = Schema().MarkReasoning("effort", ["low", "medium", "high"], closed: true);
        Assert.Equal(["low", "medium", "high"], closed.Enumeration.Select(e => e!.ToString()));
    }

    [Fact]
    public void Marking_another_option_removes_the_previous_mark()
    {
        JsonSchema schema = Schema();
        schema.MarkReasoning("effort", ["low"]);
        schema.MarkReasoning("think");
        Assert.Equal("think", LlmProviderSchema.ReasoningKeyOf(schema));
        Assert.False(LlmProviderSchema.IsReasoning(schema.Properties["effort"]));
    }

    [Fact]
    public void A_boolean_offers_false_and_true_and_a_free_value_offers_nothing()
    {
        JsonSchema schema = Schema();
        Assert.Equal(["false", "true"], LlmProviderSchema.ReasoningLevelsOf(schema.MarkReasoning("think")));
        Assert.Empty(LlmProviderSchema.ReasoningLevelsOf(schema.MarkReasoning("budget")));
    }

    [Fact]
    public void An_unknown_key_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => Schema().MarkReasoning("nope"));
    }

    [Fact]
    public async Task The_mark_survives_the_json_of_the_schema()
    {
        JsonSchema schema = Schema();
        schema.MarkReasoning("effort", ["low", "high"]);
        JObject json = JObject.Parse(schema.ToJson());
        Assert.Equal(["low", "high"], json["properties"]!["effort"]![LlmProviderSchema.ReasoningKeyword]!.Values<string>());

        JsonSchema read = await JsonSchema.FromJsonAsync(schema.ToJson());
        Assert.Equal("effort", LlmProviderSchema.ReasoningKeyOf(read));
        Assert.Equal(["low", "high"], LlmProviderSchema.ReasoningLevelsOf(read.Properties["effort"]));
    }
}
