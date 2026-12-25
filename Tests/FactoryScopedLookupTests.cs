using AITaskAgent.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AITaskAgent.Tests;

/// <summary>
/// The Scoped branch of <c>Factory&lt;T&gt;.GetService</c> compared the name of the key property with the requested
/// name instead of the service's own name, so it threw for any real name and returned the first service for "Name".
/// </summary>
public sealed class FactoryScopedLookupTests
{
    public interface INamed { string Name { get; } }
    public sealed class NamedA : INamed { public string Name => "a"; }
    public sealed class NamedB : INamed { public string Name => "b"; }

    [Fact]
    public void A_scoped_service_is_found_by_its_own_name()
    {
        var services = new ServiceCollection();
        services.AddScoped<INamed, NamedA>();
        services.AddScoped<INamed, NamedB>();
        var provider = services.BuildServiceProvider();
        var factory = new Factory<INamed>(provider, services);

        Assert.IsType<NamedB>(factory.GetService("b"));
        Assert.IsType<NamedA>(factory.GetService("a"));
    }

    /// <summary>
    /// The lifetime was looked up by implementation type only, so a singleton registered as an instance counted as
    /// transient and GetService built a new object each time instead of returning the registered one.
    /// </summary>
    [Fact]
    public void A_singleton_registered_as_an_instance_is_returned_as_is()
    {
        var registered = new NamedA();
        var services = new ServiceCollection();
        services.AddSingleton<INamed>(registered);
        var provider = services.BuildServiceProvider();
        var factory = new Factory<INamed>(provider, services);

        Assert.Same(registered, factory.GetService("a"));
        Assert.Same(registered, factory.GetService("a"));
    }

    /// <summary>A singleton registered through a factory is also returned as is, not rebuilt with its constructor.</summary>
    [Fact]
    public void A_singleton_registered_through_a_factory_is_returned_as_is()
    {
        var services = new ServiceCollection();
        services.AddSingleton<INamed>(_ => new NamedB());
        var provider = services.BuildServiceProvider();
        var factory = new Factory<INamed>(provider, services);

        Assert.Same(factory.GetService("b"), factory.GetService("b"));
        Assert.Same(provider.GetRequiredService<INamed>(), factory.GetService("b"));
    }
}
