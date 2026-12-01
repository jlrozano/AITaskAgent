using AITaskAgent.Core.Hooks;
using AITaskAgent.Script.Validators;
using System.Reflection;
using System.Runtime.CompilerServices;
using WorkflowDesigner.Core.Catalog;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// The structured shape of a <c>hooks:</c> slot (return type, parameters, whether the package's C# unit can reference its types), so the
/// designer can write a method that binds to the slot without parsing <see cref="HookSignatures.Describe"/>, which drops nullable
/// annotations, tuple element names and namespaces.
/// </summary>
internal static class HookStubs
{
    // `global using` of the generated unit (AITaskAgent.Extensions.CSharp, CSharpUnitCompiler.Usings): a type in one of these is written by its simple name.
    private static readonly HashSet<string> UnitNamespaces = new(StringComparer.Ordinal)
    {
        "System", "System.Collections.Generic", "System.Linq", "System.Threading", "System.Threading.Tasks",
        "Newtonsoft.Json", "Newtonsoft.Json.Linq",
        "AITaskAgent.Core.Abstractions", "AITaskAgent.Core.Models", "AITaskAgent.Core.Hooks", "AITaskAgent.CSharp",
    };

    // Assemblies a hook signature can reach from the unit: those of the framework's allowlist (UnitReferences.Allowed) plus the host
    // assemblies the designer adds (UnitHostReferences: the LLM extension); a type anywhere else does not compile there.
    private static readonly HashSet<string> UnitAssemblies = new(["AITaskAgent.Abstractions", "AITaskAgent.Core", "Newtonsoft.Json", .. UnitHostReferences.AssemblyNames], StringComparer.Ordinal);

    /// <summary>
    /// A slot's DTO, in the form the designer writes: for an around slot the "after" form (<c>Task Name(TArgs args)</c>, no <c>next</c>), for the
    /// others the property's delegate. A delegate that is not <c>Func</c>/<c>Action</c>/<c>HookAround</c>-shaped still gets its <c>Invoke</c>
    /// parameters. Also what JavaScript can do with it (<see cref="JsHookSlots"/>) and its help topic.
    /// </summary>
    public static HookSlotDto Describe(Type stepType, HookSlot slot)
    {
        string signature = HookSignatures.Describe(slot.AfterType ?? slot.DelegateType);
        string? jsUnsupported = JsHookSlots.Unsupported(slot);
        HookSlotDto Basic(HookSlotDto dto) => dto with
        {
            Signatures = [.. slot.AcceptedTypes.Select(HookSignatures.Describe)],
            Languages = jsUnsupported == null ? ["csharp", "javascript"] : ["csharp"],
            JsUnsupported = jsUnsupported,
            JsHeader = jsUnsupported == null && slot.ArgsType is { } args ? HookDocs.JsHeader(args) : null,
            JsMembers = jsUnsupported == null && slot.ArgsType is { } members ? HookDocs.JsMembers(members) : null,
            Help = HelpTopics.ForSlot(slot.Name),
        };

        try
        {
            Type hooksType = HookSlots.HooksTypeFor(stepType);
            PropertyInfo? property = hooksType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(p => string.Equals(p.Name, slot.Name, StringComparison.OrdinalIgnoreCase));
            MethodInfo? invoke = slot.DelegateType.GetMethod("Invoke");
            if (property is null || invoke is null)
            {
                return Basic(new HookSlotDto(slot.Name, signature, slot.Description));
            }

            Queue<string?> tupleNames = new(property.GetCustomAttribute<TupleElementNamesAttribute>()?.TransformNames ?? []);
            Node root = Node.From(new NullabilityInfoContext().Create(property), tupleNames);
            Node[] arguments = root.Arguments;
            bool reachable = true;
            string returnType;
            HookParameterDto[] parameters;
            if (slot.AfterType != null)
            {
                // The after form of HookAround<TArgs, T>: Task Name(TArgs args).
                parameters = [new HookParameterDto(Render(arguments[0], ref reachable), "args")];
                returnType = "Task";
            }
            else
            {
                MethodInfo definition = slot.DelegateType.IsGenericType
                    ? slot.DelegateType.GetGenericTypeDefinition().GetMethod("Invoke")!
                    : invoke;
                string Write(Type declared) => Render(Substitute(declared, arguments), ref reachable);

                string[] parameterTypes = [.. definition.GetParameters().Select(p => Write(p.ParameterType))];
                returnType = Write(definition.ReturnType);
                parameters = [.. definition.GetParameters().Select((p, i) => new HookParameterDto(parameterTypes[i], ParameterName(p)))];
            }

            string? header = slot.ArgsType is { } argsType ? HookDocs.CSharpHeader(argsType) : null;
            return Basic(new HookSlotDto(slot.Name, signature, slot.Description, returnType, parameters, reachable, header));
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            // A shape this writer does not know: the slot is still listed (the client falls back to the text signature).
            return Basic(new HookSlotDto(slot.Name, signature, slot.Description));
        }
    }

