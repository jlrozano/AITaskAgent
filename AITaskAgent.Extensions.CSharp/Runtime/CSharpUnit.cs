using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Hooks;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace AITaskAgent.CSharp;

/// <summary>
/// A compiled and loaded package unit: the methods of its <c>CSharpStep</c>s, its hooks and validators and its response types.
/// Each instance owns a collectible <see cref="AssemblyLoadContext"/> (static state of the author's code is per instance);
/// disposing it unloads the context. Nothing of the author's code runs while loading: methods are only bound, never called, and the schema of a response type reads the attributes
/// that come from the unit's own assemblies from their metadata, without instantiating them (<c>SchemaAttributeReader</c> in the Core).
/// Binding a method would run a module initializer, so an assembly that has one is refused before it is loaded.
/// </summary>
/// <remarks>
/// Every member that runs asks <see cref="ICSharpExecutionPolicy"/> first: the steps when they execute, the members of <see cref="Hooks"/>
/// when a pipeline binds them (<c>AddCSharpUnit</c>).
/// </remarks>
public sealed class CSharpUnit : ICSharpUnit, IDisposable
{
    private readonly Dictionary<string, CSharpStepMethod> _steps;
    private readonly Dictionary<string, string> _stepCodes = new(StringComparer.Ordinal);
    private AssemblyLoadContext? _context;

    private CSharpUnit(string hash, AssemblyLoadContext? context, Dictionary<string, CSharpStepMethod> steps, List<UnitHook> hooks, List<UnitResponseType> responseTypes)
    {
        Hash = hash;
        _context = context;
        _steps = steps;
        Hooks = hooks;
        ResponseTypes = responseTypes;
    }

    /// <summary>The hash of the sources this unit was compiled from.</summary>
    public string Hash { get; }

    /// <summary>Weak handle on the load context (tests check that disposing the unit lets it be collected).</summary>
    internal WeakReference ContextReference => new(_context);

    /// <summary>The hooks, validators and result validators of the unit, by <c>Class.Method</c> (or the <c>Name</c> of a <c>[Hook]</c>).</summary>
    public IReadOnlyList<UnitHook> Hooks { get; }

    /// <summary>The classes marked <see cref="ResponseTypeAttribute"/> with their schemas.</summary>
    public IReadOnlyList<UnitResponseType> ResponseTypes { get; }

    /// <summary>The ids of the steps the unit has a method for.</summary>
    public IReadOnlyCollection<string> StepIds => _steps.Keys;

    /// <summary>A unit with nothing in it (a package with no C#).</summary>
    public static CSharpUnit Empty { get; } = new(string.Empty, null, [], [], []);

    /// <inheritdoc/>
    public bool TryGetStep(string stepId, out CSharpStepMethod method) => _steps.TryGetValue(stepId, out method!);

    /// <summary>
    /// Whether the body the unit compiled for <paramref name="stepId"/> is <paramref name="code"/> (line endings and trailing
    /// white space aside). True when the unit does not know the body it was compiled from (loaded without its sources).
    /// </summary>
    internal bool CompiledFrom(string stepId, string code)
        => !_stepCodes.TryGetValue(stepId, out string? compiled) || compiled == NormalizeCode(code);

    /// <summary>The body as the compiler sees it: <c>\n</c> line endings, no trailing white space.</summary>
    internal static string NormalizeCode(string code) => code.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();

    /// <summary>Records the bodies the unit was compiled from (the compiler calls it with the sources of the hash).</summary>
    internal CSharpUnit WithSources(IEnumerable<CSharpStepSource> steps)
    {
        foreach (CSharpStepSource step in steps)
        {
            _stepCodes[step.StepId] = NormalizeCode(step.Code);
        }

        return this;
    }

    /// <summary>Unloads the context. Safe to call twice; a step still running keeps its code until it ends.</summary>
    public void Dispose()
    {
        AssemblyLoadContext? context = Interlocked.Exchange(ref _context, null);
        context?.Unload();
    }

