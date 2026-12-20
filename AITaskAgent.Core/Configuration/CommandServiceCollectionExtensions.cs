using AITaskAgent.Core.Commands;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AITaskAgent.Configuration;

/// <summary>
/// Registration of the <c>/</c> space: the command registry, the commands and the <see cref="ISlashCatalog"/> that
/// joins them with the skills (which the LLM extension registers with <c>AddSkills</c>).
/// </summary>
public static class CommandServiceCollectionExtensions
{
    /// <summary>The provider of the command registry's entries; its identity keeps it from being added twice.</summary>
    private static readonly Func<IServiceProvider, ISlashEntryProvider> CommandEntries =
        sp => sp.GetRequiredService<ICommandRegistry>();

    /// <summary>
    /// Registers <see cref="ICommandRegistry"/> (TryAdd: one the host registered itself wins), filled with every
    /// <see cref="ICommand"/> service, publishes its commands in the <c>/</c> space and registers <see cref="ISlashCatalog"/>.
    /// Calling it again does nothing more.
    /// </summary>
    public static IServiceCollection AddCommands(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<ICommandRegistry>(sp => new CommandRegistry(sp.GetServices<ICommand>()));
        services.AddSlashEntryProvider(CommandEntries);
        return services.AddSlashCatalog();
    }

    /// <summary>Adds <paramref name="command"/> as an <see cref="ICommand"/> service and calls <see cref="AddCommands"/>.</summary>
    public static IServiceCollection AddCommand(this IServiceCollection services, ICommand command)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(command);
        services.AddSingleton(command);
        return services.AddCommands();
    }

    /// <summary>Adds <typeparamref name="TCommand"/> (built by the container) as an <see cref="ICommand"/> service and calls <see cref="AddCommands"/>.</summary>
    public static IServiceCollection AddCommand<TCommand>(this IServiceCollection services)
        where TCommand : class, ICommand
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<ICommand, TCommand>();
        return services.AddCommands();
    }

    /// <summary>
    /// Registers <see cref="ISlashCatalog"/> (TryAdd) over every <see cref="ISlashEntryProvider"/> service.
    /// <see cref="AddCommands"/> and <c>AddSkills</c> call it.
    /// </summary>
    public static IServiceCollection AddSlashCatalog(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<ISlashCatalog>(sp => new SlashCatalog(sp.GetServices<ISlashEntryProvider>()));
        return services;
    }

    /// <summary>
    /// Publishes the entries <paramref name="factory"/> returns in the <c>/</c> space, once: the same factory instance
    /// given twice is registered once. Keep the factory in a static field to make the second call a no-op.
    /// </summary>
    public static IServiceCollection AddSlashEntryProvider(this IServiceCollection services, Func<IServiceProvider, ISlashEntryProvider> factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);

        Func<IServiceProvider, object> untyped = factory;
        if (!services.Any(d => d.ServiceType == typeof(ISlashEntryProvider) && Equals(d.ImplementationFactory, untyped)))
        {
            services.Add(ServiceDescriptor.Singleton(typeof(ISlashEntryProvider), untyped));
        }

        return services;
    }
}