    // `Func<T, R>.Invoke(T arg)`, `Action<T>.Invoke(T obj)`: placeholders of the BCL; a hook method says `args`, as the framework's own delegates do.
    private static string ParameterName(ParameterInfo parameter)
        => parameter.Name is null or "arg" or "arg1" or "obj" ? "args" : parameter.Name;

    /// <summary>A type with its nullability and generic arguments, built from reflection or by replacing generic parameters.</summary>
    private sealed record Node(Type Type, bool Nullable, Node[] Arguments, string?[]? TupleNames = null)
    {
        /// <summary>Reads the tree of <paramref name="info"/>; the element names of tuples are assigned in pre-order (the order of <c>TupleElementNamesAttribute</c>).</summary>
        public static Node From(NullabilityInfo info, Queue<string?> tupleNames)
        {
            bool tuple = info.Type.IsGenericType && info.Type.FullName?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) == true;
            string?[]? names = tuple ? [.. info.GenericTypeArguments.Select(_ => tupleNames.Count > 0 ? tupleNames.Dequeue() : null)] : null;
            return new Node(info.Type, info.ReadState == NullabilityState.Nullable, [.. info.GenericTypeArguments.Select(a => From(a, tupleNames))], names);
        }
    }

    /// <summary>The node for a type written with the delegate definition's generic parameters, given the nodes of the constructed delegate's arguments.</summary>
    private static Node Substitute(Type declared, Node[] arguments)
    {
        if (declared.IsGenericParameter)
        {
            return arguments[declared.GenericParameterPosition];
        }

        Type[] inner = declared.IsGenericType ? declared.GetGenericArguments() : [];
        return new Node(declared, false, [.. inner.Select(t => Substitute(t, arguments))]);
    }

    private static string Render(Node node, ref bool reachable)
    {
        Type type = node.Type;
        string text;
        if (type == typeof(void))
        {
            text = "void";
        }
        else if (Keyword(type) is { } keyword)
        {
            text = keyword;
        }
        else if (type.IsGenericType && type.FullName?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) == true)
        {
            string?[] names = node.TupleNames ?? [];
            List<string> items = [];
            for (int i = 0; i < node.Arguments.Length; i++)
            {
                string item = Render(node.Arguments[i], ref reachable);
                items.Add(i < names.Length && names[i] is { Length: > 0 } name ? $"{item} {name}" : item);
            }

            text = "(" + string.Join(", ", items) + ")";
        }
        else
        {
            if (!UnitReaches(type))
            {
                reachable = false;
            }

            string name = QualifiedName(type);
            if (type.IsGenericType)
            {
                string[] args = new string[node.Arguments.Length];
                for (int i = 0; i < args.Length; i++)
                {
                    args[i] = Render(node.Arguments[i], ref reachable);
                }

                text = name[..name.IndexOf('`')] + "<" + string.Join(", ", args) + ">";
            }
            else
            {
                text = name;
            }
        }

        return node.Nullable && !type.IsValueType ? text + "?" : text;
    }

    private static string QualifiedName(Type type)
        => type.Namespace is { } ns && !UnitNamespaces.Contains(ns) ? "global::" + type.Namespace + "." + type.Name : type.Name;

    private static bool UnitReaches(Type type)
    {
        string? assembly = type.Assembly.GetName().Name;
        return assembly is not null && (assembly.StartsWith("System", StringComparison.Ordinal) || assembly is "netstandard" or "mscorlib" || UnitAssemblies.Contains(assembly));
    }

    private static string? Keyword(Type type)
        => type == typeof(bool) ? "bool"
            : type == typeof(string) ? "string"
            : type == typeof(int) ? "int"
            : type == typeof(long) ? "long"
            : type == typeof(double) ? "double"
            : type == typeof(object) ? "object"
            : null;
}
