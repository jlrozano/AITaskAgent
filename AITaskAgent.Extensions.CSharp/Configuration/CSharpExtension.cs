using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AITaskAgent.CSharp;

/// <summary>The C# extension: registers <see cref="CSharpStep"/> (tag <c>CSharpStep</c>) in the step registry.</summary>
public sealed class CSharpExtension : IExtension
{
    /// <inheritdoc/>
    public string Name => "CSharp";

    /// <inheritdoc/>
    public void Register(IExtensionBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddStep<CSharpStep>();
    }

    /// <inheritdoc/>
    public ExtensionInfo Info() => new() { Entries = [ExtensionDiscovery.StepEntry(typeof(CSharpStep))] };
}

/// <summary>DI registration of the C# extension and of a compiled unit.</summary>
public static class CSharpServiceCollectionExtensions
{
    /// <summary>Adds <see cref="CSharpExtension"/> (idempotent).</summary>
    public static IServiceCollection AddCSharpExtension(this IServiceCollection services)
        => services.AddExtension(new CSharpExtension());

    /// <summary>
    /// Registers <paramref name="unit"/> for the <c>CSharpStep</c>s of this collection and puts its hooks and validators in the
    /// engine's <see cref="IHookRegistry"/> (source <c>unit:&lt;package&gt;</c>). The registry is decorated, not replaced: what a
    /// host registered keeps working, and a unit name that is also registered elsewhere is the usual «defined more than once»
    /// error when the registry is resolved. Call it after the services that register the registry (<c>AddAITaskAgentYaml</c>
    /// and the host's own). The provider disposes the unit with itself once it has resolved <see cref="ICSharpUnit"/> (a
    /// <c>CSharpStep</c> that ran); a unit never resolved is left to the caller. The <see cref="ICSharpExecutionPolicy"/> of the
    /// provider, registered before or after this call, is asked before a step or a member of the unit is handed out to run.
    /// </summary>
    public static IServiceCollection AddCSharpUnit(this IServiceCollection services, CSharpUnit unit, string packageName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(unit);

        services.RemoveAll<ICSharpUnit>();
        services.AddSingleton<ICSharpUnit>(_ => unit);
        services.RemoveAll<CSharpUnitPackage>();
        services.AddSingleton(new CSharpUnitPackage(packageName));

        if (unit.Hooks.Count > 0)
        {
            ServiceDescriptor? previous = services.LastOrDefault(d => d.ServiceType == typeof(IHookRegistry) && !d.IsKeyedService);
            if (previous != null)
            {
                services.Remove(previous);
            }

            services.AddSingleton<IHookRegistry>(sp => new UnitHookRegistry(unit, packageName, sp, previous == null ? null : Resolve(previous, sp)));
        }

        return services;
    }

    private static IHookRegistry? Resolve(ServiceDescriptor descriptor, IServiceProvider services)
    {
        if (descriptor.ImplementationInstance is IHookRegistry instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is { } factory)
        {
            return (IHookRegistry)factory(services);
        }

        return descriptor.ImplementationType is { } type ? (IHookRegistry)ActivatorUtilities.CreateInstance(services, type) : null;
    }
}

/// <summary>The package name <see cref="CSharpServiceCollectionExtensions.AddCSharpUnit"/> registered the unit with (for <see cref="CSharpExecution.Package"/>).</summary>
internal sealed record CSharpUnitPackage(string Name);

/// <summary>
/// The hooks of a unit on top of the registry a host already had (a name in both is an error, never a silent shadowing). Handing out one of
/// the unit's members asks the provider's <see cref="ICSharpExecutionPolicy"/>; a denial throws, so the binder fails the build with the reason.
/// </summary>
internal sealed class UnitHookRegistry : IHookRegistry
{
    private readonly HookRegistry _own = new();
    private readonly IHookRegistry? _inner;
    private readonly IServiceProvider _services;
    private readonly string _package;
    private readonly string _source;

    public UnitHookRegistry(CSharpUnit unit, string package, IServiceProvider services, IHookRegistry? inner)
    {
        _inner = inner;
        _services = services;
        _package = package;
        _source = "unit:" + package;
        HashSet<string> taken = new(inner?.List().Select(h => h.Name) ?? [], StringComparer.Ordinal);
        foreach (UnitHook hook in unit.Hooks)
        {
            if (taken.Contains(hook.Name))
            {
                throw new InvalidOperationException(
                    $"Hook name '{hook.Name}' is defined more than once: the C# unit ('{_source}') and another source both register it.");
            }

            _own.Add(hook.Name, hook.Kind, hook.Delegate, hook.Description, _source);
        }
    }

    /// <exception cref="InvalidOperationException">The member is the unit's and the policy denies it.</exception>
    public bool TryGet(string name, HookKind kind, Type delegateType, out Delegate? hook)
    {
        if (!_own.TryGet(name, kind, delegateType, out hook))
        {
            return _inner?.TryGet(name, kind, delegateType, out hook) ?? false;
        }

        // Resolved now, not when the registry was built: the policy may be registered after AddCSharpUnit.
        (CSharpExecutionKind executionKind, string label) = kind switch
        {
            HookKind.Hook => (CSharpExecutionKind.Hook, "hook"),
            HookKind.StepValidator => (CSharpExecutionKind.Validator, "validator"),
            _ => (CSharpExecutionKind.ResultValidator, "result validator"),
        };

        if (_services.GetService<ICSharpExecutionPolicy>()?.Deny(new CSharpExecution(executionKind, name, _package)) is { } reason)
        {
            hook = null;
            throw new InvalidOperationException($"the C# {label} '{name}' of '{_source}' is denied: {reason}");
        }

        return true;
    }

    public IReadOnlyCollection<HookInfo> List()
        => [.. _own.List().Concat(_inner?.List() ?? []).OrderBy(h => h.Name, StringComparer.Ordinal)];
}
