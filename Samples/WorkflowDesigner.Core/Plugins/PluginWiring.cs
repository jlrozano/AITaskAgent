using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Attributes;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Hooks;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.NugetLoader;
using AITaskAgent.Support.Template;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NJsonSchema;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WorkflowDesigner.Core.Plugins;

/// <summary>
/// What a plugin contributes, ready to be wired into an engine collection: the loader's <see cref="LoadedPlugin"/> (folder or NuGet) or an
/// assembly referenced by the host (<see cref="PluginServiceCollectionExtensions.AddPlugin"/>).
/// </summary>
internal sealed record PluginParts(
    string Id,
    string Version,
    string Origin,
    string Folder,
    IReadOnlyList<(string Tag, Type Type)> Steps,
    IReadOnlyList<Type> Tools,
    IReadOnlyList<Type> ToolSources,
    IReadOnlyList<PluginHook> Hooks,
    IReadOnlyList<PluginResponseType> ResponseTypes,
    IReadOnlyList<Type> TemplateSources,
    Type? Configuration)
{
    /// <summary>
    /// The plugin's <see cref="IExtension"/> and what its <c>Register</c> really registered, when it has one (then <see cref="ToolSources"/> and
    /// <see cref="TemplateSources"/> are empty: the instances it registered are in here).
    /// </summary>
    public PluginExtension? Extension { get; init; }

    /// <summary>True when the plugin declares a configuration: an <see cref="IPluginConfiguration"/> class, or its extension (which may be a default one).</summary>
    public bool HasConfiguration => Configuration != null || Extension != null;

    /// <summary>The source of its hooks in the registry and of its tools in the tool list.</summary>
    public string HookSource => "plugin:" + Id;

    /// <summary>The source shown for its tools (<c>Plugin:&lt;id&gt;</c>).</summary>
    public string ToolSource => "Plugin:" + Id;

    /// <summary>The configuration path of its section (<c>AITaskAgent:Plugins:&lt;id&gt;</c>).</summary>
    public string SectionPath => PluginWiring.SectionRoot + ":" + Id;

    public static PluginParts From(LoadedPlugin plugin) => new(
        plugin.Id, plugin.Version, PluginIdentity.OriginText(plugin.Origin), plugin.Folder,
        [.. plugin.Steps.Select(s => (s.Tag, s.Type))], plugin.Tools, plugin.Extension != null ? [] : plugin.ToolSources, plugin.Hooks, plugin.ResponseTypes,
        plugin.Extension != null ? [] : plugin.TemplateSources, plugin.Configuration)
    {
        Extension = plugin.Extension
    };

    /// <summary>
    /// The contributions of an assembly the host references (no loader, no trust: the host chose to reference it), found by reflection with the
    /// rules of the loader's scanner (architecture §25.3): public concrete non-generic <c>IStep</c> (tag = <c>[StepTag]</c> or the full name),
    /// tools with a public parameterless constructor, tool and template sources, <c>[Hook]</c>/<c>[Validator]</c>/<c>[ResultValidator]</c>
    /// static methods, <c>[ResponseType]</c> classes and at most one <c>IPluginConfiguration</c>. An assembly with exactly one public concrete
    /// <see cref="IExtension"/> (public parameterless constructor) is driven by it instead: its <c>Register</c> runs against a capturing builder and
    /// what it registered is the contribution (more than one is an error, as <c>multiple-extensions</c> is for a loaded plugin).
    /// </summary>
    /// <exception cref="InvalidOperationException">Two configuration or extension classes, an extension that fails, or a tag / hook name declared twice.</exception>
    public static PluginParts FromAssembly(Assembly assembly, string id, string? version, string? folder)
    {
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = [.. ex.Types.OfType<Type>()];
        }

        types = [.. types.Where(t => t.IsVisible).OrderBy(t => t.FullName, StringComparer.Ordinal)];
        static bool Concrete(Type t) => t.IsClass && !t.IsAbstract && !t.ContainsGenericParameters;
        static bool Creatable(Type t) => Concrete(t) && t.GetConstructor(Type.EmptyTypes) != null;

        List<(string Tag, Type Type)> steps = [];
        foreach (Type type in types.Where(t => Concrete(t) && typeof(IStep).IsAssignableFrom(t)))
        {
            string tag = type.GetCustomAttribute<StepTagAttribute>(inherit: false)?.TagName ?? type.FullName ?? type.Name;
            if (steps.Any(s => s.Tag == tag))
            {
                throw new InvalidOperationException($"Plugin '{id}': step tag '{tag}' is declared twice.");
            }

            steps.Add((tag, type));
        }

        List<PluginHook> hooks = [];
        foreach (Type type in types.Where(t => t.IsClass && !t.ContainsGenericParameters))
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(m => !m.ContainsGenericParameters))
            {
                (string Name, HookKind Kind, string? Description)? hook =
                    method.GetCustomAttribute<HookAttribute>() is { } h ? (h.Name ?? ClassPath(type) + "." + method.Name, HookKind.Hook, h.Description)
                    : method.GetCustomAttribute<ValidatorAttribute>() is { } v ? (ClassPath(type) + "." + method.Name, HookKind.StepValidator, v.Description)
                    : method.GetCustomAttribute<ResultValidatorAttribute>() is { } r ? (ClassPath(type) + "." + method.Name, HookKind.ResultValidator, r.Description)
                    : null;
                if (hook is not { } found)
                {
                    continue;
                }

                if (hooks.Any(x => x.Name == found.Name))
                {
                    throw new InvalidOperationException($"Plugin '{id}': hook name '{found.Name}' is declared twice.");
                }

                hooks.Add(new PluginHook(found.Name, found.Kind, method, found.Description));
            }
        }

        Type[] configurations = [.. types.Where(t => Creatable(t) && typeof(IPluginConfiguration).IsAssignableFrom(t))];
        if (configurations.Length > 1)
        {
            throw new InvalidOperationException($"Plugin '{id}' declares {configurations.Length} configuration classes; at most one is allowed.");
        }

        string assemblyFolder = folder
            ?? (string.IsNullOrEmpty(assembly.Location) ? AppContext.BaseDirectory : Path.GetDirectoryName(assembly.Location) ?? AppContext.BaseDirectory);
        string assemblyVersion = version
            ?? assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
            ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        Type[] extensions = [.. types.Where(t => Creatable(t) && typeof(IExtension).IsAssignableFrom(t))];
        if (extensions.Length > 1)
        {
            throw new InvalidOperationException($"Plugin '{id}' has {extensions.Length} IExtension classes ({string.Join(", ", extensions.Select(t => t.FullName))}); a plugin is driven by one.");
        }

        if (extensions.Length == 1)
        {
            List<LoadProblem> problems = [];
            PluginExtensionRun? run = PluginExtensionRunner.Run(
                (IExtension)Activator.CreateInstance(extensions[0])!,
                new PluginContext(id, assemblyVersion, assemblyFolder, new ConfigurationBuilder().Build()), reference: null, problems);
            if (run == null)
            {
                throw new InvalidOperationException(problems.FirstOrDefault(p => p.Code == "extension-failed")?.Message ?? $"The extension of plugin '{id}' failed.");
            }

            return new PluginParts(
                id, assemblyVersion, PluginWiring.StaticOrigin, assemblyFolder,
                [.. run.Capture.CapturedSteps],
                [.. run.Capture.ToolTypes],
                [],
                [.. run.Capture.Hooks.Select(h => new PluginHook(h.Name, h.Kind, h.Method, h.Description))],
                [.. run.Capture.ResponseTypes.Select(r => new PluginResponseType(r.Name, r.Type))],
                [],
                null)
            {
                Extension = run.Extension
            };
        }

        return new PluginParts(
            id, assemblyVersion, PluginWiring.StaticOrigin, assemblyFolder, steps,
            [.. types.Where(t => Creatable(t) && typeof(ITool).IsAssignableFrom(t))],
            [.. types.Where(t => Creatable(t) && typeof(IToolSource).IsAssignableFrom(t))],
            hooks,
            [.. types.Where(t => Concrete(t) && t.GetCustomAttribute<ResponseTypeAttribute>() != null)
                .Select(t => new PluginResponseType(t.GetCustomAttribute<ResponseTypeAttribute>()!.Name ?? t.Name, t))],
            [.. types.Where(t => Creatable(t) && typeof(ITemplateSource).IsAssignableFrom(t))],
            configurations.FirstOrDefault());

        static string ClassPath(Type type) => type.DeclaringType is { } outer ? ClassPath(outer) + "." + type.Name : type.Name;
    }
}

