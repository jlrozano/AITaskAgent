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
    /// <param name="services">Service collection used to look up the lifetime each implementation was registered with, by
    /// implementation type; a service registered as an instance or through a factory counts as transient.</param>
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
                    ServiceLifetime lifetime = services
                        .FirstOrDefault(d => d.ImplementationType == type)?.Lifetime
                        ?? ServiceLifetime.Transient;

                    T? instance = lifetime == ServiceLifetime.Singleton ? s : null;

                    return (type, lifetime, instance);
                });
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
        /// Returns the service called <paramref name="name"/>. A singleton is returned as is, a transient is created anew and a scoped
        /// one is resolved from the provider; if no registered service has that name, the named options of <typeparamref name="T"/> are tried.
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
                    ServiceLifetime.Transient => (T)ActivatorUtilities.CreateInstance(sp, entry.Type),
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