    internal static CSharpUnit Load(string hash, byte[] assembly, byte[] symbols, IEnumerable<string>? runtimeAssemblies = null, IEnumerable<string>? nativeDirectories = null, Func<string, bool>? isShared = null)
    {
        // Binding a method below (CreateDelegate) runs the module initializer: refuse it before the assembly is even loaded, whatever produced
        // the bytes (the compiler's WFCS009 reports it with its line; this also covers a cached or foreign assembly).
        if (HasModuleInitializer(assembly))
        {
            throw new InvalidOperationException("the unit has a module initializer, which would run code while it is loaded.");
        }

        AssemblyLoadContext context = new UnitLoadContext("csharp-unit-" + hash[..Math.Min(12, hash.Length)], runtimeAssemblies ?? [], nativeDirectories ?? [], isShared);
        try
        {
            Assembly loaded = context.LoadFromStream(new MemoryStream(assembly), new MemoryStream(symbols));
            Dictionary<string, CSharpStepMethod> steps = new(StringComparer.Ordinal);
            List<UnitHook> hooks = [];
            List<UnitResponseType> responseTypes = [];

            foreach (Type type in loaded.GetExportedTypes())
            {
                foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (method.GetCustomAttribute<StepMethodAttribute>() is { } step)
                    {
                        steps[step.StepId] = (CSharpStepMethod)Delegate.CreateDelegate(typeof(CSharpStepMethod), method);
                        continue;
                    }

                    if (method.GetCustomAttribute<HookAttribute>() is { } hook)
                    {
                        hooks.Add(new UnitHook(string.IsNullOrWhiteSpace(hook.Name) ? NameOf(method) : hook.Name.Trim(), HookKind.Hook, Bind(method), hook.Description));
                    }
                    else if (method.GetCustomAttribute<ValidatorAttribute>() is { } validator)
                    {
                        hooks.Add(new UnitHook(NameOf(method), HookKind.StepValidator, Bind(method), validator.Description));
                    }
                    else if (method.GetCustomAttribute<ResultValidatorAttribute>() is { } result)
                    {
                        hooks.Add(new UnitHook(NameOf(method), HookKind.ResultValidator, Bind(method), result.Description));
                    }
                }

                if (type.GetCustomAttribute<ResponseTypeAttribute>() is { } response)
                {
                    responseTypes.Add(new UnitResponseType(response.Name ?? type.Name, type, ResponseSchemaBuilder.Build(type)));
                }
            }

            return new CSharpUnit(hash, context, steps, hooks, responseTypes);
        }
        catch
        {
            context.Unload();
            throw;
        }
    }

    /// <summary>Whether the special <c>&lt;Module&gt;</c> type (the first type definition) has a static constructor: that is a module initializer.</summary>
    private static bool HasModuleInitializer(byte[] assembly)
    {
        using PEReader reader = new(new MemoryStream(assembly, writable: false));
        MetadataReader metadata = reader.GetMetadataReader();
        TypeDefinition module = metadata.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(1));
        return module.GetMethods().Any(m => metadata.StringComparer.Equals(metadata.GetMethodDefinition(m).Name, ".cctor"));
    }

    /// <summary><c>Class.Method</c> (nested classes as <c>Outer.Inner.Method</c>; namespaces are not part of the name).</summary>
    private static string NameOf(MethodInfo method)
    {
        List<string> parts = [method.Name];
        for (Type? type = method.DeclaringType; type != null; type = type.DeclaringType)
        {
            parts.Insert(0, type.Name);
        }

        return string.Join('.', parts);
    }

    /// <summary>The method as a delegate of its own shape (<c>Func</c>/<c>Action</c> when it fits): the registry rebinds it to the slot it is named under.</summary>
    private static Delegate Bind(MethodInfo method)
    {
        Type[] types = [.. method.GetParameters().Select(p => p.ParameterType), method.ReturnType];
        return method.CreateDelegate(Expression.GetDelegateType(types));
    }
}