/// <summary>
/// The configuration of a plugin driven by an <see cref="IExtension"/>, seen as an <see cref="IPluginConfiguration"/>: the extension's
/// <see cref="IExtension.ConfigurationType"/>, <see cref="IExtension.ConfigurationModel"/>, <see cref="IExtension.ConfigurationDefaults"/> and
/// <see cref="IExtension.RootSections"/>, so the composition and the schema work the same for both ways of declaring it.
/// </summary>
internal sealed class ExtensionConfiguration(IExtension extension) : IPluginConfiguration
{
    public Type? OptionsType => extension.ConfigurationType;

    public JsonSchema? Schema() => extension.ConfigurationModel();

    public IReadOnlyDictionary<string, string?> Defaults(PluginContext context) => extension.ConfigurationDefaults(context);

    public IReadOnlyList<string> RootSections => extension.RootSections;
}

/// <summary>The response types of the plugins of an engine collection, registered in the run's <c>SchemaRegistry</c> by <c>WorkflowCompiler.LoadSchemasAsync</c>.</summary>
/// <param name="Schemas">Name and schema of each one.</param>
internal sealed record PluginSchemaSet(IReadOnlyList<(string Name, JsonSchema Schema, string Owner)> Schemas);

/// <summary>
/// Wires plugin contributions into an engine collection (architecture §25.9): composed configuration, hooks, template chain, tools, response
/// types and steps. The plugin decorates nothing itself: the engine does it, here.
/// </summary>
internal static class PluginWiring
{
    /// <summary>Configuration path of the plugins' sections.</summary>
    public const string SectionRoot = "AITaskAgent:Plugins";

