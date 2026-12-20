using AITaskAgent.Core.Commands;
using AITaskAgent.LLM.Skills;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Configuration;

/// <summary>Registration of skills: the <see cref="ISkillRegistry"/>, its sources, and its entries in the <c>/</c> space.</summary>
public static class SkillServiceCollectionExtensions
{
    /// <summary>The provider of the skill registry's entries; its identity keeps it from being added twice.</summary>
    private static readonly Func<IServiceProvider, ISlashEntryProvider> SkillEntries =
        sp => sp.GetRequiredService<ISkillRegistry>();

    /// <summary>
    /// Registers <see cref="ISkillRegistry"/> (TryAdd: one the host registered itself wins), filled with the skills of
    /// every <see cref="ISkillSource"/> service, publishes them in the <c>/</c> space and registers
    /// <see cref="ISlashCatalog"/>. Legacy roles that name skills in configuration (<c>Roles:&lt;name&gt;:Skills</c>) resolve
    /// them here. Calling it again does nothing more.
    /// </summary>
    public static IServiceCollection AddSkills(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<ISkillRegistry>(sp =>
            new SkillRegistry(sp.GetServices<ISkillSource>(), sp.GetService<ILogger<SkillRegistry>>()));
        services.AddSlashEntryProvider(SkillEntries);
        return services.AddSlashCatalog();
    }

    /// <summary>Adds the skills of <paramref name="directory"/> (<see cref="DirectorySkillSource"/>) and calls <see cref="AddSkills"/>.</summary>
    public static IServiceCollection AddSkillsFromDirectory(this IServiceCollection services, string directory, SkillLoadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        services.AddSingleton<ISkillSource>(sp =>
            new DirectorySkillSource(directory, options, sp.GetService<ILoggerFactory>()?.CreateLogger<DirectorySkillSource>()));
        return services.AddSkills();
    }

    /// <summary>Adds <paramref name="skills"/> (<see cref="InMemorySkillSource"/>) and calls <see cref="AddSkills"/>.</summary>
    public static IServiceCollection AddSkill(this IServiceCollection services, params IEnumerable<SkillDefinition> skills)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<ISkillSource>(new InMemorySkillSource(skills));
        return services.AddSkills();
    }
}
