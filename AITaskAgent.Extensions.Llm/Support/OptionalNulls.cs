using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NJsonSchema;

namespace AITaskAgent.LLM.Support;

/// <summary>
/// Takes out of an answer the nulls that stand for a property left out. The strict structured output of some providers has no optional
/// properties, so a model writes null for the ones it does not use; read as it is, that null fails in a property that does not admit it
/// (a number, a value with a default) and in the validation against the schema.
/// </summary>
internal static class OptionalNulls
{
    /// <summary>
    /// <paramref name="json"/> without the properties that are null, that <paramref name="schema"/> does not require and whose own schema
    /// does not admit null. The same text when there is none, or when it is not JSON: whoever parses it tells what is wrong.
    /// </summary>
    public static string Remove(string json, JsonSchema? schema)
    {
        if (schema is null || !json.Contains("null", StringComparison.Ordinal))
        {
            return json;
        }

        try
        {
            using JsonTextReader reader = new(new StringReader(json))
            {
                DateParseHandling = DateParseHandling.None,   // a text that looks like a date stays as it was written
                FloatParseHandling = FloatParseHandling.Decimal,
                Culture = CultureInfo.InvariantCulture,
            };
            JToken answer = JToken.ReadFrom(reader);
            return RemoveFrom(answer, schema) ? answer.ToString(Formatting.None) : json;
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static bool RemoveFrom(JToken token, JsonSchema schema)
    {
        schema = schema.ActualSchema;
        bool removed = false;
        if (token is JArray items && schema.Item is { } item)
        {
            foreach (JToken one in items)
            {
                removed |= RemoveFrom(one, item);
            }
        }
        else if (token is JObject value)
        {
            foreach (JProperty property in value.Properties().ToArray())
            {
                if (!schema.Properties.TryGetValue(property.Name, out JsonSchemaProperty? own))
                {
                    if (schema.AdditionalPropertiesSchema is { } additional)
                    {
                        removed |= RemoveFrom(property.Value, additional);
                    }
                }
                else if (property.Value.Type != JTokenType.Null)
                {
                    removed |= RemoveFrom(property.Value, own);
                }
                else if (!schema.RequiredProperties.Contains(property.Name) && !own.IsNullable(SchemaType.JsonSchema))
                {
                    property.Remove();
                    removed = true;
                }
            }
        }

        return removed;
    }
}
