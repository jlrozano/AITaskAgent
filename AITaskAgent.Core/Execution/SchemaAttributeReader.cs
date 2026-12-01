using Newtonsoft.Json;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;

namespace AITaskAgent.Core.Execution;

/// <summary>
/// The attributes of a property or an enum field that the schema builder reads, without running code of a foreign origin.
/// Reading an attribute with <see cref="MemberInfo.GetCustomAttributes(bool)"/> runs its constructor, and the classes of a package's unit
/// (or of the NuGet packages its lock names) may carry code in them. So the origin of the attribute <b>type</b> decides:
/// <list type="bullet">
/// <item>host (default load context, or no load context): the attribute is instantiated as it always was, derived classes included;</item>
/// <item>foreign (any other load context: the unit's own, collectible or not): nothing is instantiated. Only these types, by exact name, are read
/// from the metadata (<see cref="CustomAttributeData"/>) into an equivalent attribute of the host; any other attribute is ignored.</item>
/// </list>
/// </summary>
internal static class SchemaAttributeReader
{
    /// <summary>The attributes of <paramref name="member"/> that count for the schema.</summary>
    internal static IReadOnlyList<Attribute> Read(MemberInfo member)
    {
        IList<CustomAttributeData> data = member.GetCustomAttributesData();
        if (data.Count == 0)
        {
            return [];
        }

        if (!data.Any(d => !IsHostOrigin(d.AttributeType)))
        {
            // Nothing foreign: exactly what the builder always did.
            return [.. member.GetCustomAttributes(true).OfType<Attribute>()];
        }

        List<Attribute> result = [];
        foreach (CustomAttributeData item in data)
        {
            Attribute? attribute = IsHostOrigin(item.AttributeType) ? Instantiate(item) : FromMetadata(item);
            if (attribute != null)
            {
                result.Add(attribute);
            }
        }

        return result;
    }

    /// <summary>True when the attribute type lives in the default load context (or in none): the host's own code, the framework's or a plugin's.</summary>
    internal static bool IsHostOrigin(Type attributeType)
    {
        AssemblyLoadContext? context = AssemblyLoadContext.GetLoadContext(attributeType.Assembly);
        return context == null || context == AssemblyLoadContext.Default;
    }

    // ── Host attributes of a member that also carries foreign ones: built one by one from their metadata ──

    private static Attribute? Instantiate(CustomAttributeData data)
    {
        try
        {
            ParameterInfo[] parameters = data.Constructor.GetParameters();
            object?[] args = new object?[parameters.Length];
            for (int i = 0; i < args.Length; i++)
            {
                args[i] = ToValue(data.ConstructorArguments[i]);
            }

            Attribute attribute = (Attribute)data.Constructor.Invoke(args);
            foreach (CustomAttributeNamedArgument named in data.NamedArguments)
            {
                object? value = ToValue(named.TypedValue);
                if (named.MemberInfo is PropertyInfo property)
                {
                    property.SetValue(attribute, value);
                }
                else if (named.MemberInfo is FieldInfo field)
                {
                    field.SetValue(attribute, value);
                }
            }

            return attribute;
        }
        catch
        {
            // A host attribute that cannot be rebuilt from its metadata is left out of the schema (never falls back to reading it by instance:
            // that would run the foreign ones too).
            return null;
        }
    }

    private static object? ToValue(CustomAttributeTypedArgument argument)
    {
        if (argument.Value is IReadOnlyCollection<CustomAttributeTypedArgument> elements)
        {
            Type elementType = argument.ArgumentType.GetElementType() ?? typeof(object);
            Array array = Array.CreateInstance(elementType, elements.Count);
            int index = 0;
            foreach (CustomAttributeTypedArgument element in elements)
            {
                array.SetValue(ToValue(element), index++);
            }

            return array;
        }

        return argument.ArgumentType.IsEnum && argument.Value != null
            ? Enum.ToObject(argument.ArgumentType, argument.Value)
            : argument.Value;
    }

    // ── Foreign attributes: only these types, by exact name, and only from metadata ──

    private static Attribute? FromMetadata(CustomAttributeData data)
    {
        try
        {
            IList<CustomAttributeTypedArgument> args = data.ConstructorArguments;
            switch (data.AttributeType.FullName)
            {
                case "Newtonsoft.Json.JsonPropertyAttribute":
                {
                    JsonPropertyAttribute property = args.Count > 0 && args[0].Value is string name ? new JsonPropertyAttribute(name) : new JsonPropertyAttribute();
                    if (Named(data, "PropertyName") is string named)
                    {
                        property.PropertyName = named;
                    }

                    return property;
                }

                case "System.ComponentModel.DescriptionAttribute":
                    return new DescriptionAttribute(args.Count > 0 ? args[0].Value as string ?? string.Empty : string.Empty);

                case "System.ComponentModel.DefaultValueAttribute":
                    // Only its presence matters (it makes the property optional): the value is not read.
                    return new DefaultValueAttribute((object?)null);

                case "System.ComponentModel.DataAnnotations.RangeAttribute":
                    return Range(args);

                case "System.ComponentModel.DataAnnotations.StringLengthAttribute":
                {
                    StringLengthAttribute length = new(Convert.ToInt32(args[0].Value, CultureInfo.InvariantCulture));
                    if (Named(data, "MinimumLength") is { } minimum)
                    {
                        length.MinimumLength = Convert.ToInt32(minimum, CultureInfo.InvariantCulture);
                    }

                    return length;
                }

                case "System.ComponentModel.DataAnnotations.MinLengthAttribute":
                    return new MinLengthAttribute(Convert.ToInt32(args[0].Value, CultureInfo.InvariantCulture));

                case "System.ComponentModel.DataAnnotations.MaxLengthAttribute":
                    return new MaxLengthAttribute(Convert.ToInt32(args[0].Value, CultureInfo.InvariantCulture));

                case "System.ComponentModel.DataAnnotations.RegularExpressionAttribute":
                    return new RegularExpressionAttribute((string)args[0].Value!);

                case "System.ComponentModel.DataAnnotations.EmailAddressAttribute":
                    return new EmailAddressAttribute();

                case "System.ComponentModel.DataAnnotations.UrlAttribute":
                    return new UrlAttribute();

                case "System.ComponentModel.DataAnnotations.RequiredAttribute":
                    return new RequiredAttribute();

                default:
                    return null;
            }
        }
        catch
        {
            // A malformed use of a known attribute (wrong argument shape) is ignored like an unknown one.
            return null;
        }
    }

    private static object? Named(CustomAttributeData data, string name)
        => data.NamedArguments.Where(n => n.MemberName == name).Select(n => n.TypedValue.Value).FirstOrDefault();

    private static RangeAttribute? Range(IList<CustomAttributeTypedArgument> args)
    {
        if (args.Count == 2)
        {
            if (args[0].Value is int minInt && args[1].Value is int maxInt)
            {
                return new RangeAttribute(minInt, maxInt);
            }

            if (args[0].Value is double minDouble && args[1].Value is double maxDouble)
            {
                return new RangeAttribute(minDouble, maxDouble);
            }

            return null;
        }

        if (args.Count == 3 && args[0].Value is Type operand && IsHostOrigin(operand)
            && args[1].Value is string minimum && args[2].Value is string maximum)
        {
            // The limits are text: parsed with the invariant culture, never with the one of the machine.
            return new RangeAttribute(operand, minimum, maximum) { ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true };
        }

        return null;
    }
}
