using Newtonsoft.Json.Linq;
using NJsonSchema;

namespace OpenAILLmService;

/// <summary>
/// A step's schema in the form the strict mode of structured outputs takes. That mode refuses the whole request (HTTP 400) unless every
/// object lists all its properties in <c>required</c> and closes itself with <c>additionalProperties: false</c>, so a property the step
/// leaves optional is sent as required and nullable: the model writes null where it would have left it out, and the step reads that null
/// as a property that did not come.
/// </summary>
internal static class StrictJsonSchema
{
    /// <summary>
    /// The schema to send and whether to ask for strict mode. A schema strict mode cannot express, like a dictionary or an object whose
    /// properties are not known, goes as it is and without it: the model is guided by the schema and not held to it.
    /// </summary>
    public static (JObject Schema, bool Strict) For(JsonSchema schema)
    {
        JObject original = JObject.Parse(schema.ToJson());
        JObject strict = (JObject)original.DeepClone();
        return Close(strict) ? (strict, true) : (original, false);
    }

    /// <summary>Closes a schema and the ones inside it. False when it cannot be done.</summary>
    private static bool Close(JObject schema)
    {
        // Refused by strict mode; it only says what a missing property is worth, and none will be missing.
        schema.Remove("default");

        JObject? properties = schema["properties"] as JObject;
        if (properties is not null || Admits(schema, "object"))
        {
            JToken? additional = schema["additionalProperties"];
            bool closed = additional is JValue { Type: JTokenType.Boolean, Value: false };
            if (schema["patternProperties"] is JObject { Count: > 0 } || additional is JObject || (properties is not { Count: > 0 } && !closed))
            {
                return false;
            }

            schema["additionalProperties"] = false;
            HashSet<string> required = [.. (schema["required"] as JArray ?? []).Select(r => (string)r!)];
            foreach (JProperty property in properties?.Properties() ?? [])
            {
                if (property.Value is not JObject own || !Close(own))
                {
                    return false;
                }

                if (!required.Contains(property.Name))
                {
                    property.Value = Nullable(own);
                }
            }

            schema["required"] = new JArray(properties?.Properties().Select(p => p.Name) ?? []);
        }

        return Inside(schema["items"]) && Inside(schema["anyOf"]) && Inside(schema["oneOf"]) && Inside(schema["allOf"])
            && Named(schema["definitions"]) && Named(schema["$defs"]);

        static bool Inside(JToken? token) => token switch
        {
            JObject one => Close(one),
            JArray several => several.OfType<JObject>().All(Close),
            _ => true,
        };

        static bool Named(JToken? token) => token is not JObject schemas || schemas.Properties().Select(p => p.Value).OfType<JObject>().All(Close);
    }

    /// <summary>The schema, admitting null too.</summary>
    private static JObject Nullable(JObject schema)
    {
        if (Admits(schema, "null"))
        {
            return schema;
        }

        if (schema["type"] is not { } type)
        {
            // A reference or a choice between schemas has no type to add null to.
            return new JObject { ["anyOf"] = new JArray(schema, new JObject { ["type"] = "null" }) };
        }

        schema["type"] = type is JArray several ? new JArray(several.Append("null")) : new JArray(type, "null");
        if (schema["enum"] is JArray values)
        {
            values.Add(JValue.CreateNull());
        }

        return schema;
    }

    private static bool Admits(JObject schema, string type)
        => schema["type"] is JArray several ? several.Any(t => (string?)t == type) : (string?)schema["type"] == type;
}
