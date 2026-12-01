using AITaskAgent.Core.Abstractions;
using Newtonsoft.Json;
using System.Reflection;

namespace WorkflowDesigner.Core.Catalog;

/// <summary>Kind of a container property: a list of steps or named lists of steps.</summary>
public enum ContainerKind
{
    /// <summary><c>List&lt;IStep&gt;</c> (<c>steps</c> of Group and Loop, <c>branches</c> of Parallel, <c>default</c> of Switch).</summary>
    List,

    /// <summary><c>Dictionary&lt;string, List&lt;IStep&gt;&gt;</c> (<c>cases</c> of Switch).</summary>
    Map
}

/// <summary>
/// Finds the container properties of a step type with the same rules as <c>YamlPipelineFactory</c> (whose detection is
/// private): public, publicly settable, not <c>[JsonIgnore]</c>, typed as a step list or a map of step lists, named in
/// camelCase or by <c>[JsonProperty]</c>. A test keeps both in step.
/// </summary>
public static class ContainerDetection
{
    /// <summary>Container properties of <paramref name="stepType"/> by YAML key, with the property they map to.</summary>
    public static IReadOnlyDictionary<string, (PropertyInfo Property, ContainerKind Kind)> Find(Type stepType)
    {
        ArgumentNullException.ThrowIfNull(stepType);

        Dictionary<string, (PropertyInfo, ContainerKind)> result = new(StringComparer.Ordinal);
        foreach (PropertyInfo property in stepType.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (property.SetMethod?.IsPublic != true || Attribute.IsDefined(property, typeof(JsonIgnoreAttribute)))
            {
                continue;
            }

            ContainerKind? kind = IsStepList(property.PropertyType) ? ContainerKind.List
                : IsStepMap(property.PropertyType) ? ContainerKind.Map
                : null;
            if (kind != null)
            {
                result[JsonName(property)] = (property, kind.Value);
            }
        }

        return result;
    }

    private static bool IsStepList(Type type)
        => type.IsGenericType
           && type.GetGenericArguments() is [Type item]
           && item == typeof(IStep)
           && type.IsAssignableFrom(typeof(List<IStep>));

    private static bool IsStepMap(Type type)
        => type.IsGenericType
           && type.GetGenericArguments() is [Type key, Type value]
           && key == typeof(string)
           && IsStepList(value)
           && type.IsAssignableFrom(typeof(Dictionary<string, List<IStep>>));

    private static string JsonName(PropertyInfo property)
        => property.GetCustomAttribute<JsonPropertyAttribute>()?.PropertyName
           ?? char.ToLowerInvariant(property.Name[0]) + property.Name[1..];
}
