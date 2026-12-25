using Newtonsoft.Json.Linq;

namespace AITaskAgent.Core.Execution;

/// <summary>
/// A data converter using Newtonsoft.Json to rehydrate raw storage objects into specific types.
/// Nothing in the framework calls it; it implements no interface.
/// </summary>
public class NewtonsoftJsonDataConverter
{
    /// <summary>
    /// Converts <paramref name="rawData"/> to <paramref name="targetType"/>: returned as is when it is already
    /// assignable, converted with <c>JToken.ToObject</c> when it is a <c>JToken</c>, and otherwise round-tripped
    /// through <c>JToken.FromObject</c>.
    /// </summary>
    /// <param name="rawData">The value to convert; null returns null.</param>
    /// <param name="targetType">The type to convert to.</param>
    /// <returns>The converted value, or null.</returns>
    public static object? Convert(object rawData, Type targetType)
    {
        if (rawData == null)
        {
            return null;
        }

        if (targetType.IsAssignableFrom(rawData.GetType()))
        {
            return rawData;
        }

        // If the upstream storage already provided a JToken, use ToObject directly
        if (rawData is JToken token)
        {
            return token.ToObject(targetType);
        }

        // Otherwise, round-trip through JToken to map arbitrary Dictionaries/POCOs to the target type
        return JToken.FromObject(rawData).ToObject(targetType);
    }
}
