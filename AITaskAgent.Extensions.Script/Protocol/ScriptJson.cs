using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Script.Protocol;

/// <summary>
/// The one way the host reads JSON that a script (or the worker on its behalf) produced. Strings that look like dates stay strings
/// (<see cref="DateParseHandling.None"/>: the default would turn an ISO-8601 string into a date and lose its format and offset), the
/// nesting is capped explicitly at <see cref="ScriptLimits.MaxJsonDepth"/>, and anything after the first value is rejected.
/// </summary>
internal static class ScriptJson
{
    /// <summary>Parses <paramref name="json"/> as one JSON value; throws <see cref="JsonReaderException"/> when it is not exactly one, or too deep.</summary>
    public static JToken Parse(string json)
    {
        using JsonTextReader reader = new(new StringReader(json))
        {
            DateParseHandling = DateParseHandling.None,
            MaxDepth = ScriptLimits.MaxJsonDepth,
        };
        JToken token = JToken.ReadFrom(reader);
        while (reader.Read())
        {
            if (reader.TokenType != JsonToken.Comment)
            {
                throw new JsonReaderException("unexpected content after the end of the JSON value.");
            }
        }

        return token;
    }

    /// <summary>Same as <see cref="Parse"/>, for a JSON array.</summary>
    public static JArray ParseArray(string json) => Parse(json) as JArray ?? throw new JsonReaderException("a JSON array was expected.");

    /// <summary>Same as <see cref="Parse"/>, for a JSON object.</summary>
    public static JObject ParseObject(string json) => Parse(json) as JObject ?? throw new JsonReaderException("a JSON object was expected.");
}
