using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Reflection;

namespace AITaskAgent.Core.Abstractions
{
    /// <summary>
    /// Resolves instances of <typeparamref name="T"/> by name. The name of each registered service is read, by reflection,
    /// from the property called by the key name (<c>Name</c> by default); a name that no registered service carries falls back
    /// to the named options of <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The service type the factory hands out.</typeparam>
    /// <param name="sp">Provider the services are resolved from.</param>
    /// <param name="services">Service collection used to look up the lifetime each service of <typeparamref name="T"/> was
    /// registered with: an instance registration is a singleton, a type registration keeps its lifetime and a factory
    /// registration keeps the lifetime its factory registrations share (when they differ, the service is resolved again from
    /// <paramref name="sp"/> on every call). Scoped services are resolved from <paramref name="sp"/>: give the factory a scoped
    /// provider to get the scope's instance.</param>
    /// <param name="keyName">Name of the property that holds a service's name (public or non-public instance property).</param>
    public class Factory<T>(IServiceProvider sp, IServiceCollection services, string keyName = "Name") : IFactory<T>
        where T : class
    {
        private Dictionary<string, (Type Type, ServiceLifetime Lifetime, T? Instance)>? _cache;

        private Dictionary<string, (Type Type, ServiceLifetime Lifetime, T? Instance)> BuildCache()
        {
            return sp.GetServices<T>().ToDictionary(
                s => GetServiceName(s),
                s =>
                {
                    Type type = s.GetType();
                    ServiceLifetime lifetime = LifetimeOf(s, type);

                    T? instance = lifetime == ServiceLifetime.Singleton ? s : null;

                    return (type, lifetime, instance);
                });
        }

        // Only the registrations of T count: the same implementation type can be registered for another service type
        // with another lifetime. An instance registration is a singleton; a factory registration cannot be matched to the
        // object it built, so its lifetime is taken when every factory registration of T has the same one, and the
        // service is otherwise resolved again from the provider (which applies the real lifetime) on each call.
        private ServiceLifetime LifetimeOf(T resolved, Type type)
        {
            List<ServiceDescriptor> own = services.Where(d => d.ServiceType == typeof(T) && !d.IsKeyedService).ToList();
            if (own.Any(d => ReferenceEquals(d.ImplementationInstance, resolved)))
            {
                return ServiceLifetime.Singleton;
            }

            if (own.FirstOrDefault(d => d.ImplementationType == type) is { } byType)
            {
                return byType.Lifetime;
            }

            List<ServiceLifetime> factories = own.Where(d => d.ImplementationFactory != null).Select(d => d.Lifetime).Distinct().ToList();
            return factories.Count == 1 ? factories[0] : ServiceLifetime.Scoped;
        }
        private string GetServiceName(T instance)
        {
            return instance!.GetType().GetProperty(keyName,
                BindingFlags.Instance |
                BindingFlags.Public |
                BindingFlags.NonPublic)
                ?.GetValue(instance)?.ToString() ?? string.Empty;
        }
        /// <summary>
        /// Returns the service called <paramref name="name"/>. A singleton is returned as is, a transient is created anew (through its
        /// factory when it was registered with one) and a scoped one is resolved from the provider; if no registered service has that name, the named options of <typeparamref name="T"/> are tried.
        /// </summary>
        /// <param name="name">Name of the service, as read from its key property.</param>
        /// <returns>The service or options instance.</returns>
        /// <exception cref="ArgumentException">No registered service matches <paramref name="name"/> and no <c>IOptionsMonitor&lt;T&gt;</c>
        /// is registered (when one is, an unknown name yields the options instance it builds for that name), or (on the first call, when
        /// the services are read) two registered services carry the same name.</exception>
        public virtual T GetService(string name)
        {
            _cache ??= BuildCache();

            // Look in DI first
            if (_cache.TryGetValue(name, out (Type Type, ServiceLifetime Lifetime, T? Instance) entry))
            {
                return entry.Lifetime switch
                {
                    ServiceLifetime.Singleton => entry.Instance!,
                    ServiceLifetime.Transient when services.Any(d => d.ServiceType == typeof(T) && !d.IsKeyedService && d.ImplementationType == entry.Type)
                        => (T)ActivatorUtilities.CreateInstance(sp, entry.Type),
                    ServiceLifetime.Transient => sp.GetServices<T>().First(s => GetServiceName(s) == name),
                    ServiceLifetime.Scoped => sp.GetServices<T>().First(s => GetServiceName(s) == name),
                    _ => throw new InvalidOperationException()
                };
            }

            // Registered as configuration (named options)
            IOptionsMonitor<T>? monitor = sp.GetService<IOptionsMonitor<T>>();
            if (monitor != null)
            {
                T instance = monitor.Get(name);
                if (instance != null)
                {
                    return instance;
                }
            }

            throw new ArgumentException($"Unknown service '{name}' for {typeof(T).Name}");
        }
    }
}