    /// <summary>Origin of a plugin the host references directly (<see cref="PluginServiceCollectionExtensions.AddPlugin"/>).</summary>
    public const string StaticOrigin = "static";

    /// <summary>Assemblies added with <see cref="PluginServiceCollectionExtensions.AddPlugin"/> and their plugin id (process-wide: an assembly is one plugin).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Assembly, string> StaticAssemblies = new();

    /// <summary>Records <paramref name="assembly"/> as the static plugin <paramref name="id"/>.</summary>
    internal static void RememberStatic(Assembly assembly, string id) => StaticAssemblies[assembly] = id;

    /// <summary>The plugin id of a type: the loaded plugin's (its load context), else a static plugin's; null for anything else.</summary>
    public static string? PluginIdOf(Type type)
        => PluginIdentity.Of(type)?.Id ?? (StaticAssemblies.TryGetValue(type.Assembly, out string? id) ? id : null);

    /// <summary>
    /// Adds the plugins' configuration, hooks, templates, tools and response types to <paramref name="services"/>. Steps are added apart
    /// (<see cref="AddSteps"/>), after the host's registrations.
    /// </summary>
    public static void ApplyContributions(IServiceCollection services, IReadOnlyList<PluginParts> plugins, ILogger? logger = null)
    {
        if (plugins.Count == 0)
        {
            return;
        }

        logger ??= NullLogger.Instance;

        // Configuration: defaults < what the collection had < the plugins' root sections (never AITaskAgent:*).
        ServiceDescriptor? previousConfiguration = services.LastOrDefault(d => d.ServiceType == typeof(IConfiguration) && !d.IsKeyedService);
        IConfiguration baseConfiguration = previousConfiguration?.ImplementationInstance as IConfiguration ?? new ConfigurationBuilder().Build();
        IConfiguration composed = Compose(baseConfiguration, plugins, logger);
        if (previousConfiguration == null || previousConfiguration.ImplementationInstance != null)
        {
            if (previousConfiguration != null)
            {
                services.Remove(previousConfiguration);
            }

            services.AddSingleton(composed);
        }
        else
        {
            // A factory or a type: compose lazily over what it gives (tools and templates then see only the plugins' defaults).
            Wrap<IConfiguration>(services, (previous, _) => Compose(previous ?? new ConfigurationBuilder().Build(), plugins, logger));
        }

        // Hooks: on the collection's HookRegistry (the one IHookRegistry resolves to), source plugin:<id>.
        if (plugins.Any(p => p.Hooks.Count > 0))
        {
            Wrap<HookRegistry>(services, (previous, _) =>
            {
                HookRegistry registry = previous ?? new HookRegistry();
                foreach (PluginParts plugin in plugins)
                {
                    foreach (PluginHook hook in plugin.Hooks)
                    {
                        try
                        {
                            registry.Add(hook.Name, hook.Kind, hook.CreateDelegate(), hook.Description, plugin.HookSource);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                        {
                            logger.LogWarning("Plugin {Id}: hook '{Hook}' is not registered: {Message}", plugin.Id, hook.Name, ex.Message);
                        }
                    }
                }

                return registry;
            });
        }

        // Templates: the package's own prompts/ first, then each plugin's source in order.
        if (plugins.Any(p => p.TemplateSources.Count > 0 || p.Extension?.TemplateSourceInstances.Count > 0))
        {
            Wrap<ITemplateProvider>(services, (previous, sp) =>
            {
                IConfiguration configuration = sp.GetService<IConfiguration>() ?? composed;
                List<ITemplateProvider> chain = previous != null ? [previous] : [];
                foreach (PluginParts plugin in plugins)
                {
                    foreach (ITemplateSource source in TemplateSourcesOf(plugin, logger))
                    {
                        try
                        {
                            if (source.Create(ContextOf(plugin, configuration)) is { } provider)
                            {
                                chain.Add(provider);
                            }
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning("Plugin {Id}: template source {Type} failed: {Message}", plugin.Id, source.GetType().FullName, ex.GetBaseException().Message);
                        }
                    }
                }

                return new ChainedTemplateProvider(chain);
            });
        }

        // JavaScript libraries of each plugin's js/ folder (architecture §18.7): what a ScriptStep can `use` and a js: validator can name.
        foreach (PluginParts plugin in plugins)
        {
            (IReadOnlyList<AITaskAgent.Script.Hosting.ScriptLibrary> libraries, IReadOnlyList<string> problems) = PluginScripts.LibrariesOf(plugin);
            foreach (string problem in problems)
            {
                logger.LogWarning("Plugin {Id}: {Problem}", plugin.Id, problem);
            }

            foreach (AITaskAgent.Script.Hosting.ScriptLibrary library in libraries)
            {
                services.AddSingleton<AITaskAgent.Script.Hosting.IScriptLibrary>(library);
            }
        }

        // Services the plugin's extension registered while the loader ran Register: added to this collection as they are (script objects
        // registered with AddScriptObject among them: the JavaScript extension turns them into host functions).
        foreach (PluginParts plugin in plugins.Where(p => p.Extension != null))
        {
            foreach (ServiceDescriptor descriptor in plugin.Extension!.Services)
            {
                services.Add(descriptor);
            }
        }

        // Tools: one instance each, built for this collection's configuration. Registered before the designer's tool set, so the plugin's
        // instance is the one a step resolves (ITool services first, the first one of a name wins). Each also gets the alias
        // Plugin:<id>:<name>, which reaches it even when another tool has the bare name.
        foreach (PluginParts plugin in plugins)
        {
            foreach (ITool tool in CreateTools(plugin, ContextOf(plugin, composed), logger))
            {
                services.AddSingleton(tool);
                services.AddSingleton(new ToolAlias(WorkflowDesigner.Core.Engine.EngineToolSet.QualifiedName("Plugin:" + plugin.Id, tool.Name), tool));
            }
        }

        List<(string, JsonSchema, string)> schemas = [];
        foreach (PluginParts plugin in plugins)
        {
            foreach (PluginResponseType type in plugin.ResponseTypes)
            {
                try
                {
                    if (ResponseSchemaBuilder.Build(type.Type) is { } schema)
                    {
                        schemas.Add((type.Name, schema, plugin.Id));
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Plugin {Id}: response type {Type} has no schema: {Message}", plugin.Id, type.Type.FullName, ex.GetBaseException().Message);
                }
            }
        }

        if (schemas.Count > 0)
        {
            services.AddSingleton(new PluginSchemaSet(schemas));
        }
    }

    /// <summary>
    /// Adds the plugins' step types to the collection's registry. With <paramref name="strict"/> false a tag the collection already has keeps
    /// its type (the loader already reported the clash); with it true the registry's own error is thrown.
    /// </summary>
    public static void AddSteps(IServiceCollection services, IReadOnlyList<PluginParts> plugins, bool strict)
    {
        if (plugins.All(p => p.Steps.Count == 0))
        {
            return;
        }

        IStepRegistry registry = services.GetOrAddStepRegistry();
        foreach ((string tag, Type type) in plugins.SelectMany(p => p.Steps))
        {
            if (!strict && registry.TryGetType(tag, out _))
            {
                continue;
            }

            try
            {
                registry.Add(type, tag);
            }
            catch (InvalidOperationException) when (!strict)
            {
                // Taken between the check and the add: the collection's own type wins, as above.
            }
        }
    }

    /// <summary>The template sources of a plugin: its classes (created here) and the instances its extension registered.</summary>
    private static List<ITemplateSource> TemplateSourcesOf(PluginParts plugin, ILogger logger)
    {
        List<ITemplateSource> sources = [];
        foreach (Type type in plugin.TemplateSources)
        {
            try
            {
                sources.Add((ITemplateSource)Activator.CreateInstance(type)!);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Plugin {Id}: template source {Type} could not be created: {Message}", plugin.Id, type.FullName, ex.GetBaseException().Message);
            }
        }

        sources.AddRange((plugin.Extension?.TemplateSourceInstances ?? []).OfType<ITemplateSource>());
        return sources;
    }

    /// <summary>
    /// The plugin's tools: its tool classes, the instances and tool sources its extension registered, and what its tool sources create. A tool
    /// that fails to build is logged and left out.
    /// </summary>
    public static List<ITool> CreateTools(PluginParts plugin, PluginContext context, ILogger? logger = null)
    {
        List<ITool> tools = [.. (plugin.Extension?.ToolInstances ?? []).OfType<ITool>()];
        foreach (IToolSource source in (plugin.Extension?.ToolSourceInstances ?? []).OfType<IToolSource>())
        {
            try
            {
                tools.AddRange(source.Create(context).Where(t => t != null));
            }
            catch (Exception ex)
            {
                logger?.LogWarning("Plugin {Id}: tool source {Type} failed: {Message}", plugin.Id, source.GetType().FullName, ex.GetBaseException().Message);
            }
        }

        foreach (Type type in plugin.Tools)
        {
            try
            {
                tools.Add((ITool)Activator.CreateInstance(type)!);
            }
            catch (Exception ex)
            {
                logger?.LogWarning("Plugin {Id}: tool {Type} could not be created: {Message}", plugin.Id, type.FullName, ex.GetBaseException().Message);
            }
        }

        foreach (Type type in plugin.ToolSources)
        {
            try
            {
                tools.AddRange(((IToolSource)Activator.CreateInstance(type)!).Create(context).Where(t => t != null));
            }
            catch (Exception ex)
            {
                logger?.LogWarning("Plugin {Id}: tool source {Type} failed: {Message}", plugin.Id, type.FullName, ex.GetBaseException().Message);
            }
        }

        return tools;
    }

    /// <summary>The context of <paramref name="plugin"/> over <paramref name="configuration"/> (its section is <c>AITaskAgent:Plugins:&lt;id&gt;</c>).</summary>
    public static PluginContext ContextOf(PluginParts plugin, IConfiguration configuration)
        => new(plugin.Id, plugin.Version, plugin.Folder, configuration.GetSection(plugin.SectionPath));

    /// <summary>
    /// The configuration the engine of a collection sees with plugins (architecture §25.9): each plugin's <c>Defaults</c> (keys relative to its
    /// section, or to the root for a key of one of its root sections) under <paramref name="baseConfiguration"/>, and over both the
    /// <c>RootSections</c> of each plugin lifted from <c>AITaskAgent:Plugins:&lt;id&gt;:&lt;section&gt;</c> to the root. A root section that
    /// <see cref="PluginConfigurationRules.Problem"/> rejects (<c>AITaskAgent</c>, a path) is ignored and logged: a plugin never writes the
    /// framework's settings.
    /// </summary>
    public static IConfiguration Compose(IConfiguration baseConfiguration, IReadOnlyList<PluginParts> plugins, ILogger? logger = null)
    {
        List<KeyValuePair<string, string?>> defaults = [];
        List<KeyValuePair<string, string?>> lifted = [];
        foreach (PluginParts plugin in plugins)
        {
            if (!plugin.HasConfiguration || CreateConfiguration(plugin, logger) is not { } configuration)
            {
                continue;
            }

            List<string> roots = [];
            foreach (string section in configuration.RootSections ?? [])
            {
                if (PluginConfigurationRules.Problem(section) is { } problem)
                {
                    logger?.LogWarning("Plugin {Id}: {Problem}", plugin.Id, problem);
                    continue;
                }

                roots.Add(section.Trim());
            }

            try
            {
                foreach ((string key, string? value) in configuration.Defaults(ContextOf(plugin, baseConfiguration)) ?? new Dictionary<string, string?>())
                {
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        continue;
                    }

                    string first = key.Split(':')[0];
                    string target = roots.Contains(first, StringComparer.OrdinalIgnoreCase) ? key : plugin.SectionPath + ":" + key;
                    defaults.Add(new(target, value));
                }
            }
            catch (Exception ex)
            {
                logger?.LogWarning("Plugin {Id}: Defaults failed: {Message}", plugin.Id, ex.GetBaseException().Message);
            }

            foreach (string section in roots)
            {
                IConfigurationSection source = baseConfiguration.GetSection(plugin.SectionPath + ":" + section);
                lifted.AddRange(source.AsEnumerable(makePathsRelative: true)
                    .Where(p => p.Value != null && p.Key.Length > 0)
                    .Select(p => new KeyValuePair<string, string?>(section + ":" + p.Key, p.Value)));
            }
        }

        if (defaults.Count == 0 && lifted.Count == 0)
        {
            return baseConfiguration;
        }

        ConfigurationBuilder builder = new();
        builder.AddInMemoryCollection(defaults);
        builder.AddConfiguration(baseConfiguration);
        builder.AddInMemoryCollection(lifted);
        return builder.Build();
    }

    /// <summary>An instance of the plugin's configuration class; null (logged) when it cannot be created.</summary>
    public static IPluginConfiguration? CreateConfiguration(PluginParts plugin, ILogger? logger = null)
    {
        if (plugin.Extension is { } extension)
        {
            return new ExtensionConfiguration(extension.Instance);
        }

        if (plugin.Configuration == null)
        {
            return null;
        }

        try
        {
            return (IPluginConfiguration)Activator.CreateInstance(plugin.Configuration)!;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Plugin {Id}: configuration {Type} could not be created: {Message}", plugin.Id, plugin.Configuration.FullName, ex.GetBaseException().Message);
            return null;
        }
    }

    /// <summary>
    /// The JSON Schema of the plugin's settings with every property the plugin declares secret marked <c>"x-secret": true</c>: the ones its
    /// schema already marks so and the ones of format <c>password</c> (<c>[PasswordPropertyText]</c> or <c>[DataType(DataType.Password)]</c> on
    /// an <see cref="IPluginConfiguration.OptionsType"/> property). A name never decides it (<c>MaxTokens</c> is not a secret, <c>Pat</c> may be):
    /// what is marked here is exactly what the designer masks, encrypts and leaves out of the trust hash (<see cref="SecretPaths"/>). Null when
    /// the plugin has no schema.
    /// </summary>
    public static JsonObject? ConfigurationSchema(PluginParts plugin, ILogger? logger = null)
    {
        if (CreateConfiguration(plugin, logger) is not { } configuration)
        {
            return null;
        }

        try
        {
            if (configuration.Schema() is not { } schema || JsonNode.Parse(schema.ToJson()) is not JsonObject json)
            {
                return null;
            }

            MarkSecrets(json);
            return json;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Plugin {Id}: configuration schema failed: {Message}", plugin.Id, ex.GetBaseException().Message);
            return null;
        }
    }

    /// <summary>
    /// The key paths, relative to the plugin's section <c>Plugins.&lt;id&gt;</c>, of the properties <paramref name="schema"/> marks
    /// <c>"x-secret": true</c>, following nested <c>properties</c> (not arrays, maps or <c>$ref</c>); matched ignoring case, as configuration keys are.
    /// </summary>
    public static IReadOnlyList<string[]> SecretPaths(JsonObject? schema)
    {
        List<string[]> paths = [];
        void Walk(JsonObject node, List<string> prefix)
        {
            if (node["properties"] is not JsonObject properties)
            {
                return;
            }

            foreach ((string name, JsonNode? child) in properties)
            {
                if (child is not JsonObject property)
                {
                    continue;
                }

                List<string> path = [.. prefix, name];
                if (property["x-secret"] is JsonValue flag && flag.GetValueKind() == System.Text.Json.JsonValueKind.True)
                {
                    paths.Add([.. path]);
                }
                else
                {
                    Walk(property, path);
                }
            }
        }

        if (schema != null)
        {
            Walk(schema, []);
        }

        return paths;
    }

    private static void MarkSecrets(JsonObject schema)
    {
        if (schema["properties"] is JsonObject properties)
        {
            foreach ((string name, JsonNode? node) in properties)
            {
                if (node is not JsonObject property)
                {
                    continue;
                }

                if (property["format"] is JsonValue format && format.GetValueKind() == System.Text.Json.JsonValueKind.String && format.GetValue<string>() == "password")
                {
                    property["x-secret"] = true;
                }

                MarkSecrets(property);
            }
        }

        foreach (string key in new[] { "definitions", "$defs" })
        {
            if (schema[key] is JsonObject definitions)
            {
                foreach ((_, JsonNode? definition) in definitions)
                {
                    if (definition is JsonObject child)
                    {
                        MarkSecrets(child);
                    }
                }
            }
        }

        if (schema["items"] is JsonObject items)
        {
            MarkSecrets(items);
        }
    }

    /// <summary>
    /// Registers <paramref name="create"/> as the singleton of <typeparamref name="T"/>, handing it the previous registration (null when there
    /// was none) resolved from the same provider. The previous descriptor is removed.
    /// </summary>
    internal static void Wrap<T>(IServiceCollection services, Func<T?, IServiceProvider, T> create) where T : class
    {
        ServiceDescriptor? previous = services.LastOrDefault(d => d.ServiceType == typeof(T) && !d.IsKeyedService);
        if (previous != null)
        {
            services.Remove(previous);
        }

        services.AddSingleton(sp => create(previous == null ? null : Resolve<T>(previous, sp), sp));
    }

    private static T? Resolve<T>(ServiceDescriptor descriptor, IServiceProvider services) where T : class
    {
        if (descriptor.ImplementationInstance is T instance)
        {
            return instance;
        }

        if (descriptor.ImplementationFactory is { } factory)
        {
            return (T)factory(services);
        }

        return descriptor.ImplementationType is { } type ? (T)ActivatorUtilities.CreateInstance(services, type) : null;
    }
}

/// <summary>Templates looked up in order: the first provider that has a name renders it (the package's <c>prompts/</c> come first).</summary>
internal sealed class ChainedTemplateProvider(IReadOnlyList<ITemplateProvider> providers) : ITemplateProvider
{
    /// <inheritdoc/>
    public string? GetTemplate(string name)
    {
        foreach (ITemplateProvider provider in providers)
        {
            if (provider.GetTemplate(name) is { } template)
            {
                return template;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public string? Render(string name, object model)
    {
        foreach (ITemplateProvider provider in providers)
        {
            if (provider.GetTemplate(name) != null)
            {
                return provider.Render(name, model);
            }
        }

        return providers.Count > 0 ? providers[0].Render(name, model) : null;
    }
}

/// <summary>Registration of plugins the host references directly (no loader, no trust).</summary>
public static class PluginServiceCollectionExtensions
{
    /// <summary>
    /// Adds the contributions of <paramref name="assembly"/> to an engine collection as plugin <paramref name="id"/>: its steps (tag =
    /// <c>[StepTag]</c> or the full class name; a tag the collection already has with another type is an error), its configuration (the
    /// section <c>AITaskAgent:Plugins:&lt;id&gt;</c>, its defaults and root sections), hooks (source <c>plugin:&lt;id&gt;</c>), templates (after
    /// what the collection has), tools and response types. For hosts and tests that reference a plugin project instead of loading it
    /// (inside <see cref="WorkflowDesignerOptions.ConfigureEngineServices"/> for the designer).
    /// </summary>
    /// <param name="services">An engine collection (with <c>AddAITaskAgent</c>/<c>AddAITaskAgentYaml</c> already applied, so hooks and templates
    /// decorate what the framework registered).</param>
    /// <param name="assembly">The plugin's assembly (only this one is scanned, never its dependencies).</param>
    /// <param name="id">The plugin's id.</param>
    /// <param name="folder">The plugin's folder (<see cref="PluginContext.Folder"/>); null = the assembly's folder.</param>
    public static IServiceCollection AddPlugin(this IServiceCollection services, Assembly assembly, string id, string? folder = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        PluginParts parts = PluginParts.FromAssembly(assembly, id.Trim(), version: null, folder);
        PluginWiring.RememberStatic(assembly, parts.Id);
        PluginWiring.AddSteps(services, [parts], strict: true);
        PluginWiring.ApplyContributions(services, [parts]);
        return services;
    }
}
